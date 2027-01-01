using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Statevia.Core.Application.Services;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.ExecutionGraphs;
using Statevia.Infrastructure.Persistence;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Tests.Infrastructure;
using System.Text.Json;

namespace Statevia.Service.Api.Tests.Services;

/// <summary><see cref="ForkChildExecutionCoordinator.ExpandForkAsync"/> の展開・再入・D9 失敗経路。</summary>
public sealed class ForkChildExecutionCoordinatorExpandTests
{
    /// <summary>初回展開で子 execution・branches・Start work item を同一 TX で作成する。</summary>
    [Fact]
    public async Task ExpandForkAsync_CreatesChildrenBranchesAndStartWorkItems()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var parentId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var definitionVersionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await SeedParentAsync(db.Options, parentId, definitionId, definitionVersionId, now);

        var workQueue = new CapturingWorkQueue();
        var sut = CreateSut(db.Factory, workQueue, new ForkChildExpansionOptions { MaxAttempts = 2, BaseDelayMs = 0 });
        var request = CreateRequest(parentId, definitionId, definitionVersionId);

        // Act
        var result = await sut.ExpandForkAsync(request, CancellationToken.None);

        // Assert
        Assert.True(result.Succeeded);
        Assert.Equal("Join1", result.JoinState);
        Assert.Equal(2, result.ChildExecutionIds.Count);
        Assert.Equal(2, workQueue.Items.Count);
        Assert.All(workQueue.Items, item => Assert.Equal(ExecutionWorkItemKinds.Start, item.Kind));

        await using var verify = new CoreDbContext(db.Options);
        var branches = await verify.ExecutionBranches
            .Where(x => x.ParentExecutionId == parentId)
            .OrderBy(x => x.BranchState)
            .ToListAsync();
        Assert.Equal(2, branches.Count);
        Assert.Equal("A", branches[0].BranchState);
        Assert.Equal("B", branches[1].BranchState);
        Assert.Equal(2, await verify.Executions.CountAsync(x => x.ExecutionId != parentId));
        Assert.Equal(2, await verify.EventStore.CountAsync(x => x.Type == EventStoreEventType.WorkflowStarted.ToPersistedString()));
    }

    /// <summary>分岐の子は、親が開始したときの GraphHash を引き継ぐ。</summary>
    [Fact]
    public async Task ExpandForkAsync_CopiesParentGraphHashToChildren()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var parentId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var definitionVersionId = Guid.NewGuid();
        await SeedParentAsync(db.Options, parentId, definitionId, definitionVersionId, DateTime.UtcNow);
        var sut = CreateSut(db.Factory, new CapturingWorkQueue(), new ForkChildExpansionOptions { MaxAttempts = 2, BaseDelayMs = 0 });

        // Act
        await sut.ExpandForkAsync(CreateRequest(parentId, definitionId, definitionVersionId), CancellationToken.None);

        // Assert
        await using var verify = new CoreDbContext(db.Options);
        var hashes = await verify.Executions.Where(x => x.ExecutionId != parentId).Select(x => x.GraphHash).ToListAsync();
        Assert.Equal([ParentGraphHash, ParentGraphHash], hashes);
    }

    /// <summary>
    /// 子の Start work item に、枝の写像済み input と、子の <c>$.input</c> にする親の開始 input を載せる。
    /// </summary>
    [Fact]
    public async Task ExpandForkAsync_StartPayloadCarriesMappedInputAndParentWorkflowInput()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var parentId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var definitionVersionId = Guid.NewGuid();
        await SeedParentAsync(db.Options, parentId, definitionId, definitionVersionId, DateTime.UtcNow);
        var workQueue = new CapturingWorkQueue();
        var sut = CreateSut(db.Factory, workQueue, new ForkChildExpansionOptions { MaxAttempts = 2, BaseDelayMs = 0 });
        var request = CreateRequest(parentId, definitionId, definitionVersionId);

        // Act
        await sut.ExpandForkAsync(request, CancellationToken.None);

        // Assert
        var payloads = workQueue.Items
            .Select(item => JsonSerializer.Deserialize<ExecutionStartWorkItemPayload>(item.Payload, ExecutionWorkItemPayloadJson.Options)!)
            .OrderBy(payload => payload.Request.InitialState, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(["A", "B"], payloads.Select(payload => payload.Request.InitialState));
        Assert.Equal([1, 2], payloads.Select(payload => payload.Request.Input!.Value.GetProperty("n").GetInt32()));
        Assert.All(payloads, payload =>
        {
            Assert.NotNull(payload.ForkBranch);
            Assert.Equal("o-1", payload.ForkBranch.WorkflowInput!.Value.GetProperty("orderId").GetString());
        });
    }

    /// <summary>
    /// 子の Start work item に、Fork 到達時点の親の vars / states と論理実行 ID を載せる（Worker の再起動後も同じ値で開始できる）。
    /// </summary>
    [Fact]
    public async Task ExpandForkAsync_StartPayloadCarriesParentVarsStatesAndLogicalExecutionId()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var parentId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var definitionVersionId = Guid.NewGuid();
        await SeedParentAsync(db.Options, parentId, definitionId, definitionVersionId, DateTime.UtcNow);
        var workQueue = new CapturingWorkQueue();
        var sut = CreateSut(db.Factory, workQueue, new ForkChildExpansionOptions { MaxAttempts = 2, BaseDelayMs = 0 });
        var request = CreateRequest(parentId, definitionId, definitionVersionId);

        // Act
        await sut.ExpandForkAsync(request, CancellationToken.None);

        // Assert
        var payloads = workQueue.Items
            .Select(item => JsonSerializer.Deserialize<ExecutionStartWorkItemPayload>(item.Payload, ExecutionWorkItemPayloadJson.Options)!)
            .ToList();
        Assert.Equal(2, payloads.Count);
        Assert.All(payloads, payload =>
        {
            Assert.NotNull(payload.ForkBranch);
            Assert.Equal("new", payload.ForkBranch.Vars!.Value.GetProperty("order").GetProperty("status").GetString());
            Assert.Equal("r-1", payload.ForkBranch.States!.Value.GetProperty("Receive").GetProperty("output").GetString());
            Assert.Equal("root-1", payload.ForkBranch.LogicalExecutionId);
        });
    }

    /// <summary>同数の branches が既にある再入では Start を二重 enqueue しない。</summary>
    [Fact]
    public async Task ExpandForkAsync_WhenAlreadyExpanded_DoesNotReEnqueueStarts()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var parentId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var definitionVersionId = Guid.NewGuid();
        var childA = Guid.NewGuid();
        var childB = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await SeedParentAsync(db.Options, parentId, definitionId, definitionVersionId, now);
        await SeedChildAndBranchesAsync(
            db.Options, parentId, definitionId, definitionVersionId, childA, childB, now);

        var workQueue = new CapturingWorkQueue();
        var sut = CreateSut(db.Factory, workQueue, new ForkChildExpansionOptions { MaxAttempts = 1, BaseDelayMs = 0 });
        var request = CreateRequest(parentId, definitionId, definitionVersionId);

        // Act
        var result = await sut.ExpandForkAsync(request, CancellationToken.None);

        // Assert
        Assert.True(result.Succeeded);
        Assert.Equal(new[] { childA, childB }.OrderBy(x => x).ToArray(), result.ChildExecutionIds.OrderBy(x => x).ToArray());
        Assert.Empty(workQueue.Items);
    }

    /// <summary>展開が上限まで失敗すると、親を Failed にし、残っていた Checkpoint を消し、子 Cancel を enqueue する。</summary>
    /// <remarks>
    /// <para>Checkpoint は読めない中身（<c>{}</c>）にする。消す前のグラフの反映に失敗しても、終端を止めないことも確かめる。</para>
    /// 親の Failed 更新は <c>ExecuteUpdate</c> のため InMemory では翻訳できない。SQLite で検証する。
    /// </remarks>
    [Fact]
    public async Task ExpandForkAsync_WhenAttemptsExhausted_FailsParentAndEnqueuesCancel()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var parentId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var definitionVersionId = Guid.NewGuid();
        var childA = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await SeedSqliteParentAndPartialChildAsync(db, parentId, definitionId, definitionVersionId, childA, now);
        await using (var seed = new CoreDbContext(db.Options))
        {
            seed.ExecutionCheckpoints.Add(new ExecutionCheckpointDocument
            {
                ExecutionId = parentId,
                CheckpointJson = "{}",
                SchemaVersion = 1,
                UpdatedAt = now,
                CheckpointSeq = 1
            });
            await seed.SaveChangesAsync();
        }

        var workQueue = new CapturingWorkQueue();
        var failingBranches = new ThrowingBranchRepository();
        var sut = CreateSut(
            db.Factory,
            workQueue,
            new ForkChildExpansionOptions { MaxAttempts = 1, BaseDelayMs = 0 },
            branches: failingBranches,
            ownership: await HoldOwnershipAsync(db, parentId));

        var request = CreateRequest(parentId, definitionId, definitionVersionId);

        // Act
        var result = await sut.ExpandForkAsync(request, CancellationToken.None);

        // Assert
        Assert.False(result.Succeeded);
        Assert.Empty(result.ChildExecutionIds);

        await using var verify = new CoreDbContext(db.Options);
        var parent = await verify.Executions.SingleAsync(x => x.ExecutionId == parentId);
        Assert.Equal(ExecutionProjectionStatuses.Failed, parent.Status);
        Assert.False(parent.CancelRequested);
        Assert.False(await verify.ExecutionCheckpoints.AnyAsync(x => x.ExecutionId == parentId));

        Assert.Single(workQueue.Items);
        Assert.Equal(ExecutionWorkItemKinds.Cancel, workQueue.Items[0].Kind);
        Assert.Equal(childA, workQueue.Items[0].ExecutionId);
    }

    /// <summary>展開が上限まで失敗した親に、まだグラフに反映していない Checkpoint があれば、消す前に反映する。</summary>
    [Fact]
    public async Task ExpandForkAsync_WhenAttemptsExhausted_ProjectsCheckpointBeforeDeletingIt()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var parentId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var definitionVersionId = Guid.NewGuid();
        await SeedSqliteParentAndPartialChildAsync(db, parentId, definitionId, definitionVersionId, Guid.NewGuid(), DateTime.UtcNow);
        var graph = new ExecutionGraph();
        graph.AddNode("Saved");
        await using (var seed = new CoreDbContext(db.Options))
        {
            seed.ExecutionCheckpoints.Add(new ExecutionCheckpointDocument
            {
                ExecutionId = parentId,
                CheckpointJson = ExecutionProjectionCatchUpTests.SerializeCheckpoint(graph),
                SchemaVersion = ExecutionRuntimeCheckpoint.CurrentSchemaVersion,
                UpdatedAt = DateTime.UtcNow,
                CheckpointSeq = 1
            });
            await seed.SaveChangesAsync();
        }

        var sut = CreateSut(
            db.Factory,
            new CapturingWorkQueue(),
            new ForkChildExpansionOptions { MaxAttempts = 1, BaseDelayMs = 0 },
            branches: new ThrowingBranchRepository(),
            ownership: await HoldOwnershipAsync(db, parentId));

        // Act
        await sut.ExpandForkAsync(CreateRequest(parentId, definitionId, definitionVersionId), CancellationToken.None);

        // Assert
        await using var verify = new CoreDbContext(db.Options);
        Assert.Equal(graph.ExportJson(), (await verify.ExecutionGraphSnapshots.SingleAsync(x => x.ExecutionId == parentId)).GraphJson);
        Assert.False(await verify.ExecutionCheckpoints.AnyAsync(x => x.ExecutionId == parentId));
    }

    /// <summary>
    /// 展開が上限まで失敗した親が外側の Fork の子なら（ネストした Fork）、外側の枝を Failed にし、外側の親へ child.completed の Resume を積む。
    /// </summary>
    [Fact]
    public async Task ExpandForkAsync_WhenAttemptsExhaustedInNestedFork_NotifiesOuterParent()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var parentId = Guid.NewGuid();
        var outerParentId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var definitionVersionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await SeedSqliteParentAndPartialChildAsync(db, parentId, definitionId, definitionVersionId, Guid.NewGuid(), now);
        await SeedOuterParentAsync(db, outerParentId, parentId, definitionId, definitionVersionId, now);
        var workQueue = new CapturingWorkQueue();
        var sut = CreateSut(
            db.Factory,
            workQueue,
            new ForkChildExpansionOptions { MaxAttempts = 1, BaseDelayMs = 0 },
            branches: new ThrowingBranchRepository(),
            ownership: await HoldOwnershipAsync(db, parentId));

        // Act
        await sut.ExpandForkAsync(CreateRequest(parentId, definitionId, definitionVersionId), CancellationToken.None);

        // Assert
        await using var verify = new CoreDbContext(db.Options);
        var outerBranch = await verify.ExecutionBranches.SingleAsync(x => x.ParentExecutionId == outerParentId);
        Assert.Equal(ExecutionProjectionStatuses.Failed, outerBranch.Status);
        var resume = Assert.Single(workQueue.Items, item => item.Kind == ExecutionWorkItemKinds.Resume);
        Assert.Equal(outerParentId, resume.ExecutionId);
        Assert.Contains(ExecutionWaitEventNames.ChildCompleted, resume.Payload, StringComparison.Ordinal);
    }

    /// <summary>
    /// 展開が上限まで失敗したときに親の所有を失っていたら（別の世代）、親を Failed にせず、子への Cancel も積まずに例外になる（U6）。
    /// </summary>
    [Fact]
    public async Task ExpandForkAsync_WhenAttemptsExhaustedAfterOwnershipLost_WritesNothing()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var parentId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var definitionVersionId = Guid.NewGuid();
        await SeedSqliteParentAndPartialChildAsync(db, parentId, definitionId, definitionVersionId, Guid.NewGuid(), DateTime.UtcNow);
        await using (var seed = new CoreDbContext(db.Options))
        {
            seed.ExecutionCheckpoints.Add(new ExecutionCheckpointDocument
            {
                ExecutionId = parentId,
                CheckpointJson = "{}",
                SchemaVersion = 1,
                UpdatedAt = DateTime.UtcNow,
                OwnerWorkerId = "worker-b",
                LeaseUntil = DateTime.UtcNow.AddMinutes(1),
                OwnerGeneration = 2
            });
            await seed.SaveChangesAsync();
        }

        var ownership = new ExecutionOwnershipTracker();
        ownership.Set(parentId, "worker-a", 1);
        var workQueue = new CapturingWorkQueue();
        var sut = CreateSut(
            db.Factory,
            workQueue,
            new ForkChildExpansionOptions { MaxAttempts = 1, BaseDelayMs = 0 },
            branches: new ThrowingBranchRepository(),
            ownership: ownership);

        // Act
        await Assert.ThrowsAsync<ExecutionOwnershipLostException>(
            () => sut.ExpandForkAsync(CreateRequest(parentId, definitionId, definitionVersionId), CancellationToken.None));

        // Assert
        await using var verify = new CoreDbContext(db.Options);
        var parent = await verify.Executions.SingleAsync(x => x.ExecutionId == parentId);
        Assert.Equal(ExecutionProjectionStatuses.Running, parent.Status);
        Assert.Empty(workQueue.Items);
    }

    /// <summary>
    /// 展開が上限まで失敗したとき、展開を始めた時点で所有を控えていなければ、親を Failed にせず、Checkpoint も消さずに例外になる。
    /// </summary>
    [Fact]
    public async Task ExpandForkAsync_WhenAttemptsExhaustedWithoutOwnership_WritesNothing()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var parentId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var definitionVersionId = Guid.NewGuid();
        await SeedSqliteParentAndPartialChildAsync(db, parentId, definitionId, definitionVersionId, Guid.NewGuid(), DateTime.UtcNow);
        await HoldOwnershipAsync(db, parentId);
        var workQueue = new CapturingWorkQueue();
        var sut = CreateSut(
            db.Factory,
            workQueue,
            new ForkChildExpansionOptions { MaxAttempts = 1, BaseDelayMs = 0 },
            branches: new ThrowingBranchRepository(),
            ownership: new ExecutionOwnershipTracker());

        // Act
        await Assert.ThrowsAsync<ExecutionOwnershipLostException>(
            () => sut.ExpandForkAsync(CreateRequest(parentId, definitionId, definitionVersionId), CancellationToken.None));

        // Assert
        await using var verify = new CoreDbContext(db.Options);
        Assert.Equal(ExecutionProjectionStatuses.Running, (await verify.Executions.SingleAsync(x => x.ExecutionId == parentId)).Status);
        Assert.True(await verify.ExecutionCheckpoints.AnyAsync(x => x.ExecutionId == parentId));
        Assert.Empty(workQueue.Items);
    }

    /// <summary>親が Cancel を受け付け済みか終端なら、子を作らない（受け付けの後に作った子は、Cancel の連鎖が届かず動き続けるため）。</summary>
    /// <param name="status">親の状態。</param>
    /// <param name="cancelRequested">Cancel を受け付け済みか。</param>
    [Theory]
    [InlineData(ExecutionProjectionStatuses.Running, true)]
    [InlineData(ExecutionProjectionStatuses.Cancelled, true)]
    [InlineData(ExecutionProjectionStatuses.Failed, false)]
    public async Task ExpandForkAsync_WhenParentCancelRequestedOrTerminal_CreatesNoChildren(string status, bool cancelRequested)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var parentId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var definitionVersionId = Guid.NewGuid();
        await SeedParentAsync(db.Options, parentId, definitionId, definitionVersionId, DateTime.UtcNow);
        await using (var seed = new CoreDbContext(db.Options))
        {
            var parent = await seed.Executions.SingleAsync(x => x.ExecutionId == parentId);
            parent.Status = status;
            parent.CancelRequested = cancelRequested;
            await seed.SaveChangesAsync();
        }

        var workQueue = new CapturingWorkQueue();
        var sut = CreateSut(db.Factory, workQueue, new ForkChildExpansionOptions { MaxAttempts = 1, BaseDelayMs = 0 });

        // Act
        var result = await sut.ExpandForkAsync(CreateRequest(parentId, definitionId, definitionVersionId), CancellationToken.None);

        // Assert
        await using var verify = new CoreDbContext(db.Options);
        Assert.Empty(result.ChildExecutionIds);
        Assert.Empty(workQueue.Items);
        Assert.Equal(1, await verify.Executions.CountAsync());
    }

    /// <summary>展開のリトライ中に Cancel されて終端になった親は、上限に達しても Failed で上書きせず、残りの子への Cancel だけを積む。</summary>
    [Fact]
    public async Task ExpandForkAsync_WhenAttemptsExhaustedButParentAlreadyCancelled_KeepsCancelled()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var parentId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var definitionVersionId = Guid.NewGuid();
        var childA = Guid.NewGuid();
        await SeedSqliteParentAndPartialChildAsync(db, parentId, definitionId, definitionVersionId, childA, DateTime.UtcNow);
        var branches = new ThrowingBranchRepository
        {
            OnFirstList = async () =>
            {
                await using var other = new CoreDbContext(db.Options);
                (await other.Executions.SingleAsync(x => x.ExecutionId == parentId)).Status = ExecutionProjectionStatuses.Cancelled;
                await other.SaveChangesAsync();
                throw new InvalidOperationException("simulated read failure");
            }
        };
        var workQueue = new CapturingWorkQueue();
        var sut = CreateSut(
            db.Factory,
            workQueue,
            new ForkChildExpansionOptions { MaxAttempts = 1, BaseDelayMs = 0 },
            branches: branches,
            ownership: await HoldOwnershipAsync(db, parentId));

        // Act
        await sut.ExpandForkAsync(CreateRequest(parentId, definitionId, definitionVersionId), CancellationToken.None);

        // Assert
        await using var verify = new CoreDbContext(db.Options);
        var parent = await verify.Executions.SingleAsync(x => x.ExecutionId == parentId);
        Assert.Equal(ExecutionProjectionStatuses.Cancelled, parent.Status);
        var cancel = Assert.Single(workQueue.Items);
        Assert.Equal((ExecutionWorkItemKinds.Cancel, childA), (cancel.Kind, cancel.ExecutionId));
    }

    /// <summary>分岐が空のとき ArgumentException になる。</summary>
    [Fact]
    public async Task ExpandForkAsync_EmptyBranches_Throws()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var workQueue = new CapturingWorkQueue();
        var sut = CreateSut(db.Factory, workQueue, new ForkChildExpansionOptions { MaxAttempts = 1, BaseDelayMs = 0 });
        var parentId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var request = new ForkExpansionRequest(
            ParentExecutionId: parentId,
            TenantId: TestTenantIds.T1TenantId,
            DefinitionId: definitionId,
            DefinitionVersionId: Guid.NewGuid(),
            DefinitionVersion: 1,
            DefinitionDisplayId: definitionId.ToString("D"),
            SecuritySnapshotJson: "{}",
            CompiledDefinition: CreateDefinition(),
            ForkNodeId: "fork-node-1",
            Branches: Array.Empty<ForkBranchExpansion>(),
            WorkflowInput: null,
            ParentContext: new ForkParentContext(null, null, parentId.ToString("D")));

        // Act
        var act = () => sut.ExpandForkAsync(request, CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<ArgumentException>(act);
    }

    /// <summary>MaxAttempts が不正なとき InvalidOperationException になる。</summary>
    [Fact]
    public async Task ExpandForkAsync_InvalidMaxAttempts_Throws()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var workQueue = new CapturingWorkQueue();
        var sut = CreateSut(db.Factory, workQueue, new ForkChildExpansionOptions { MaxAttempts = 0, BaseDelayMs = 0 });
        var parentId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var definitionVersionId = Guid.NewGuid();
        await SeedParentAsync(db.Options, parentId, definitionId, definitionVersionId, DateTime.UtcNow);
        var request = CreateRequest(parentId, definitionId, definitionVersionId);

        // Act
        var act = () => sut.ExpandForkAsync(request, CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<InvalidOperationException>(act);
    }

    // 親の Checkpoint を世代 1 にし（無ければ足す）、同じ世代を控えたトラッカーを返す。
    private static async Task<ExecutionOwnershipTracker> HoldOwnershipAsync(SqliteTestDatabase db, Guid parentId)
    {
        await using var seed = new CoreDbContext(db.Options);
        var checkpoint = await seed.ExecutionCheckpoints.SingleOrDefaultAsync(x => x.ExecutionId == parentId);
        if (checkpoint is null)
        {
            checkpoint = new ExecutionCheckpointDocument
            {
                ExecutionId = parentId,
                CheckpointJson = "{}",
                SchemaVersion = ExecutionRuntimeCheckpoint.CurrentSchemaVersion,
                UpdatedAt = DateTime.UtcNow
            };
            seed.ExecutionCheckpoints.Add(checkpoint);
        }

        checkpoint.OwnerGeneration = 1;
        await seed.SaveChangesAsync();
        var ownership = new ExecutionOwnershipTracker();
        ownership.Set(parentId, "worker-a", 1);
        return ownership;
    }

    private static ForkChildExecutionCoordinator CreateSut(
        IDbContextFactory<CoreDbContext> factory,
        IExecutionWorkQueue workQueue,
        ForkChildExpansionOptions options,
        IExecutionBranchRepository? branches = null,
        ExecutionOwnershipTracker? ownership = null)
    {
        var uowFactory = new TestCoreUnitOfWorkFactory(factory);
        var executor = new TestCoreTransactionExecutor(uowFactory);
        return new ForkChildExecutionCoordinator(
            executor,
            new ExecutionRepository(),
            branches ?? new ExecutionBranchRepository(),
            new ExecutionWaitRepository(factory, new DefaultIdGenerator()),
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
            ownership ?? new ExecutionOwnershipTracker(),
            Options.Create(options),
            NullLogger<ForkChildExecutionCoordinator>.Instance);
    }

    private static ForkExpansionRequest CreateRequest(
        Guid parentId,
        Guid definitionId,
        Guid definitionVersionId) =>
        new(
            ParentExecutionId: parentId,
            TenantId: TestTenantIds.T1TenantId,
            DefinitionId: definitionId,
            DefinitionVersionId: definitionVersionId,
            DefinitionVersion: 1,
            DefinitionDisplayId: definitionId.ToString("D"),
            SecuritySnapshotJson: """{"securityModelVersion":1}""",
            CompiledDefinition: CreateDefinition(),
            ForkNodeId: "fork-node-1",
            Branches:
            [
                new ForkBranchExpansion("A", new { n = 1 }),
                new ForkBranchExpansion("B", new { n = 2 })
            ],
            WorkflowInput: new { orderId = "o-1" },
            ParentContext: new ForkParentContext(
                new Dictionary<string, object?> { ["order"] = new Dictionary<string, object?> { ["status"] = "new" } },
                new Dictionary<string, object?> { ["Receive"] = new Dictionary<string, object?> { ["output"] = "r-1" } },
                "root-1"));

    private static CompiledWorkflowDefinition CreateDefinition() =>
        new()
        {
            Name = "ForkExpand",
            InitialState = "Start",
            Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>(StringComparer.OrdinalIgnoreCase),
            ForkTable = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["Start"] = ["A", "B"]
            },
            JoinTable = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["Join1"] = ["A", "B"]
            },
            WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(
                StringComparer.OrdinalIgnoreCase),
            StateExecutorFactory = new DictionaryStateExecutorFactory(
                new Dictionary<string, IStateExecutor>(StringComparer.OrdinalIgnoreCase))
        };

    private static readonly string ParentGraphHash = new('a', 64);

    private static async Task SeedParentAsync(
        DbContextOptions<CoreDbContext> options,
        Guid parentId,
        Guid definitionId,
        Guid definitionVersionId,
        DateTime now)
    {
        await using var ctx = new CoreDbContext(options);
        var projectId = Guid.NewGuid();
        ProjectTestData.AddDefaultProject(ctx, TestTenantIds.T1TenantId, "t1", projectId);
        DefinitionTestData.AddDefinitionWithVersion(
            ctx,
            TestTenantIds.T1TenantId,
            definitionId,
            "wf-fork-expand",
            projectId,
            versionId: definitionVersionId);
        ctx.Executions.Add(new ExecutionRow
        {
            ExecutionId = parentId,
            TenantId = TestTenantIds.T1TenantId,
            DefinitionId = definitionId,
            DefinitionVersionId = definitionVersionId,
            GraphHash = ParentGraphHash,
            Status = ExecutionProjectionStatuses.Running,
            StartedAt = now,
            UpdatedAt = now,
            CancelRequested = false,
            SecuritySnapshotJson = """{"securityModelVersion":1}"""
        });
        ctx.ExecutionGraphSnapshots.Add(new ExecutionGraphSnapshotRow
        {
            ExecutionId = parentId,
            GraphJson = """{"nodes":[],"edges":[]}""",
            UpdatedAt = now
        });
        await ctx.SaveChangesAsync();
    }

    private static async Task SeedChildAndBranchesAsync(
        DbContextOptions<CoreDbContext> options,
        Guid parentId,
        Guid definitionId,
        Guid definitionVersionId,
        Guid childA,
        Guid childB,
        DateTime now)
    {
        await using var ctx = new CoreDbContext(options);
        foreach (var childId in new[] { childA, childB })
        {
            ctx.Executions.Add(new ExecutionRow
            {
                ExecutionId = childId,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = definitionId,
                DefinitionVersionId = definitionVersionId,
                Status = ExecutionProjectionStatuses.Running,
                StartedAt = now,
                UpdatedAt = now,
                CancelRequested = false,
            });
        }

        ctx.ExecutionBranches.AddRange(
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
        await ctx.SaveChangesAsync();
    }

    /// <summary>
    /// SQLite 向けに定義 FK 付きで親・部分子・branch を投入する。
    /// </summary>
    private static async Task SeedSqliteParentAndPartialChildAsync(
        SqliteTestDatabase db,
        Guid parentId,
        Guid definitionId,
        Guid definitionVersionId,
        Guid childA,
        DateTime now)
    {
        await using var ctx = db.Factory.CreateDbContext();
        var projectId = Guid.NewGuid();
        ProjectTestData.AddDefaultProject(ctx, TestTenantIds.T1TenantId, "t1", projectId);
        DefinitionTestData.AddDefinitionWithVersion(
            ctx,
            TestTenantIds.T1TenantId,
            definitionId,
            "fork-expand-parent",
            projectId,
            versionId: definitionVersionId);

        var childDefinitionId = Guid.NewGuid();
        var childVersionId = Guid.NewGuid();
        DefinitionTestData.AddDefinitionWithVersion(
            ctx,
            TestTenantIds.T1TenantId,
            childDefinitionId,
            "fork-expand-child",
            projectId,
            versionId: childVersionId);

        ctx.Executions.Add(new ExecutionRow
        {
            ExecutionId = parentId,
            TenantId = TestTenantIds.T1TenantId,
            DefinitionId = definitionId,
            DefinitionVersionId = definitionVersionId,
            Status = ExecutionProjectionStatuses.Running,
            StartedAt = now,
            UpdatedAt = now,
            CancelRequested = false,
            SecuritySnapshotJson = """{"securityModelVersion":1}"""
        });
        ctx.ExecutionGraphSnapshots.Add(new ExecutionGraphSnapshotRow
        {
            ExecutionId = parentId,
            GraphJson = """{"nodes":[],"edges":[]}""",
            UpdatedAt = now
        });
        ctx.Executions.Add(new ExecutionRow
        {
            ExecutionId = childA,
            TenantId = TestTenantIds.T1TenantId,
            DefinitionId = childDefinitionId,
            DefinitionVersionId = childVersionId,
            Status = ExecutionProjectionStatuses.Running,
            StartedAt = now,
            UpdatedAt = now,
            CancelRequested = false,
        });
        ctx.ExecutionBranches.Add(new ExecutionBranchRow
        {
            ParentExecutionId = parentId,
            ExecutionId = childA,
            ForkNodeId = "fork-node-1",
            JoinState = "Join1",
            BranchState = "A",
            Status = ExecutionBranchStatuses.Running,
            CreatedAt = now,
            UpdatedAt = now
        });
        await ctx.SaveChangesAsync();
    }

    /// <summary>外側の親と、<paramref name="childId"/> を子に持つ外側の枝を作る（ネストした Fork）。</summary>
    private static async Task SeedOuterParentAsync(
        SqliteTestDatabase db,
        Guid outerParentId,
        Guid childId,
        Guid definitionId,
        Guid definitionVersionId,
        DateTime now)
    {
        await using var ctx = db.Factory.CreateDbContext();
        ctx.Executions.Add(new ExecutionRow
        {
            ExecutionId = outerParentId,
            TenantId = TestTenantIds.T1TenantId,
            DefinitionId = definitionId,
            DefinitionVersionId = definitionVersionId,
            Status = ExecutionProjectionStatuses.Running,
            StartedAt = now,
            UpdatedAt = now,
            CancelRequested = false,
        });
        ctx.ExecutionBranches.Add(new ExecutionBranchRow
        {
            ParentExecutionId = outerParentId,
            ExecutionId = childId,
            ForkNodeId = "outer-fork-node",
            JoinState = "OuterJoin",
            BranchState = "Mid",
            Status = ExecutionBranchStatuses.Running,
            CreatedAt = now,
            UpdatedAt = now
        });
        await ctx.SaveChangesAsync();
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
            throw new NotImplementedException();

        public Task<int> EnqueueExpiredDelayWaitResumesAsync(DateTime nowUtc, int limit, CancellationToken ct) =>
            throw new NotImplementedException();
    }

    /// <summary>
    /// List は実データを返し、Insert だけ失敗させて D9 上限経路を踏む。
    /// </summary>
    private sealed class ThrowingBranchRepository : IExecutionBranchRepository
    {
        private readonly ExecutionBranchRepository _inner = new();

        public Func<Task>? OnFirstList { get; set; }

        public Task InsertBranchesIdempotentAsync(
            ICoreUnitOfWork uow,
            IReadOnlyList<ExecutionBranchRow> branches,
            CancellationToken ct) =>
            throw new InvalidOperationException("simulated insert failure");

        public async Task<IReadOnlyList<ExecutionBranchRow>> ListByParentAndForkNodeAsync(
            ICoreUnitOfWork uow,
            Guid parentExecutionId,
            string forkNodeId,
            CancellationToken ct)
        {
            var onFirstList = OnFirstList;
            OnFirstList = null;
            if (onFirstList is not null)
                await onFirstList();

            return await _inner.ListByParentAndForkNodeAsync(uow, parentExecutionId, forkNodeId, ct);
        }

        public Task<IReadOnlyList<ExecutionBranchRow>> ListByParentExecutionIdAsync(
            ICoreUnitOfWork uow,
            Guid parentExecutionId,
            CancellationToken ct) =>
            _inner.ListByParentExecutionIdAsync(uow, parentExecutionId, ct);

        public Task<ExecutionBranchRow?> GetByChildExecutionIdAsync(
            ICoreUnitOfWork uow,
            Guid childExecutionId,
            CancellationToken ct) =>
            _inner.GetByChildExecutionIdAsync(uow, childExecutionId, ct);

        public Task<bool> TryUpdateStatusAsync(
            ICoreUnitOfWork uow,
            Guid parentExecutionId,
            string forkNodeId,
            string branchState,
            ExecutionBranchStatusUpdate update,
            CancellationToken ct) =>
            _inner.TryUpdateStatusAsync(uow, parentExecutionId, forkNodeId, branchState, update, ct);
    }
}
