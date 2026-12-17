using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Statevia.Core.Application.Contracts.Services;
using Statevia.Core.Application.Services;
using Statevia.Core.Engine.Abstractions;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>
/// Engine に載っている実行の投影の更新が、所有と Cancel の受け付けをどう扱うかを、実際の Engine と PostgreSQL で確かめるシナリオ。
/// </summary>
/// <remarks>
/// <para>待機で止まった実行の Checkpoint をこのプロセスの Engine に載せ、テストが Worker の代わりに所有を持つ。
/// work item は積まないので、プロセス内の Worker はこの実行に触れない。</para>
/// </remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class ExecutionOwnershipCheckGapsScenarioTests : ScenarioTestBase
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(10);

    private readonly ScenarioDatabaseSeeder _seeder;
    private readonly ScenarioHttpClient _http;
    private readonly ITestOutputHelper _output;

    /// <summary>テストクラスを初期化する。</summary>
    /// <param name="fixture">PostgreSQL コンテナフィクスチャ。</param>
    /// <param name="output">xUnit テスト出力ヘルパー。</param>
    public ExecutionOwnershipCheckGapsScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _seeder = new ScenarioDatabaseSeeder(fixture.ConnectionString);
        _http = new ScenarioHttpClient(fixture.Factory!);
        _output = output;
    }

    /// <summary>受け付けた Cancel のフラグは、適用の前に投影を更新しても消えない。</summary>
    [SkippableFact]
    public async Task UpdateProjection_AfterCancelAccepted_KeepsCancelRequested()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await StartParkedExecutionAsync();
        await using var worker = CreateWorker(executionId);
        await LoadAsOwnerAsync(worker, executionId);
        await using (var db = CreateDbContext())
        {
            await using var uow = new CoreUnitOfWork(db);
            await uow.BeginTransactionAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
            await new ExecutionRepository().MarkCancelRequestedAsync(uow, executionId, CancellationToken.None);
            await uow.CommitAsync(CancellationToken.None);
        }

        Assert.True((await ReadOutcomeAsync(executionId)).CancelRequested);

        // Act
        await worker.UpdateProjectionAsync();

        // Assert
        var outcome = await ReadOutcomeAsync(executionId);
        _output.WriteLine(outcome.ToString());
        Assert.Equal(("Running", true), (outcome.Status, outcome.CancelRequested));
    }

    /// <summary>所有を取り、待機で止まった実行を Checkpoint からこのプロセスの Engine に載せる Worker の代わりを作る。</summary>
    private LoadedWorker CreateWorker(Guid executionId) => new(Fixture.Factory!.Services, executionId);

    /// <summary>実行を読み、<paramref name="worker"/> に所有を取らせて Engine に載せる。</summary>
    private async Task LoadAsOwnerAsync(LoadedWorker worker, Guid executionId)
    {
        await using var db = CreateDbContext();
        var execution = await db.Executions.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.ExecutionId == executionId);
        await worker.LoadAsync(execution);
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
            name = $"scenario-ownership-gaps-{suffix}",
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
        var executionId = started.GetProperty("resourceId").GetGuid();
        await WaitUntilOwnershipReleasedAsync(executionId);
        return executionId;
    }

    /// <summary>プロセス内の Worker が、開始の処理を終えて所有を手放し、work item を消すまで待つ。</summary>
    private async Task WaitUntilOwnershipReleasedAsync(Guid executionId)
    {
        using var timeout = new CancellationTokenSource(StepTimeout);
        while (true)
        {
            await using var db = CreateDbContext();
            var isReleased = await db.ExecutionCheckpoints
                .AnyAsync(x => x.ExecutionId == executionId && x.OwnerWorkerId == null, timeout.Token);
            var hasWorkItem = await db.ExecutionWorkItems.IgnoreQueryFilters()
                .AnyAsync(x => x.ExecutionId == executionId, timeout.Token);
            if (isReleased && !hasWorkItem)
                return;

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }

    private async Task<Outcome> ReadOutcomeAsync(Guid executionId)
    {
        await using var db = CreateDbContext();
        var execution = await db.Executions.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.ExecutionId == executionId);
        var graphJson = await db.ExecutionGraphSnapshots.IgnoreQueryFilters()
            .Where(x => x.ExecutionId == executionId)
            .Select(x => x.GraphJson)
            .SingleAsync();
        var cancelledEvents = await db.EventStore.IgnoreQueryFilters()
            .CountAsync(x => x.ExecutionId == executionId && x.Type == "WorkflowCancelled");
        return new Outcome(execution.Status, execution.CancelRequested, cancelledEvents, graphJson);
    }

    private CoreDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<CoreDbContext>().UseNpgsql(Fixture.ConnectionString).Options);

    /// <summary>DB に残った実行の結果。</summary>
    private sealed record Outcome(string Status, bool CancelRequested, int CancelledEvents, string GraphJson);

    /// <summary>1 つの実行の所有を持ち、Engine に載せている Worker の代わり。</summary>
    private sealed class LoadedWorker(IServiceProvider rootServices, Guid executionId) : IAsyncDisposable
    {
        private readonly IServiceScope _scope = rootServices.CreateScope();

        private IServiceProvider Services => _scope.ServiceProvider;

        private IExecutionService Executions => Services.GetRequiredService<IExecutionService>();

        /// <summary>所有を取ってから、Checkpoint を Engine に載せる。</summary>
        /// <remarks>載荷のサービスは internal なので、リフレクションで呼ぶ。公開の入口（復旧）は、待機中の実行をすぐに降ろす。</remarks>
        public async Task LoadAsync(ExecutionRow execution)
        {
            using var context = EnterTenant();
            var generation = await Executions.BeginOwnedSessionAsync(
                executionId,
                "worker-a",
                TimeSpan.FromMinutes(5),
                CancellationToken.None);
            Assert.NotNull(generation);

            var sessionType = typeof(ExecutionOwnershipTracker).Assembly
                .GetType("Statevia.Core.Application.Services.ExecutionEngineSession", throwOnError: true)!;
            var load = sessionType.GetMethod(
                "EnsureEngineRuntimeLoadedForMutationAsync",
                BindingFlags.Instance | BindingFlags.Public)!;
            await (Task)load.Invoke(
                Services.GetRequiredService(sessionType),
                [executionId, execution, CancellationToken.None])!;
            Assert.NotNull(Services.GetRequiredService<IExecutionEngine>().GetSnapshot(executionId.ToString()));
        }

        public async Task UpdateProjectionAsync()
        {
            using var context = EnterTenant();
            await Executions.UpdateProjectionFromEngineAsync(executionId, CancellationToken.None);
        }

        public void Unload() => Services.GetRequiredService<IExecutionEngine>().Unload(executionId.ToString());

        public ValueTask DisposeAsync()
        {
            Services.GetRequiredService<ExecutionOwnershipTracker>().Clear(executionId);
            Unload();
            _scope.Dispose();
            return ValueTask.CompletedTask;
        }

        private IDisposable EnterTenant() =>
            Services.GetRequiredService<ITenantContextAccessor>().SetContext(new TenantContextState(
                ScenarioTenantIds.DefaultTenantId,
                "default",
                PrincipalId: null,
                TenantLifecycle.Active,
                new HashSet<string>(StringComparer.Ordinal) { WellKnownPermissionKeys.ExecutionsWrite }));
    }
}
