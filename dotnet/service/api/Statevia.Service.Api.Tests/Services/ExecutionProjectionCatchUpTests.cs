using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Statevia.Core.Application.Services;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.ExecutionGraphs;
using Statevia.Infrastructure.Persistence;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Configuration;
using Statevia.Service.Api.Services;
using Statevia.Service.Api.Tests.Infrastructure;
using System.Text.Json;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>保存済みの Checkpoint からの投影と、遅れた実行の追いつきの、条件ごとの検証（SQLite）。</summary>
/// <remarks>実際のホストと PostgreSQL での流れは、シナリオテストの <c>ExecutionProjectionCatchUpScenarioTests</c> が確かめる。</remarks>
public sealed class ExecutionProjectionCatchUpTests
{
    private const string StaleGraphJson = """{"nodes":[],"edges":[]}""";
    private static readonly Guid ProjectId = Guid.NewGuid();
    private static readonly DateTime OldUtc = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>持ち主のいない実行のグラフが保存より遅れていれば、Engine の書き出しと同じ JSON を書き、連番と世代を進める。</summary>
    [Fact]
    public async Task ProjectAsync_WhenGraphLags_WritesCheckpointGraph()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var graph = CreateGraph();
        var executionId = await SeedAsync(db, new Seed { CheckpointJson = SerializeCheckpoint(graph) });

        // Act
        await CreateProjector(db).ProjectAsync(executionId, CancellationToken.None);

        // Assert
        var snapshot = await ReadSnapshotAsync(db, executionId);
        Assert.Equal(graph.ExportJson(), snapshot.GraphJson);
        Assert.Equal((2L, 5L), (snapshot.OwnerGeneration, snapshot.ProjectedSeq));
        Assert.True(snapshot.UpdatedAt > OldUtc);
    }

    /// <summary>グラフの中身が同じなら、連番だけを進め、更新時刻は変えない（SSE で同じグラフを送り直さないため）。</summary>
    [Fact]
    public async Task ProjectAsync_WhenGraphIsSame_AdvancesSequenceOnly()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var graph = CreateGraph();
        var executionId = await SeedAsync(
            db,
            new Seed { CheckpointJson = SerializeCheckpoint(graph), GraphJson = graph.ExportJson() });

        // Act
        await CreateProjector(db).ProjectAsync(executionId, CancellationToken.None);

        // Assert
        var snapshot = await ReadSnapshotAsync(db, executionId);
        Assert.Equal(5, snapshot.ProjectedSeq);
        Assert.Equal(OldUtc, snapshot.UpdatedAt);
    }

    /// <summary>書かない条件のどれかに当たれば、グラフを変えない。</summary>
    /// <param name="reason">書かない理由。</param>
    [Theory]
    [InlineData("持ち主がいる")]
    [InlineData("中身を保存していない")]
    [InlineData("実行が終端")]
    [InlineData("グラフの世代が新しい")]
    [InlineData("反映済み")]
    public async Task ProjectAsync_WhenNotEligible_KeepsGraph(string reason)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var seed = Ineligible(reason) with { CheckpointJson = SerializeCheckpoint(CreateGraph()) };
        var executionId = await SeedAsync(db, seed);

        // Act
        await CreateProjector(db).ProjectAsync(executionId, CancellationToken.None);

        // Assert
        var snapshot = await ReadSnapshotAsync(db, executionId);
        Assert.Equal(StaleGraphJson, snapshot.GraphJson);
        Assert.Equal(seed.ProjectedSeq, snapshot.ProjectedSeq);
    }

    /// <summary>読めない Checkpoint は例外にし、グラフを変えない。</summary>
    [Fact]
    public async Task ProjectAsync_WhenCheckpointIsUnreadable_Throws()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = await SeedAsync(db, new Seed { CheckpointJson = "[]" });

        // Act
        var exception = await Record.ExceptionAsync(
            () => CreateProjector(db).ProjectAsync(executionId, CancellationToken.None));

        // Assert
        Assert.IsType<InvalidOperationException>(exception);
        Assert.Equal(StaleGraphJson, (await ReadSnapshotAsync(db, executionId)).GraphJson);
    }

    /// <summary>追いつきは、書ける条件を満たす遅れた実行だけを投影キューに積む。</summary>
    [Fact]
    public async Task EnqueueLaggingAsync_EnqueuesOnlyEligibleExecutions()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var laggingId = await SeedAsync(db, new Seed());
        string[] reasons = ["持ち主がいる", "実行が終端", "グラフの世代が新しい", "反映済み"];
        var otherIds = new List<Guid> { await SeedAsync(db, new Seed { CheckpointUpdatedAt = DateTime.UtcNow }) };
        foreach (var reason in reasons)
            otherIds.Add(await SeedAsync(db, Ineligible(reason)));

        await using var services = BuildServices(db);
        var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
        using var queue = new ExecutionProjectionUpdateQueueService(
            scopeFactory,
            Options.Create(new ExecutionProjectionQueueOptions { MaxGlobalQueueSize = 10 }),
            NullLogger<ExecutionProjectionUpdateQueueService>.Instance);
        using var sut = new ExecutionProjectionCatchUpHostedService(
            scopeFactory, queue, NullLogger<ExecutionProjectionCatchUpHostedService>.Instance);

        // Act
        var count = await sut.EnqueueLaggingAsync(CancellationToken.None);

        // Assert
        // キューは動かしていないので、積んだ実行の Drain だけが終わらない。
        Assert.Equal(1, count);
        Assert.False(queue.DrainAsync(laggingId, CancellationToken.None).IsCompleted);
        Assert.All(otherIds, id => Assert.True(queue.DrainAsync(id, CancellationToken.None).IsCompletedSuccessfully));
    }

    /// <summary>投影の進みは、持ち主がいなくて保存の連番まで反映済みのときだけ、追いついたと答える。</summary>
    /// <param name="ownerWorkerId">持ち主の Worker。</param>
    /// <param name="projectedSeq">反映済みの連番（保存の連番は 5）。</param>
    /// <param name="expected">追いついたと答えるか。</param>
    [Theory]
    [InlineData(null, 5, true)]
    [InlineData(null, 4, false)]
    [InlineData("worker-1", 5, false)]
    public async Task TryGetProgressAsync_IsUpToDateOnlyWhenUnownedAndProjected(
        string? ownerWorkerId,
        long projectedSeq,
        bool expected)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = await SeedAsync(
            db,
            new Seed { Status = "Completed", OwnerWorkerId = ownerWorkerId, ProjectedSeq = projectedSeq });
        await using var uow = await new TestCoreUnitOfWorkFactory(db.Factory).CreateAsync();

        // Act
        var progress = await CreateGraphs().TryGetProgressAsync(uow, executionId, CancellationToken.None);

        // Assert
        Assert.Equal(("Completed", expected), (progress!.Status, progress.IsUpToDate));
    }

    private static Seed Ineligible(string reason) => reason switch
    {
        "持ち主がいる" => new Seed { OwnerWorkerId = "worker-1" },
        "中身を保存していない" => new Seed { CheckpointSeq = 0 },
        "実行が終端" => new Seed { Status = "Completed" },
        "グラフの世代が新しい" => new Seed { GraphGeneration = 3 },
        "反映済み" => new Seed { ProjectedSeq = 5 },
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "未定義の理由。")
    };

    private static ExecutionGraph CreateGraph()
    {
        var graph = new ExecutionGraph();
        graph.AddNode("First");
        return graph;
    }

    private static string SerializeCheckpoint(ExecutionGraph graph) =>
        JsonSerializer.Serialize(
            new ExecutionRuntimeCheckpoint
            {
                ExecutionId = Guid.NewGuid().ToString(),
                DefinitionName = "def",
                ActiveStates = [],
                StateAttempts = new Dictionary<string, int>(),
                StateOutputs = new Dictionary<string, JsonElement?>(),
                AppliedPublishClientEventIds = [],
                AppliedCancelClientEventIds = [],
                Context = new CheckpointContextData { States = new Dictionary<string, JsonElement?>() },
                Graph = graph.ExportCheckpoint(),
                Join = new CheckpointJoinData
                {
                    JoinStateResults = new Dictionary<string, IReadOnlyDictionary<string, CheckpointJoinObserved>>(),
                    JoinSourceNodeIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
                    StartedJoins = []
                },
                PendingWaits = []
            },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static ExecutionGraphProjectionRepository CreateGraphs() => new(new ExecutionRepository());

    private static ExecutionCheckpointProjector CreateProjector(SqliteTestDatabase db) =>
        new(
            new PostgresExecutionCheckpointStore(),
            CreateGraphs(),
            new TestCoreTransactionExecutor(new TestCoreUnitOfWorkFactory(db.Factory)),
            NullLogger<ExecutionCheckpointProjector>.Instance);

    private static ServiceProvider BuildServices(SqliteTestDatabase db) =>
        new ServiceCollection()
            .AddScoped<ICoreTransactionExecutor>(
                _ => new TestCoreTransactionExecutor(new TestCoreUnitOfWorkFactory(db.Factory)))
            .AddScoped<IExecutionGraphProjectionRepository>(_ => CreateGraphs())
            .BuildServiceProvider();

    private static async Task<ExecutionGraphSnapshotRow> ReadSnapshotAsync(SqliteTestDatabase db, Guid executionId)
    {
        await using var context = db.Factory.CreateDbContext();
        return await context.ExecutionGraphSnapshots.AsNoTracking().SingleAsync(x => x.ExecutionId == executionId);
    }

    private static async Task<Guid> SeedAsync(SqliteTestDatabase db, Seed seed)
    {
        var executionId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        await using var context = db.Factory.CreateDbContext();
        if (!await context.Projects.AnyAsync(x => x.ProjectId == ProjectId))
            ProjectTestData.AddDefaultProject(context, TestTenantIds.T1TenantId, "t1", ProjectId);

        DefinitionTestData.AddDefinitionWithVersion(
            context, TestTenantIds.T1TenantId, definitionId, $"def-{definitionId:N}", ProjectId, versionId: versionId);
        context.Executions.Add(new ExecutionRow
        {
            ExecutionId = executionId,
            TenantId = TestTenantIds.T1TenantId,
            DefinitionId = definitionId,
            DefinitionVersionId = versionId,
            Status = seed.Status,
            StartedAt = OldUtc,
            UpdatedAt = OldUtc
        });
        context.ExecutionGraphSnapshots.Add(new ExecutionGraphSnapshotRow
        {
            ExecutionId = executionId,
            GraphJson = seed.GraphJson,
            UpdatedAt = OldUtc,
            OwnerGeneration = seed.GraphGeneration,
            ProjectedSeq = seed.ProjectedSeq
        });
        context.ExecutionCheckpoints.Add(new ExecutionCheckpointDocument
        {
            ExecutionId = executionId,
            CheckpointJson = seed.CheckpointJson,
            SchemaVersion = 1,
            UpdatedAt = seed.CheckpointUpdatedAt,
            OwnerWorkerId = seed.OwnerWorkerId,
            OwnerGeneration = 2,
            CheckpointSeq = seed.CheckpointSeq
        });
        await context.SaveChangesAsync();
        return executionId;
    }

    /// <summary>投入する実行。既定は、持ち主がいなくて（世代 2）、保存の連番 5 に対して 4 まで反映した実行中のもの。</summary>
    private sealed record Seed
    {
        public string Status { get; init; } = "Running";

        public string GraphJson { get; init; } = StaleGraphJson;

        public long GraphGeneration { get; init; } = 1;

        public long ProjectedSeq { get; init; } = 4;

        public string CheckpointJson { get; init; } = "{}";

        public DateTime CheckpointUpdatedAt { get; init; } = OldUtc;

        public string? OwnerWorkerId { get; init; }

        public long CheckpointSeq { get; init; } = 5;
    }
}
