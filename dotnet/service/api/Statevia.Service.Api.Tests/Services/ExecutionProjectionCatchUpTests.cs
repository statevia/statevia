using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Statevia.Core.Application.Services;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.ExecutionGraphs;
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

    /// <summary>グラフが保存より遅れていれば、Engine の書き出しと同じ JSON を書き、連番を進める。</summary>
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
        Assert.Equal(5, snapshot.ProjectedSeq);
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

    /// <summary>終端の実行なら、最後のグラフを書いて Checkpoint の行を消す。動いている実行の行は残す。</summary>
    /// <param name="status">実行の状態。</param>
    /// <param name="keepsCheckpoint">Checkpoint の行が残るか。</param>
    [Theory]
    [InlineData("Completed", false)]
    [InlineData("Cancelled", false)]
    [InlineData("Running", true)]
    public async Task ProjectAsync_WhenTerminal_WritesGraphAndDeletesCheckpoint(string status, bool keepsCheckpoint)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var graph = CreateGraph();
        var executionId = await SeedAsync(db, new Seed { Status = status, CheckpointJson = SerializeCheckpoint(graph) });

        // Act
        await CreateProjector(db).ProjectAsync(executionId, CancellationToken.None);

        // Assert
        Assert.Equal(graph.ExportJson(), (await ReadSnapshotAsync(db, executionId)).GraphJson);
        Assert.Equal(keepsCheckpoint, await HasCheckpointAsync(db, executionId));
    }

    /// <summary>所有中に最後の断面まで反映済みの終端の実行も、所有を手放した後に追いつきの対象になり、グラフはそのままで Checkpoint だけを消す。</summary>
    [Fact]
    public async Task ProjectAsync_WhenTerminalAlreadyProjected_DeletesCheckpointAndKeepsGraph()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = await SeedAsync(db, new Seed
        {
            Status = "Completed",
            CheckpointJson = SerializeCheckpoint(CreateGraph()),
            ProjectedSeq = 5
        });

        // Act
        var lagging = await new TestCoreTransactionExecutor(new TestCoreUnitOfWorkFactory(db.Factory)).ExecuteReadOnlyAsync(
            (uow, ct) => CreateGraphs().ListLaggingExecutionIdsAsync(
                uow, new LaggingProjectionQuery(DateTime.UtcNow, [], Limit: 10), ct),
            CancellationToken.None);
        await CreateProjector(db).ProjectAsync(executionId, CancellationToken.None);

        // Assert
        Assert.Equal([executionId], lagging);
        Assert.Equal(StaleGraphJson, (await ReadSnapshotAsync(db, executionId)).GraphJson);
        Assert.False(await HasCheckpointAsync(db, executionId));
    }

    /// <summary>Worker が動かしている実行も、保存済みの Checkpoint のグラフを書く。終端でも、所有を手放すまで Checkpoint は消さない。</summary>
    /// <param name="status">実行の状態。</param>
    [Theory]
    [InlineData("Running")]
    [InlineData("Cancelled")]
    public async Task ProjectAsync_WhenOwned_WritesGraphAndKeepsCheckpoint(string status)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var graph = CreateGraph();
        var executionId = await SeedAsync(
            db, new Seed { Status = status, OwnerWorkerId = "worker-1", CheckpointJson = SerializeCheckpoint(graph) });

        // Act
        await CreateProjector(db).ProjectAsync(executionId, CancellationToken.None);

        // Assert
        var snapshot = await ReadSnapshotAsync(db, executionId);
        Assert.Equal((graph.ExportJson(), 5L), (snapshot.GraphJson, snapshot.ProjectedSeq));
        Assert.True(await HasCheckpointAsync(db, executionId));
    }

    /// <summary>終端の実行の所有を手放すとき、中身を保存していない行は消し、保存してあれば投影のために残す。</summary>
    /// <param name="checkpointSeq">保存の連番。グラフに反映済みの連番は 4。</param>
    /// <param name="keepsCheckpoint">Checkpoint の行が残るか。</param>
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(5, true)]
    public async Task TryClearOwnershipAsync_WhenTerminal_DeletesOnlyEmptyCheckpoint(long checkpointSeq, bool keepsCheckpoint)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = await SeedAsync(
            db, new Seed { Status = "Completed", OwnerWorkerId = "worker-1", CheckpointSeq = checkpointSeq });

        // Act
        var cleared = await new TestCoreTransactionExecutor(new TestCoreUnitOfWorkFactory(db.Factory)).ExecuteReadCommittedAsync(
            (uow, ct) => new PostgresExecutionCheckpointStore().TryClearOwnershipAsync(uow, executionId, ownerGeneration: 2, ct),
            CancellationToken.None);

        // Assert
        Assert.True(cleared);
        Assert.Equal(keepsCheckpoint, await HasCheckpointAsync(db, executionId));
    }

    /// <summary>書かない条件のどれかに当たれば、グラフを変えない。</summary>
    /// <param name="reason">書かない理由。</param>
    [Theory]
    [InlineData("中身を保存していない")]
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

    /// <summary>追いつきは、遅れた実行だけを、Worker が動かしているものも含めて投影キューに積む。</summary>
    [Fact]
    public async Task EnqueueLaggingAsync_EnqueuesOnlyEligibleExecutions()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        Guid[] laggingIds = [await SeedAsync(db, new Seed()), await SeedAsync(db, new Seed { OwnerWorkerId = "worker-1" })];
        Guid[] otherIds =
        [
            await SeedAsync(db, new Seed { CheckpointUpdatedAt = DateTime.UtcNow }),
            await SeedAsync(db, Ineligible("反映済み")),
            await SeedAsync(db, Ineligible("反映済み") with { Status = "Cancelled", OwnerWorkerId = "worker-1" })
        ];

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
        Assert.Equal(2, count);
        Assert.All(laggingIds, id => Assert.False(queue.DrainAsync(id, CancellationToken.None).IsCompleted));
        Assert.All(otherIds, id => Assert.True(queue.DrainAsync(id, CancellationToken.None).IsCompletedSuccessfully));
    }

    /// <summary>投影の進みは、保存の連番まで反映済みのときだけ、追いついたと答える。終端なら、中身のある Checkpoint が残っている間は、最後のグラフがまだなので追いついていない。</summary>
    /// <param name="status">実行の状態。</param>
    /// <param name="ownerWorkerId">持ち主の Worker。</param>
    /// <param name="projectedSeq">反映済みの連番（保存の連番は 5）。</param>
    /// <param name="expected">追いついたと答えるか。</param>
    [Theory]
    [InlineData("Running", null, 5, true)]
    [InlineData("Running", null, 4, false)]
    [InlineData("Running", "worker-1", 5, true)]
    [InlineData("Completed", null, 5, false)]
    [InlineData("Completed", "worker-1", 5, false)]
    public async Task TryGetProgressAsync_IsUpToDateOnlyWhenProjected(
        string status,
        string? ownerWorkerId,
        long projectedSeq,
        bool expected)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = await SeedAsync(
            db,
            new Seed { Status = status, OwnerWorkerId = ownerWorkerId, ProjectedSeq = projectedSeq });
        await using var uow = await new TestCoreUnitOfWorkFactory(db.Factory).CreateAsync();

        // Act
        var progress = await CreateGraphs().TryGetProgressAsync(uow, executionId, CancellationToken.None);

        // Assert
        Assert.Equal((status, expected), (progress!.Status, progress.IsUpToDate));
    }

    /// <summary>終端の親は、分岐の子孫がすべて終端になってグラフも追いつくまで、追いついたと答えない。</summary>
    /// <param name="childStatus">孫の実行の状態。</param>
    /// <param name="childProjectedSeq">孫のグラフに反映済みの連番。</param>
    /// <param name="expected">追いついたと答えるか。</param>
    /// <param name="checkpointSeq">孫の保存の連番。0 は中身の無い行。</param>
    [Theory]
    [InlineData("Completed", 4, false)]
    [InlineData("Completed", 0, true, 0)]
    [InlineData("Running", 0, false, 0)]
    [InlineData("Running", 4, false)]
    [InlineData("Running", 5, false)]
    public async Task TryGetProgressAsync_WhenTerminalParent_WaitsForDescendants(string childStatus, long childProjectedSeq, bool expected, long checkpointSeq = 5)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var parentId = await SeedAsync(db, new Seed { Status = "Completed", CheckpointSeq = 0 });
        var childId = await SeedAsync(db, new Seed { Status = "Completed", CheckpointSeq = 0 });
        var grandchildId = await SeedAsync(db, new Seed { Status = childStatus, ProjectedSeq = childProjectedSeq, CheckpointSeq = checkpointSeq });
        await using (var context = db.Factory.CreateDbContext())
        {
            context.ExecutionBranches.AddRange(NewBranch(parentId, childId), NewBranch(childId, grandchildId));
            await context.SaveChangesAsync();
        }

        await using var uow = await new TestCoreUnitOfWorkFactory(db.Factory).CreateAsync();

        // Act
        var progress = await CreateGraphs().TryGetProgressAsync(uow, parentId, CancellationToken.None);

        // Assert
        Assert.Equal(expected, progress!.IsUpToDate);
    }

    /// <summary>Checkpoint を消す前の反映は、持ち主がいても、まだ反映していない保存をグラフに書き、Checkpoint は消さない。</summary>
    [Fact]
    public async Task ProjectBeforeDiscardAsync_WhenOwnedAndLagging_WritesGraphAndKeepsCheckpoint()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var graph = CreateGraph();
        var executionId = await SeedAsync(db, new Seed { OwnerWorkerId = "worker-1", CheckpointJson = SerializeCheckpoint(graph) });

        // Act
        await CreateProjector(db).ProjectBeforeDiscardAsync(executionId, CancellationToken.None);

        // Assert
        Assert.Equal(graph.ExportJson(), (await ReadSnapshotAsync(db, executionId)).GraphJson);
        Assert.True(await HasCheckpointAsync(db, executionId));
    }

    private static ExecutionBranchRow NewBranch(Guid parentId, Guid childId) =>
        new()
        {
            ParentExecutionId = parentId,
            ForkNodeId = "fork",
            JoinState = "Join",
            BranchState = "Branch",
            ExecutionId = childId,
            Status = ExecutionBranchStatuses.Running,
            CreatedAt = OldUtc,
            UpdatedAt = OldUtc
        };

    private static async Task<bool> HasCheckpointAsync(SqliteTestDatabase db, Guid executionId)
    {
        await using var context = db.Factory.CreateDbContext();
        return await context.ExecutionCheckpoints.AnyAsync(x => x.ExecutionId == executionId);
    }

    private static Seed Ineligible(string reason) => reason switch
    {
        "中身を保存していない" => new Seed { CheckpointSeq = 0 },
        "反映済み" => new Seed { ProjectedSeq = 5 },
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "未定義の理由。")
    };

    private static ExecutionGraph CreateGraph()
    {
        var graph = new ExecutionGraph();
        graph.AddNode("First");
        return graph;
    }

    /// <summary>グラフを 1 つ持つ Checkpoint の JSON を作る。</summary>
    internal static string SerializeCheckpoint(ExecutionGraph graph) =>
        JsonSerializer.Serialize(
            new ExecutionRuntimeCheckpoint
            {
                ExecutionId = Guid.NewGuid().ToString(),
                DefinitionName = "def",
                ActiveStates = [],
                StateOccurrences = new Dictionary<string, int>(),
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

        public long ProjectedSeq { get; init; } = 4;

        public string CheckpointJson { get; init; } = "{}";

        public DateTime CheckpointUpdatedAt { get; init; } = OldUtc;

        public string? OwnerWorkerId { get; init; }

        public long CheckpointSeq { get; init; } = 5;
    }
}
