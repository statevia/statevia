using System.Data;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>
/// 同じ実行への投影の書き込みが並行するときに、終端の投影が失われないことを PostgreSQL で確かめるシナリオ。
/// </summary>
/// <remarks>
/// <para>投影キューと checkpoint の persist は、同じ実行の投影を別々のトランザクションで書く。
/// 遅れた <c>Running</c> の書き込みが、あとからコミットした <c>Completed</c> を上書きすると、実行は ACTIVE のまま止まる。</para>
/// <para>行ロックと READ COMMITTED の振る舞いに依存するので、SQLite ではなく PostgreSQL で確かめる。</para>
/// </remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class ExecutionProjectionWriteRaceScenarioTests : ScenarioTestBase
{
    private const string StaleRunningGraphJson = """{"nodes":[{"nodeId":"start"}],"edges":[]}""";
    private const string CompletedGraphJson = """{"nodes":[{"nodeId":"start"},{"nodeId":"finish"}],"edges":[]}""";
    private static readonly TimeSpan RaceStepTimeout = TimeSpan.FromSeconds(10);

    private readonly ScenarioDatabaseSeeder _seeder;
    private readonly ScenarioHttpClient _http;

    /// <summary>テストクラスを初期化する。</summary>
    /// <param name="fixture">PostgreSQL コンテナフィクスチャ。</param>
    /// <param name="output">xUnit テスト出力ヘルパー。</param>
    public ExecutionProjectionWriteRaceScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _seeder = new ScenarioDatabaseSeeder(fixture.ConnectionString);
        _http = new ScenarioHttpClient(fixture.Factory!);
    }

    /// <summary>
    /// Running の書き込みが最初の SQL のあとで止まっているあいだに Completed がコミットされても、
    /// Running の書き込みは Completed と完了の graph を上書きしない。
    /// </summary>
    [SkippableFact]
    public async Task WriteProgress_RunningStalledWhileCompletedCommits_KeepsCompleted()
    {
        // Arrange: Wait で止まった実行を用意する（Worker はこの実行に触れない）
        SkipIfDockerUnavailable();
        var executionId = await StartParkedExecutionAsync();
        var repository = new ExecutionRepository();
        var pause = new PauseAfterFirstCommandInterceptor();

        // Act: Running の書き込みを最初の SQL のあとで止め、その間に Completed を書いてから再開する
        var staleRunningWrite = WriteProjectionAsync(
            repository,
            executionId,
            ExecutionProjectionStatuses.Running,
            StaleRunningGraphJson,
            pause);
        await pause.FirstCommandExecuted.WaitAsync(RaceStepTimeout);

        var completedWrite = WriteProjectionAsync(
            repository,
            executionId,
            ExecutionProjectionStatuses.Completed,
            CompletedGraphJson,
            interceptor: null);
        await Task.WhenAny(completedWrite, WaitUntilAnySessionWaitsOnLockAsync()).WaitAsync(RaceStepTimeout);

        pause.Release();
        await staleRunningWrite.WaitAsync(RaceStepTimeout);
        await completedWrite.WaitAsync(RaceStepTimeout);

        // Assert
        var (status, graphJson) = await ReadProjectionAsync(executionId);
        Assert.Equal(ExecutionProjectionStatuses.Completed, status);
        Assert.Equal(CompletedGraphJson, graphJson);
    }

    /// <summary>
    /// Completed の書き込みがコミットする前に始まった Running の書き込みは、行ロックを待った後で Completed と完了の graph を上書きしない。
    /// </summary>
    [SkippableFact]
    public async Task WriteProgress_RunningWaitsForCompleted_KeepsCompleted()
    {
        // Arrange: Completed の書き込みを、行ロックを取ったところで止める
        SkipIfDockerUnavailable();
        var executionId = await StartParkedExecutionAsync();
        var repository = new ExecutionRepository();
        var pause = new PauseAfterFirstCommandInterceptor();
        var completedWrite = WriteProjectionAsync(
            repository,
            executionId,
            ExecutionProjectionStatuses.Completed,
            CompletedGraphJson,
            pause);
        await pause.FirstCommandExecuted.WaitAsync(RaceStepTimeout);

        // Act
        var staleRunningWrite = WriteProjectionAsync(
            repository,
            executionId,
            ExecutionProjectionStatuses.Running,
            StaleRunningGraphJson,
            interceptor: null);
        await WaitUntilAnySessionWaitsOnLockAsync().WaitAsync(RaceStepTimeout);
        pause.Release();
        await completedWrite.WaitAsync(RaceStepTimeout);
        await staleRunningWrite.WaitAsync(RaceStepTimeout);

        // Assert
        var (status, graphJson) = await ReadProjectionAsync(executionId);
        Assert.Equal(ExecutionProjectionStatuses.Completed, status);
        Assert.Equal(CompletedGraphJson, graphJson);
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
            name = $"scenario-projection-race-{suffix}",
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

    private async Task WriteProjectionAsync(
        ExecutionRepository repository,
        Guid executionId,
        string status,
        string graphJson,
        IInterceptor? interceptor)
    {
        await using var db = CreateDbContext(interceptor);
        await using var uow = new CoreUnitOfWork(db);
        await uow.BeginTransactionAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        // 状態の記録とグラフの投影は別のトランザクションだが、どちらも実行の行のロックから始めて、終端なら書かない。
        if (status == ExecutionProjectionStatuses.Completed)
        {
            await repository.WriteTerminalStatusAndGraphAsync(uow, executionId, status, graphJson, CancellationToken.None);
        }
        else
        {
            await repository.TryMarkRunningAsync(uow, executionId, CancellationToken.None);
            await new ExecutionGraphProjectionRepository(repository)
                .TryWriteGraphFromCheckpointAsync(uow, executionId, graphJson, checkpointSeq: long.MaxValue, CancellationToken.None);
        }

        await uow.SaveChangesAsync(CancellationToken.None);
        await uow.CommitAsync(CancellationToken.None);
    }

    private async Task<(string Status, string GraphJson)> ReadProjectionAsync(Guid executionId)
    {
        await using var db = CreateDbContext(interceptor: null);
        var status = await db.Executions.IgnoreQueryFilters()
            .Where(x => x.ExecutionId == executionId)
            .Select(x => x.Status)
            .SingleAsync();
        var graphJson = await db.ExecutionGraphSnapshots.IgnoreQueryFilters()
            .Where(x => x.ExecutionId == executionId)
            .Select(x => x.GraphJson)
            .SingleAsync();
        return (status, graphJson);
    }

    /// <summary>このデータベースのどれかのセッションが行ロックを待つまで待つ。</summary>
    private async Task WaitUntilAnySessionWaitsOnLockAsync()
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'",
            connection);
        while ((long)(await command.ExecuteScalarAsync())! == 0)
            await Task.Delay(TimeSpan.FromMilliseconds(20));
    }

    private CoreDbContext CreateDbContext(IInterceptor? interceptor)
    {
        var builder = new DbContextOptionsBuilder<CoreDbContext>().UseNpgsql(Fixture.ConnectionString);
        if (interceptor is not null)
            builder.AddInterceptors(interceptor);
        return new CoreDbContext(builder.Options);
    }

    /// <summary>最初の SQL の実行が終わったところで止まり、<see cref="Release"/> まで次へ進まないインターセプター。</summary>
    private sealed class PauseAfterFirstCommandInterceptor : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _firstCommandExecuted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _executedCount;

        public Task FirstCommandExecuted => _firstCommandExecuted.Task;

        public void Release() => _released.TrySetResult();

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            await PauseIfFirstAsync();
            return result;
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            await PauseIfFirstAsync();
            return result;
        }

        public override async ValueTask<object?> ScalarExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            object? result,
            CancellationToken cancellationToken = default)
        {
            await PauseIfFirstAsync();
            return result;
        }

        private async Task PauseIfFirstAsync()
        {
            if (Interlocked.Increment(ref _executedCount) != 1)
                return;

            _firstCommandExecuted.TrySetResult();
            await _released.Task;
        }
    }
}
