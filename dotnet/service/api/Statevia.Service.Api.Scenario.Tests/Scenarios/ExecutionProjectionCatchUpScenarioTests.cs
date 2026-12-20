using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using Statevia.Service.Api.Services;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>
/// 保存済みの Checkpoint からの投影と、遅れた実行の追いつき、古いグラフを書かない条件を PostgreSQL で確かめるシナリオ。
/// </summary>
/// <remarks>遅れた実行は、待機で止まった実行のグラフと反映済みの連番を、DB で直接巻き戻して作る。</remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class ExecutionProjectionCatchUpScenarioTests : ScenarioTestBase
{
    private const string StaleGraphJson = """{"nodes":[{"nodeId":"start"}],"edges":[]}""";
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(10);

    private readonly ScenarioDatabaseSeeder _seeder;
    private readonly ScenarioHttpClient _http;

    /// <summary>テストクラスを初期化する。</summary>
    /// <param name="fixture">PostgreSQL コンテナフィクスチャ。</param>
    /// <param name="output">xUnit テスト出力ヘルパー。</param>
    public ExecutionProjectionCatchUpScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _seeder = new ScenarioDatabaseSeeder(fixture.ConnectionString);
        _http = new ScenarioHttpClient(fixture.Factory!);
    }

    /// <summary>待機の保存の後、保存した Checkpoint からの投影が反映済みの連番を追いつかせる。グラフの形は Engine が書いたものと変わらない。</summary>
    [SkippableFact]
    public async Task WaitPersisted_ProjectsFromCheckpointWithSameGraph()
    {
        // Arrange / Act
        SkipIfDockerUnavailable();
        var executionId = await StartParkedExecutionAsync();
        var projected = await WaitUntilProjectedAsync(executionId);

        // Assert
        Assert.Contains("\"waitKey\"", projected.GraphJson, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(projected.GraphJson);
        Assert.All(
            document.RootElement.GetProperty("edges").EnumerateArray(),
            edge => Assert.Equal(JsonValueKind.Number, edge.GetProperty("type").ValueKind));
    }

    /// <summary>投影の前に止まってグラフが古いまま残った実行を、追いつきが見つけて、保存した Checkpoint のグラフに戻す。</summary>
    [SkippableFact]
    public async Task CatchUp_WhenGraphLags_RestoresGraphFromCheckpoint()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await StartParkedExecutionAsync();
        var expected = await WaitUntilProjectedAsync(executionId);
        await RewindProjectionAsync(executionId);

        // Act
        await RunCatchUpAsync();
        var actual = await WaitUntilProjectedAsync(executionId);

        // Assert
        Assert.Equal(expected.GraphJson, actual.GraphJson);
    }

    /// <summary>
    /// 終端の記録の直後に止まって、終端の Checkpoint が残りグラフが古い実行を、追いつきが最後のグラフに仕上げ、Checkpoint の行を消す。
    /// </summary>
    [SkippableFact]
    public async Task CatchUp_WhenTerminalRecordedWithoutProjection_WritesGraphAndDeletesCheckpoint()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await StartParkedExecutionAsync();
        var expected = await WaitUntilProjectedAsync(executionId);
        await RewindProjectionAsync(executionId);
        await using (var db = CreateDbContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE executions SET status = 'Completed' WHERE execution_id = {executionId}");
        }

        // Act
        await RunCatchUpAsync();
        var queue = Fixture.Factory!.Services.GetRequiredService<ExecutionProjectionUpdateQueueService>();
        using var timeout = new CancellationTokenSource(StepTimeout);
        await queue.DrainAsync(executionId, timeout.Token);

        // Assert
        await using var verify = CreateDbContext();
        Assert.Equal(expected.GraphJson, (await ReadSnapshotAsync(executionId)).GraphJson);
        Assert.False(await verify.ExecutionCheckpoints.AnyAsync(x => x.ExecutionId == executionId));
    }

    /// <summary>
    /// 所有を手放すとき、終端の実行のグラフが保存に遅れていれば Checkpoint を残し、投影がグラフを書いてから消す。
    /// </summary>
    [SkippableFact]
    public async Task ReleaseOwnership_WhenTerminalGraphLags_KeepsCheckpointUntilProjected()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await StartProjectedExecutionAsync();
        await using var uow = await BeginAsync();
        await SetCheckpointStateAsync(
            uow.GetDb(), executionId, "Cancelled", TimeSpan.FromMinutes(5), TimeSpan.Zero, projectedSeq: 1);
        var store = new PostgresExecutionCheckpointStore();
        var projected = new ExecutionGraphSource(1, 2);

        // Act
        var deletedWhileOwned = await store.TryDeleteProjectedTerminalAsync(uow, executionId, projected, CancellationToken.None);
        var released = await store.TryClearOwnershipAsync(uow, executionId, ownerGeneration: 1, CancellationToken.None);
        var kept = await uow.GetDb().ExecutionCheckpoints.AnyAsync(x => x.ExecutionId == executionId);
        var written = await NewGraphRepository().TryWriteGraphFromCheckpointAsync(
            uow, executionId, StaleGraphJson, projected, CancellationToken.None);
        var deleted = await store.TryDeleteProjectedTerminalAsync(uow, executionId, projected, CancellationToken.None);

        // Assert
        Assert.Equal((false, true, true, true, true), (deletedWhileOwned, released, kept, written, deleted));
    }

    /// <summary>投影の進みは、投影が追いついた実行で真、反映済みの連番が遅れた実行で偽になる（SSE と <c>graphUpToDate</c> の判定）。</summary>
    [SkippableFact]
    public async Task Progress_ReportsWhetherGraphCaughtUpWithCheckpoint()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await StartProjectedExecutionAsync();
        await using var uow = await BeginAsync();
        var repository = NewGraphRepository();

        // Act
        var caughtUp = await repository.TryGetProgressAsync(uow, executionId, CancellationToken.None);
        await SetCheckpointStateAsync(uow.GetDb(), executionId, "Completed", lease: null, TimeSpan.Zero, projectedSeq: 1);
        var lagging = await repository.TryGetProgressAsync(uow, executionId, CancellationToken.None);

        // Assert
        Assert.True(caughtUp!.IsUpToDate);
        Assert.Equal(("Completed", false), (lagging!.Status, lagging.IsUpToDate));
    }

    /// <summary>読めない Checkpoint を持つ実行の投影が失敗しても、ほかの遅れた実行は追いつく。失敗した実行は、次の試行まで対象から外れる。</summary>
    [SkippableFact]
    public async Task CatchUp_WhenOneCheckpointIsUnreadable_OthersStillCatchUp()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var brokenId = await StartParkedExecutionAsync();
        var healthyId = await StartParkedExecutionAsync();
        await WaitUntilProjectedAsync(brokenId);
        var expected = await WaitUntilProjectedAsync(healthyId);
        await using (var db = CreateDbContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE execution_runtime_checkpoints SET checkpoint_json = '[]' WHERE execution_id = {brokenId}");
        }

        await RewindProjectionAsync(brokenId);
        await RewindProjectionAsync(healthyId);

        // Act
        await RunCatchUpAsync();
        var actual = await WaitUntilProjectedAsync(healthyId);
        var queue = Fixture.Factory!.Services.GetRequiredService<ExecutionProjectionUpdateQueueService>();
        using var timeout = new CancellationTokenSource(StepTimeout);
        await queue.DrainAsync(brokenId, timeout.Token);

        // Assert
        Assert.Equal(expected.GraphJson, actual.GraphJson);
        Assert.Contains(brokenId, queue.GetDeferredExecutionIds(DateTime.UtcNow));
        Assert.Equal(StaleGraphJson, (await ReadSnapshotAsync(brokenId)).GraphJson);
    }

    /// <summary>遅れの検索は、持ち主の無い実行を、終端でも返す。持ち主のいる実行（lease 切れを含む）・更新したばかりの実行・追いついた実行・グラフの世代のほうが新しい実行は返さない。</summary>
    [SkippableFact]
    public async Task ListLagging_ReturnsOnlyIdleLaggingExecutions()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var unownedId = await StartProjectedExecutionAsync();
        var expiredId = await StartProjectedExecutionAsync();
        var ownedId = await StartProjectedExecutionAsync();
        var terminalId = await StartProjectedExecutionAsync();
        var recentId = await StartProjectedExecutionAsync();
        var caughtUpId = await StartProjectedExecutionAsync();
        var excludedId = await StartProjectedExecutionAsync();
        var newerGraphId = await StartProjectedExecutionAsync();

        // 遅れと lease 切れは、ホストの追いつきと所有の回復に先に拾われないように、検索と同じトランザクションの中だけで作る。
        await using var uow = await BeginAsync();
        var db = uow.GetDb();
        var oneMinute = TimeSpan.FromMinutes(1);
        await SetCheckpointStateAsync(db, unownedId, "Running", lease: null, oneMinute, projectedSeq: 1);
        await SetCheckpointStateAsync(db, expiredId, "Running", -oneMinute, oneMinute, projectedSeq: 1);
        await SetCheckpointStateAsync(db, ownedId, "Running", 5 * oneMinute, oneMinute, projectedSeq: 1);
        await SetCheckpointStateAsync(db, terminalId, "Completed", lease: null, oneMinute, projectedSeq: 1);
        await SetCheckpointStateAsync(db, recentId, "Running", lease: null, TimeSpan.Zero, projectedSeq: 1);
        await SetCheckpointStateAsync(db, caughtUpId, "Running", lease: null, oneMinute, projectedSeq: 2);
        await SetCheckpointStateAsync(db, excludedId, "Running", lease: null, oneMinute, projectedSeq: 1);
        await SetCheckpointStateAsync(db, newerGraphId, "Running", lease: null, oneMinute, projectedSeq: 1);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE execution_graph_snapshots SET owner_generation = 2 WHERE execution_id = {newerGraphId}");
        var nowUtc = DateTime.UtcNow;

        // Act
        var ids = await NewGraphRepository().ListLaggingExecutionIdsAsync(
            uow,
            new LaggingProjectionQuery(nowUtc.AddSeconds(-10), [excludedId], Limit: 1000),
            CancellationToken.None);

        // Assert
        Guid[] seeded = [unownedId, expiredId, ownedId, terminalId, recentId, caughtUpId, excludedId, newerGraphId];
        Assert.Equal(new[] { unownedId, terminalId }.Order(), ids.Intersect(seeded).Order());
    }

    /// <summary>
    /// 待機の保存より前に Engine から作ったグラフの書き込みが、Checkpoint からの投影のコミットを待ってから動いても、待機を含むグラフを上書きしない。
    /// </summary>
    /// <remarks>開始のトランザクションが待機の保存に追い越された場面（待機に入ったのに <c>/waits</c> が空のまま止まった不具合）にあたる。</remarks>
    [SkippableFact]
    public async Task StaleEngineGraph_WaitingForCheckpointProjection_DoesNotOverwrite()
    {
        // Arrange: 待機の保存は済み、投影はまだ。Checkpoint からの投影を、書いた後・コミットの前で止める。
        SkipIfDockerUnavailable();
        const string waitGraphJson = """{"nodes":[{"nodeId":"start"},{"nodeId":"wait"}],"edges":[]}""";
        var executionId = await StartProjectedExecutionAsync();
        await using (var db = CreateDbContext())
            await SetCheckpointStateAsync(db, executionId, "Running", lease: null, TimeSpan.Zero, projectedSeq: 0);
        await using var projection = await BeginAsync();
        var projected = await NewGraphRepository().TryWriteGraphFromCheckpointAsync(
            projection, executionId, waitGraphJson, new ExecutionGraphSource(1, 2), CancellationToken.None);
        await projection.SaveChangesAsync(CancellationToken.None);
        await using var start = await BeginAsync();

        // Act
        var staleWrite = new ExecutionRepository().UpdateExecutionAndSnapshotAsync(
            start, executionId, "Running", StaleGraphJson, new ExecutionGraphSource(1, 0), CancellationToken.None);
        var finishedBeforeCommit = await Task.WhenAny(staleWrite, Task.Delay(TimeSpan.FromMilliseconds(300))) == staleWrite;
        await projection.CommitAsync(CancellationToken.None);
        var result = await staleWrite.WaitAsync(StepTimeout);
        await start.SaveChangesAsync(CancellationToken.None);
        await start.CommitAsync(CancellationToken.None);

        // Assert
        Assert.True(projected);
        Assert.False(finishedBeforeCommit);
        Assert.Equal(ExecutionProjectionWriteResult.StatusOnly, result);
        Assert.Equal(waitGraphJson, (await ReadSnapshotAsync(executionId)).GraphJson);
    }

    private static ExecutionGraphProjectionRepository NewGraphRepository() => new(new ExecutionRepository());

    private async Task RunCatchUpAsync()
    {
        var catchUp = Fixture.Factory!.Services.GetServices<IHostedService>()
            .OfType<ExecutionProjectionCatchUpHostedService>()
            .Single();
        await catchUp.EnqueueLaggingAsync(CancellationToken.None);
    }

    /// <summary>投影の前に止まった状態を作る（グラフは古く、反映済みの連番は 0、Checkpoint の更新は 1 分前）。</summary>
    private async Task RewindProjectionAsync(Guid executionId)
    {
        await using var db = CreateDbContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE execution_graph_snapshots SET graph_json = {StaleGraphJson}, projected_seq = 0 WHERE execution_id = {executionId};
            UPDATE execution_runtime_checkpoints SET updated_at = now() - interval '1 minute' WHERE execution_id = {executionId};
            """);
    }

    private async Task<ExecutionGraphSnapshotRow> WaitUntilProjectedAsync(Guid executionId)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (DateTime.UtcNow < deadline)
        {
            await using var db = CreateDbContext();
            var checkpointSeq = await db.ExecutionCheckpoints
                .Where(x => x.ExecutionId == executionId)
                .Select(x => x.CheckpointSeq)
                .SingleAsync();
            var snapshot = await ReadSnapshotAsync(executionId);
            if (checkpointSeq > 0 && snapshot.ProjectedSeq == checkpointSeq)
                return snapshot;

            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }

        throw new TimeoutException($"投影が追いつかなかった: {executionId:D}");
    }

    private async Task<ExecutionGraphSnapshotRow> ReadSnapshotAsync(Guid executionId)
    {
        await using var db = CreateDbContext();
        return await db.ExecutionGraphSnapshots.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.ExecutionId == executionId);
    }

    /// <summary>待機で止まり、投影も追いついた実行を作る。</summary>
    private async Task<Guid> StartProjectedExecutionAsync()
    {
        var executionId = await StartParkedExecutionAsync();
        await WaitUntilProjectedAsync(executionId);
        return executionId;
    }

    /// <summary>実行を、世代 1・保存の連番 2 の Checkpoint と、指定の状態・lease・更新時刻・反映済みの連番にする。</summary>
    private static async Task SetCheckpointStateAsync(
        CoreDbContext db,
        Guid executionId,
        string status,
        TimeSpan? lease,
        TimeSpan updatedAgo,
        long projectedSeq)
    {
        var nowUtc = DateTime.UtcNow;
        var workerId = lease is null ? null : "worker-a";
        var leaseUntil = nowUtc + lease;
        var updatedAt = nowUtc - updatedAgo;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE executions SET status = {status} WHERE execution_id = {executionId};
            UPDATE execution_runtime_checkpoints
            SET owner_worker_id = {workerId}, lease_until = {leaseUntil}, owner_generation = 1, checkpoint_seq = 2, updated_at = {updatedAt}
            WHERE execution_id = {executionId};
            UPDATE execution_graph_snapshots SET projected_seq = {projectedSeq}, owner_generation = 1 WHERE execution_id = {executionId};
            """);
    }

    private async Task<Guid> StartParkedExecutionAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var username = $"user-{suffix}";
        var principalId = await _seeder.SeedUserAsync(username, "Password1!");
        var projectId = await _seeder.SeedProjectWithAccessAsync(
            ScenarioTenantIds.DefaultTenantId,
            principalId,
            ProjectAccessRole.Admin);
        var login = await _http.LoginAsync("default", username, "Password1!");
        using var client = _http.CreateAuthenticatedClient(login.AccessToken, "default");

        using var createResponse = await client.PostAsJsonAsync("/v1/definitions", new
        {
            name = $"scenario-projection-catch-up-{suffix}",
            yaml = WorkflowYamlFixtures.WaitWorkflow(suffix),
            projectId
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var definition = await createResponse.Content.ReadFromJsonAsync<JsonElement>();

        using var startResponse = await client.PostAsJsonAsync("/v1/executions", new
        {
            definitionId = definition.GetProperty("displayId").GetString()
        });
        Assert.Equal(HttpStatusCode.Created, startResponse.StatusCode);
        var started = await startResponse.Content.ReadFromJsonAsync<JsonElement>();
        await ExecutionSettleProbe.WaitUntilAsync(
            client,
            started.GetProperty("displayId").GetString()!,
            snapshot => snapshot.Waits.Count == 1,
            "waits が 1 件");
        return started.GetProperty("resourceId").GetGuid();
    }

    /// <summary>UnitOfWork を作り、READ COMMITTED のトランザクションを始める。DbContext の破棄は UnitOfWork の破棄が担う。</summary>
    private async Task<ICoreUnitOfWork> BeginAsync()
    {
#pragma warning disable CA2000 // CoreUnitOfWork.DisposeAsync が DbContext を破棄する。
        var uow = new CoreUnitOfWork(CreateDbContext());
#pragma warning restore CA2000
        await uow.BeginTransactionAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        return uow;
    }

    private CoreDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<CoreDbContext>().UseNpgsql(Fixture.ConnectionString).Options);
}
