using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Statevia.Core.Application.Infrastructure;
using Statevia.Core.Application.Services;
using Statevia.Core.Engine.Engine;
using Statevia.Infrastructure.Persistence;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Tests.Infrastructure;
using System.Text.Json;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>子終端信号と Join 再評価。</summary>
public sealed class ForkChildExecutionCoordinatorJoinAggregationTests
{
    /// <summary>子終端で branch status を更新し親へ ChildCompleted Resume を enqueue する。</summary>
    [Fact]
    public async Task NotifyChildTerminalAsync_UpdatesBranchAndEnqueuesParentResume()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var parentId = Guid.NewGuid();
        var childA = Guid.NewGuid();
        var childB = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await SeedParentAndBranchesAsync(db.Options, parentId, childA, childB, now);

        var workQueue = new CapturingWorkQueue();
        var sut = CreateSut(db.Factory, workQueue);

        // Act
        var signaled = await new TestCoreTransactionExecutor(new TestCoreUnitOfWorkFactory(db.Factory)).ExecuteReadCommittedAsync(
            (uow, ct) => sut.NotifyChildTerminalAsync(
                uow,
                childA,
                ExecutionProjectionStatuses.Completed,
                """{"v":1}""",
                """{"A":{"output":"a-out"}}""",
                """{"x":1}""",
                ct),
            CancellationToken.None);

        // Assert
        Assert.True(signaled);
        Assert.Single(workQueue.Items);
        Assert.Equal(ExecutionWorkItemKinds.Resume, workQueue.Items[0].Kind);
        Assert.Equal(parentId, workQueue.Items[0].ExecutionId);
        Assert.Contains(ExecutionWaitEventNames.ChildCompleted, workQueue.Items[0].Payload, StringComparison.Ordinal);
        Assert.Contains("fork-node-1", workQueue.Items[0].Payload, StringComparison.Ordinal);

        await using var verify = new CoreDbContext(db.Options);
        var row = await verify.ExecutionBranches.SingleAsync(x => x.ExecutionId == childA);
        Assert.Equal(ExecutionBranchStatuses.Completed, row.Status);
        Assert.Equal("""{"v":1}""", row.OutputJson);
        Assert.Equal("""{"A":{"output":"a-out"}}""", row.StatesJson);
        Assert.Equal("""{"x":1}""", row.VarsJson);
    }

    /// <summary>全子 Completed なら候補 input 付き Satisfied を返す。</summary>
    [Fact]
    public async Task EvaluateJoinAsync_WhenAllCompleted_ReturnsSatisfiedWithCandidateInputs()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var parentId = Guid.NewGuid();
        var childA = Guid.NewGuid();
        var childB = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await SeedParentAndBranchesAsync(db.Options, parentId, childA, childB, now);
        await MarkBranchAsync(db.Options, parentId, "A", ExecutionBranchStatuses.Completed, """{"a":true}""", """{"A":{"output":1}}""", """{"shared":"first"}""", now.AddSeconds(1));
        await MarkBranchAsync(db.Options, parentId, "B", ExecutionBranchStatuses.Completed, """{"b":true}""", """{"B":{"output":2},"A":{"output":99}}""", """{"shared":"second"}""", now.AddSeconds(2));

        var sut = CreateSut(db.Factory, new CapturingWorkQueue());

        // Act
        var evaluation = await sut.EvaluateJoinAsync(parentId, "fork-node-1", CancellationToken.None);

        // Assert
        Assert.Equal(ForkJoinEvaluationKind.Satisfied, evaluation.Kind);
        Assert.Equal("Join1", evaluation.JoinState);
        Assert.NotNull(evaluation.CandidateInputs);
        Assert.Equal(2, evaluation.CandidateInputs.Count);
        Assert.True(evaluation.CandidateInputs.ContainsKey("A"));
        Assert.True(evaluation.CandidateInputs.ContainsKey("B"));
        Assert.Equal(JsonValueKind.Object, ((JsonElement)evaluation.CandidateInputs["A"]!).ValueKind);
        Assert.NotNull(evaluation.ContextMerges);
        Assert.Equal(2, evaluation.ContextMerges.Count);
        Assert.True(evaluation.ContextMerges[0].States.ContainsKey("A"));
        Assert.True(evaluation.ContextMerges[1].States.ContainsKey("A"));
        Assert.Equal(99, ((JsonElement)evaluation.ContextMerges[1].States["A"]!).GetProperty("output").GetInt32());
    }

    /// <summary>
    /// 子の終端で取り出した「書いたパスと値」の JSON を、枝の完了順の書き込みとして読む。
    /// </summary>
    [Fact]
    public async Task EvaluateJoinAsync_ReadsBranchVarWritesInCompletionOrder()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var parentId = Guid.NewGuid();
        var childA = Guid.NewGuid();
        var childB = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await SeedParentAndBranchesAsync(db.Options, parentId, childA, childB, now);
        await MarkBranchAsync(db.Options, parentId, "B", ExecutionBranchStatuses.Completed, null, null, SerializeBranchVarWrites("$.vars.order.total", 100), now.AddSeconds(2));
        await MarkBranchAsync(db.Options, parentId, "A", ExecutionBranchStatuses.Completed, null, null, SerializeBranchVarWrites("$.vars.order.status", "charged"), now.AddSeconds(1));
        var sut = CreateSut(db.Factory, new CapturingWorkQueue());

        // Act
        var evaluation = await sut.EvaluateJoinAsync(parentId, "fork-node-1", CancellationToken.None);

        // Assert
        Assert.Equal(ForkJoinEvaluationKind.Satisfied, evaluation.Kind);
        Assert.NotNull(evaluation.ContextMerges);
        var first = Assert.Single(evaluation.ContextMerges[0].VarWrites);
        Assert.Equal(["order", "status"], first.Path);
        Assert.Equal("charged", ((JsonElement)first.Value!).GetString());
        var second = Assert.Single(evaluation.ContextMerges[1].VarWrites);
        Assert.Equal(["order", "total"], second.Path);
        Assert.Equal(100, ((JsonElement)second.Value!).GetInt32());
    }

    /// <summary>一文 Failed なら Failed 評価を返す。</summary>
    [Fact]
    public async Task EvaluateJoinAsync_WhenOneFailed_ReturnsFailed()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var parentId = Guid.NewGuid();
        var childA = Guid.NewGuid();
        var childB = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await SeedParentAndBranchesAsync(db.Options, parentId, childA, childB, now);
        await MarkBranchAsync(db.Options, parentId, "A", ExecutionBranchStatuses.Failed, null, null, null, now);

        var sut = CreateSut(db.Factory, new CapturingWorkQueue());

        // Act
        var evaluation = await sut.EvaluateJoinAsync(parentId, "fork-node-1", CancellationToken.None);

        // Assert
        Assert.Equal(ForkJoinEvaluationKind.Failed, evaluation.Kind);
        Assert.Equal(ExecutionBranchStatuses.Failed, evaluation.FailureStatus);
        Assert.Null(evaluation.CandidateInputs);
    }

    /// <summary>
    /// 先に並ぶ枝が Cancelled、後の枝が Failed のときも、親へ伝える状態は Failed を優先する
    /// （兄弟の取り消しで失敗が取り消しに見えないこと）。
    /// </summary>
    [Fact]
    public async Task EvaluateJoinAsync_WhenCancelledListedBeforeFailed_ReturnsFailedStatus()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var parentId = Guid.NewGuid();
        var childA = Guid.NewGuid();
        var childB = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await SeedParentAndBranchesAsync(db.Options, parentId, childA, childB, now);
        await MarkBranchAsync(db.Options, parentId, "A", ExecutionBranchStatuses.Cancelled, null, null, null, now);
        await MarkBranchAsync(db.Options, parentId, "B", ExecutionBranchStatuses.Failed, null, null, null, now.AddSeconds(1));

        var sut = CreateSut(db.Factory, new CapturingWorkQueue());

        // Act
        var evaluation = await sut.EvaluateJoinAsync(parentId, "fork-node-1", CancellationToken.None);

        // Assert
        Assert.Equal(ForkJoinEvaluationKind.Failed, evaluation.Kind);
        Assert.Equal(ExecutionBranchStatuses.Failed, evaluation.FailureStatus);
    }

    /// <summary>枝が Cancelled だけのときは Cancelled を親へ伝える。</summary>
    [Fact]
    public async Task EvaluateJoinAsync_WhenOnlyCancelled_ReturnsCancelledStatus()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var parentId = Guid.NewGuid();
        var childA = Guid.NewGuid();
        var childB = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await SeedParentAndBranchesAsync(db.Options, parentId, childA, childB, now);
        await MarkBranchAsync(db.Options, parentId, "A", ExecutionBranchStatuses.Cancelled, null, null, null, now);

        var sut = CreateSut(db.Factory, new CapturingWorkQueue());

        // Act
        var evaluation = await sut.EvaluateJoinAsync(parentId, "fork-node-1", CancellationToken.None);

        // Assert
        Assert.Equal(ForkJoinEvaluationKind.Failed, evaluation.Kind);
        Assert.Equal(ExecutionBranchStatuses.Cancelled, evaluation.FailureStatus);
    }

    /// <summary>未終端子が残るあいだは Waiting。</summary>
    [Fact]
    public async Task EvaluateJoinAsync_WhenStillRunning_ReturnsWaiting()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var parentId = Guid.NewGuid();
        var childA = Guid.NewGuid();
        var childB = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await SeedParentAndBranchesAsync(db.Options, parentId, childA, childB, now);
        await MarkBranchAsync(db.Options, parentId, "A", ExecutionBranchStatuses.Completed, "{}", null, null, now);

        var sut = CreateSut(db.Factory, new CapturingWorkQueue());

        // Act
        var evaluation = await sut.EvaluateJoinAsync(parentId, "fork-node-1", CancellationToken.None);

        // Assert
        Assert.Equal(ForkJoinEvaluationKind.Waiting, evaluation.Kind);
    }

    private static ForkChildExecutionCoordinator CreateSut(
        IDbContextFactory<CoreDbContext> dbFactory,
        IExecutionWorkQueue workQueue)
    {
        var uowFactory = new TestCoreUnitOfWorkFactory(dbFactory);
        var executor = new TestCoreTransactionExecutor(uowFactory);
        return new ForkChildExecutionCoordinator(
            executor,
            new ExecutionRepository(),
            new ExecutionBranchRepository(),
            new ExecutionWaitRepository(dbFactory, new DefaultIdGenerator()),
            workQueue,
            new GuidIdGenerator(),
            new StubDisplayIdWrites(),
            new EventStoreRepository(new GuidIdGenerator()),
            new ExecutionTerminalWriteGuard(new ExecutionRepository(), new PostgresExecutionCheckpointStore()),
            new PostgresExecutionCheckpointStore(),
            new ExecutionCheckpointProjector(
                new PostgresExecutionCheckpointStore(),
                new ExecutionGraphProjectionRepository(new ExecutionRepository()),
                executor,
                NullLogger<ExecutionCheckpointProjector>.Instance),
            new ExecutionOwnershipTracker(),
            Options.Create(new ForkChildExpansionOptions { MaxAttempts = 1, BaseDelayMs = 0 }),
            NullLogger<ForkChildExecutionCoordinator>.Instance);
    }

    private static async Task SeedParentAndBranchesAsync(
        DbContextOptions<CoreDbContext> options,
        Guid parentId,
        Guid childA,
        Guid childB,
        DateTime now)
    {
        await using var db = new CoreDbContext(options);
        var tenantId = TestTenantIds.T1TenantId;
        var definitionId = Guid.NewGuid();
        var definitionVersionId = Guid.NewGuid();
        var project = ProjectTestData.AddDefaultProject(db, tenantId, "t1");
        DefinitionTestData.AddDefinitionWithVersion(
            db, tenantId, definitionId, "wf-join", project.ProjectId, versionId: definitionVersionId);
        db.Executions.Add(new ExecutionRow
        {
            ExecutionId = parentId,
            TenantId = tenantId,
            DefinitionId = definitionId,
            DefinitionVersionId = definitionVersionId,
            Status = ExecutionProjectionStatuses.Running,
            StartedAt = now,
            UpdatedAt = now,
            SecuritySnapshotJson = "{}"
        });
        db.Executions.Add(new ExecutionRow
        {
            ExecutionId = childA,
            TenantId = tenantId,
            DefinitionId = definitionId,
            DefinitionVersionId = definitionVersionId,
            Status = ExecutionProjectionStatuses.Running,
            StartedAt = now,
            UpdatedAt = now,
            SecuritySnapshotJson = "{}"
        });
        db.Executions.Add(new ExecutionRow
        {
            ExecutionId = childB,
            TenantId = tenantId,
            DefinitionId = definitionId,
            DefinitionVersionId = definitionVersionId,
            Status = ExecutionProjectionStatuses.Running,
            StartedAt = now,
            UpdatedAt = now,
            SecuritySnapshotJson = "{}"
        });
        db.ExecutionBranches.AddRange(
            new ExecutionBranchRow
            {
                ParentExecutionId = parentId,
                ExecutionId = childA,
                ForkNodeId = "fork-node-1",
                JoinState = "Join1",
                BranchState = "A",
                Status = ExecutionBranchStatuses.Running,
                CreatedAt = now,
                UpdatedAt = now
            },
            new ExecutionBranchRow
            {
                ParentExecutionId = parentId,
                ExecutionId = childB,
                ForkNodeId = "fork-node-1",
                JoinState = "Join1",
                BranchState = "B",
                Status = ExecutionBranchStatuses.Running,
                CreatedAt = now,
                UpdatedAt = now
            });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// 子の終端と同じ経路（Context の書き込み記録 → <see cref="WorkflowExecutionContext.ExportBranchWrites"/> → JSON）で、1 パスを書いた枝の vars_json を作る。
    /// </summary>
    private static string SerializeBranchVarWrites(string varsPath, object? value)
    {
        var context = WorkflowExecutionContext.Create(null);
        context.SetVar(varsPath, value);
        var writes = WorkflowExecutionContext.ExportBranchWrites(context.ExportCheckpoint());
        return JsonSerializer.Serialize(writes.VarWrites, JsonSerializerProfiles.CamelCase);
    }

    private static async Task MarkBranchAsync(
        DbContextOptions<CoreDbContext> options,
        Guid parentId,
        string branchState,
        string status,
        string? outputJson,
        string? statesJson,
        string? varsJson,
        DateTime now)
    {
        await using var db = new CoreDbContext(options);
        var row = await db.ExecutionBranches.SingleAsync(x =>
            x.ParentExecutionId == parentId && x.BranchState == branchState);
        row.Status = status;
        row.OutputJson = outputJson;
        row.StatesJson = statesJson;
        row.VarsJson = varsJson;
        row.UpdatedAt = now;
        await db.SaveChangesAsync();
    }

    private sealed class GuidIdGenerator : IIdGenerator
    {
        public Guid NewSequentialGuid() => Guid.NewGuid();
        public Guid NewRandomGuid() => Guid.NewGuid();
    }

    private sealed class StubDisplayIdWrites : IDisplayIdWriteService
    {
        public Task<string> AllocateAsync(ICoreUnitOfWork uow, string kind, Guid uuid, CancellationToken ct = default)
        {
            _ = uow;
            _ = kind;
            return Task.FromResult(uuid.ToString("D"));
        }
    }

    private sealed class CapturingWorkQueue : IExecutionWorkQueue
    {
        public List<ExecutionWorkItemRow> Items { get; } = [];

        public Task EnqueueAsync(ExecutionWorkItemRow item, CancellationToken ct)
        {
            Items.Add(item);
            return Task.CompletedTask;
        }

        public Task EnqueueAsync(ICoreUnitOfWork uow, ExecutionWorkItemRow item, CancellationToken ct) =>
            EnqueueAsync(item, ct);

        public Task EnqueueManyAsync(IReadOnlyList<ExecutionWorkItemRow> items, CancellationToken ct)
        {
            Items.AddRange(items);
            return Task.CompletedTask;
        }

        public Task EnqueueManyAsync(
            ICoreUnitOfWork uow,
            IReadOnlyList<ExecutionWorkItemRow> items,
            CancellationToken ct) =>
            EnqueueManyAsync(items, ct);

        public Task<IReadOnlyList<ExecutionWorkItemRow>> ClaimForExecutionsAsync(
            string leaseOwner,
            DateTime utcNow,
            TimeSpan leaseDuration,
            int limit,
            IReadOnlyList<string>? kinds,
            IReadOnlyCollection<Guid> executionIds,
            CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<ExecutionWorkItemRow>> ClaimAsync(
            string leaseOwner,
            DateTime utcNow,
            TimeSpan leaseDuration,
            int limit,
            IReadOnlyList<string>? kinds,
            CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<bool> RenewLeaseAsync(
            Guid workItemId,
            string leaseOwner,
            DateTime utcNow,
            TimeSpan leaseDuration,
            CancellationToken ct) =>
            throw new NotImplementedException();

        public Task CompleteAsync(Guid workItemId, string leaseOwner, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task CompleteIncompleteStartItemsAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct) =>
            Task.CompletedTask;

        public Task ReleaseAsync(Guid workItemId, string leaseOwner, DateTime availableAt, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<int> EnqueueExpiredOwnershipRecoveriesAsync(DateTime nowUtc, int limit, CancellationToken ct) =>
            Task.FromResult(0);

        public Task<int> EnqueueExpiredDelayWaitResumesAsync(DateTime nowUtc, int limit, CancellationToken ct) =>
            Task.FromResult(0);
    }
}
