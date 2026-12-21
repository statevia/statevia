using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Statevia.Infrastructure.Persistence;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Persistence.Repositories;

public sealed class ExecutionRepositoryTests
{
    /// <summary>
    /// 未存在の識別子では空値を返す。
    /// </summary>
    [Fact]
    public async Task GetByIdAsync_ReturnsNull_WhenNotFound()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();

        // Act
        await using var uow = await uowFactory.CreateAsync();
        var res = await repo.GetByIdAsync(uow, TestTenantIds.T1TenantId, Guid.NewGuid(), default);
        // Assert
        Assert.Null(res);
    }

    /// <summary>GetByExecutionIdAsync はテナントフィルタなしで execution 行を返す。</summary>
    [Fact]
    public async Task GetByExecutionIdAsync_ReturnsRow_WithoutTenantFilter()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();
        var executionId = Guid.NewGuid();

        await using (var ctx = new CoreDbContext(db.Options))
        {
            ctx.Executions.Add(new ExecutionRow
            {
                ExecutionId = executionId,
                TenantId = TestTenantIds.OtherTenantId,
                DefinitionId = Guid.NewGuid(),
                DefinitionVersionId = Guid.NewGuid(),
                Status = "Running",
                StartedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CancelRequested = false,
                RestartLost = false
            });
            await ctx.SaveChangesAsync();
        }

        // Act
        await using var uow = await uowFactory.CreateAsync();
        var row = await repo.GetByExecutionIdAsync(uow, executionId, CancellationToken.None);

        // Assert
        Assert.NotNull(row);
        Assert.Equal(TestTenantIds.OtherTenantId, row.TenantId);
    }

    /// <summary>
    /// 開始時刻の降順で並べて表示用識別子を結合する。
    /// </summary>
    [Fact]
    public async Task ListWithDisplayIdsPageAsync_OrdersByUpdatedAtDesc_AndUsesLeftJoin()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();

        // Act
        var tenantId = TestTenantIds.T1TenantId;
        var defId = Guid.NewGuid();
        var wfId1 = Guid.NewGuid();
        var wfId2 = Guid.NewGuid();

        var t1 = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc);

        Guid principalId;
        await using (var ctx = new CoreDbContext(db.Options))
        {
            principalId = SeedReadableDefinition(ctx, tenantId, defId);
            ctx.Executions.AddRange(
                new ExecutionRow
                {
                    ExecutionId = wfId1,
                    TenantId = tenantId,
                    DefinitionId = defId,
                    Status = "Running",
                    StartedAt = t1,
                    UpdatedAt = t1,
                    CancelRequested = false,
                    RestartLost = false
                },
                new ExecutionRow
                {
                    ExecutionId = wfId2,
                    TenantId = tenantId,
                    DefinitionId = defId,
                    Status = "Completed",
                    StartedAt = t2,
                    UpdatedAt = t2,
                    CancelRequested = false,
                    RestartLost = false
                });

            ctx.DisplayIds.Add(new DisplayIdRow
            {
                Kind = "execution",
                DisplayId = "WF-DISP-2",
                ResourceId = wfId2,
                CreatedAt = t2
            });

            await ctx.SaveChangesAsync(CancellationToken.None);
        }

        // Assert
        await using var uow = await uowFactory.CreateAsync();
        var (_, items) = await repo.ListWithDisplayIdsPageAsync(
            uow, tenantId, principalId,
            new ExecutionListPageQuery(
                Page: new PageQuery(0, 10),
                Sort: new SortQuery(null, null),
                StatusFilter: null,
                DefinitionIdFilter: null,
                NameContains: null),
            default);
        Assert.Equal(2, items.Count);
        Assert.Equal("WF-DISP-2", items[0].DisplayId);
        Assert.Null(items[1].DisplayId);
        Assert.Equal(wfId2, items[0].Execution.ExecutionId);
    }

    /// <summary>
    /// ステータス条件で絞り込む の挙動を確認する。
    /// </summary>
    [Fact]
    public async Task ListWithDisplayIdsPageAsync_FiltersByStatusFilter()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();

        // Act
        var tenantId = TestTenantIds.T1TenantId;
        var defId = Guid.NewGuid();

        Guid principalId;
        await using (var ctx = new CoreDbContext(db.Options))
        {
            principalId = SeedReadableDefinition(ctx, tenantId, defId);
            ctx.Executions.AddRange(
                new ExecutionRow
                {
                    ExecutionId = Guid.NewGuid(),
                    TenantId = tenantId,
                    DefinitionId = defId,
                    Status = "Running",
                    StartedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    UpdatedAt = DateTime.UtcNow,
                    CancelRequested = false,
                    RestartLost = false
                },
                new ExecutionRow
                {
                    ExecutionId = Guid.NewGuid(),
                    TenantId = tenantId,
                    DefinitionId = defId,
                    Status = "Completed",
                    StartedAt = new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc),
                    UpdatedAt = DateTime.UtcNow,
                    CancelRequested = false,
                    RestartLost = false
                });

            await ctx.SaveChangesAsync(CancellationToken.None);
        }

        // Assert
        await using var uow = await uowFactory.CreateAsync();
        var (total, items) = await repo.ListWithDisplayIdsPageAsync(
            uow, tenantId, principalId,
            new ExecutionListPageQuery(
                Page: new PageQuery(0, 10),
                Sort: new SortQuery(null, null),
                StatusFilter: "Completed",
                DefinitionIdFilter: null,
                NameContains: null),
            default);
        Assert.Equal(1, total);
        Assert.Single(items);
        Assert.Equal("Completed", items[0].Execution.Status);
    }

    /// <summary>projectId は所属するその Project の実行だけを返し、別 Project は 0 件。</summary>
    [Fact]
    public async Task ListWithDisplayIdsPageAsync_FiltersByProjectId()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();
        var tenantId = TestTenantIds.T1TenantId;
        var definitionId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var otherProjectId = Guid.NewGuid();

        Guid principalId;
        await using (var ctx = new CoreDbContext(db.Options))
        {
            EnsureTenant(ctx, tenantId);
            ProjectTestData.AddDefaultProject(ctx, tenantId, "t", projectId);
            principalId = ProjectTestData.AddMemberPrincipal(ctx, tenantId, projectId);
            DefinitionTestData.AddDefinitionWithVersion(ctx, tenantId, definitionId, "def", projectId);
            ctx.Executions.Add(CreateExecution(Guid.NewGuid(), tenantId, definitionId, DateTime.UtcNow));
            await ctx.SaveChangesAsync(CancellationToken.None);
        }

        // Act
        await using var uow = await uowFactory.CreateAsync();
        var matched = await repo.ListWithDisplayIdsPageAsync(
            uow, tenantId, principalId,
            new ExecutionListPageQuery(
                Page: new PageQuery(0, 10),
                Sort: new SortQuery(null, null),
                StatusFilter: null,
                DefinitionIdFilter: null,
                NameContains: null,
                ProjectId: projectId),
            default);
        var other = await repo.ListWithDisplayIdsPageAsync(
            uow, tenantId, principalId,
            new ExecutionListPageQuery(
                Page: new PageQuery(0, 10),
                Sort: new SortQuery(null, null),
                StatusFilter: null,
                DefinitionIdFilter: null,
                NameContains: null,
                ProjectId: otherProjectId),
            default);

        // Assert
        Assert.Equal(1, matched.TotalCount);
        Assert.Equal(0, other.TotalCount);
    }

    /// <summary>project 許可の外の実行は一覧件数から外す。</summary>
    [Fact]
    public async Task ListWithDisplayIdsPageAsync_ProjectGrant_OmitsOtherProject()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();
        var tenantId = TestTenantIds.T1TenantId;
        var definitionId = Guid.NewGuid();
        var projectId = Guid.NewGuid();

        Guid principalId;
        await using (var ctx = new CoreDbContext(db.Options))
        {
            EnsureTenant(ctx, tenantId);
            ProjectTestData.AddDefaultProject(ctx, tenantId, "t", projectId);
            principalId = ProjectTestData.AddMemberPrincipal(ctx, tenantId, projectId);
            DefinitionTestData.AddDefinitionWithVersion(ctx, tenantId, definitionId, "def", projectId);
            ctx.Executions.Add(CreateExecution(Guid.NewGuid(), tenantId, definitionId, DateTime.UtcNow));
            ctx.PrincipalResourceGrants.Add(new PrincipalResourceGrantRow
            {
                TenantId = tenantId,
                PrincipalId = principalId,
                ResourceKind = PrincipalResourceGrantKinds.Project,
                ResourceId = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow
            });
            await ctx.SaveChangesAsync(CancellationToken.None);
        }

        // Act
        await using var uow = await uowFactory.CreateAsync();
        var page = await repo.ListWithDisplayIdsPageAsync(
            uow, tenantId, principalId,
            new ExecutionListPageQuery(
                Page: new PageQuery(0, 10),
                Sort: new SortQuery(null, null),
                StatusFilter: null,
                DefinitionIdFilter: null,
                NameContains: null),
            default);

        // Assert
        Assert.Equal(0, page.TotalCount);
        Assert.Empty(page.Items);
    }

    /// <summary>definitionId で 1 件に絞り込む。</summary>
    [Fact]
    public async Task ListWithDisplayIdsPageAsync_FiltersByDefinitionId()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();
        var tenantId = TestTenantIds.T1TenantId;
        var def1 = Guid.NewGuid();
        var def2 = Guid.NewGuid();
        var wf1 = Guid.NewGuid();
        var wf2 = Guid.NewGuid();
        var started = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        Guid principalId;
        await using (var ctx = new CoreDbContext(db.Options))
        {
            EnsureTenant(ctx, tenantId);
            var projectId = Guid.NewGuid();
            ProjectTestData.AddDefaultProject(ctx, tenantId, "t", projectId);
            principalId = ProjectTestData.AddMemberPrincipal(ctx, tenantId, projectId);
            DefinitionTestData.AddDefinitionWithVersion(ctx, tenantId, def1, "def1", projectId);
            DefinitionTestData.AddDefinitionWithVersion(ctx, tenantId, def2, "def2", projectId);
            ctx.Executions.AddRange(
                new ExecutionRow
                {
                    ExecutionId = wf1,
                    TenantId = tenantId,
                    DefinitionId = def1,
                    Status = "Running",
                    StartedAt = started,
                    UpdatedAt = started,
                    CancelRequested = false,
                    RestartLost = false
                },
                new ExecutionRow
                {
                    ExecutionId = wf2,
                    TenantId = tenantId,
                    DefinitionId = def2,
                    Status = "Running",
                    StartedAt = started.AddDays(1),
                    UpdatedAt = started.AddDays(1),
                    CancelRequested = false,
                    RestartLost = false
                });
            await ctx.SaveChangesAsync(CancellationToken.None);
        }

        // Act
        await using var uow = await uowFactory.CreateAsync();
        var (total, items) = await repo.ListWithDisplayIdsPageAsync(
            uow, tenantId, principalId,
            new ExecutionListPageQuery(
                Page: new PageQuery(0, 10),
                Sort: new SortQuery(null, null),
                StatusFilter: null,
                DefinitionIdFilter: def1,
                NameContains: null),
            default);

        // Assert
        Assert.Equal(1, total);
        Assert.Single(items);
        Assert.Equal(wf1, items[0].Execution.ExecutionId);
    }

    /// <summary>親・子・孫のうち、枝表の子 ID に無い最上位の親だけを件数とページに含める。</summary>
    [Fact]
    public async Task ListWithDisplayIdsPageAsync_ExcludesNestedPhysicalChildren_AndCountsRootsOnly()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();
        var tenantId = TestTenantIds.T1TenantId;
        var definitionId = Guid.NewGuid();
        var rootExecutionId = Guid.NewGuid();
        var childExecutionId = Guid.NewGuid();
        var grandchildExecutionId = Guid.NewGuid();
        var rootUpdatedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var childUpdatedAt = rootUpdatedAt.AddDays(1);
        var grandchildUpdatedAt = rootUpdatedAt.AddDays(2);

        Guid principalId;
        await using (var ctx = new CoreDbContext(db.Options))
        {
            principalId = SeedReadableDefinition(ctx, tenantId, definitionId);
            ctx.Executions.AddRange(
                CreateExecution(rootExecutionId, tenantId, definitionId, rootUpdatedAt),
                CreateExecution(childExecutionId, tenantId, definitionId, childUpdatedAt),
                CreateExecution(grandchildExecutionId, tenantId, definitionId, grandchildUpdatedAt));
            ctx.ExecutionBranches.AddRange(
                CreateBranch(rootExecutionId, childExecutionId, "fork-root", rootUpdatedAt),
                CreateBranch(childExecutionId, grandchildExecutionId, "fork-child", childUpdatedAt));
            await ctx.SaveChangesAsync(CancellationToken.None);
        }

        // Act
        await using var uow = await uowFactory.CreateAsync();
        var (totalCount, items) = await repo.ListWithDisplayIdsPageAsync(
            uow,
            tenantId,
            principalId,
            new ExecutionListPageQuery(
                Page: new PageQuery(0, 1),
                Sort: new SortQuery(null, null),
                StatusFilter: null,
                DefinitionIdFilter: null,
                NameContains: null),
            CancellationToken.None);

        // Assert
        Assert.Equal(1, totalCount);
        var item = Assert.Single(items);
        Assert.Equal(rootExecutionId, item.Execution.ExecutionId);
    }

    /// <summary>テナントが無ければ追加する。</summary>
    private static void EnsureTenant(CoreDbContext ctx, Guid tenantId)
    {
        if (ctx.Tenants.Any(t => t.TenantId == tenantId))
            return;

        var now = DateTime.UtcNow;
        ctx.Tenants.Add(new TenantRow
        {
            TenantId = tenantId,
            TenantKey = tenantId.ToString("N")[..8],
            DisplayName = "Tenant",
            Lifecycle = TenantLifecycle.Active,
            CreatedAt = now,
            UpdatedAt = now
        });
    }

    /// <summary>一覧が読めるよう Project / Definition / メンバーを投入する。</summary>
    private static Guid SeedReadableDefinition(
        CoreDbContext ctx,
        Guid tenantId,
        Guid definitionId,
        string name = "def")
    {
        EnsureTenant(ctx, tenantId);
        var projectId = Guid.NewGuid();
        ProjectTestData.AddDefaultProject(ctx, tenantId, "t", projectId);
        var principalId = ProjectTestData.AddMemberPrincipal(ctx, tenantId, projectId);
        DefinitionTestData.AddDefinitionWithVersion(ctx, tenantId, definitionId, name, projectId);
        return principalId;
    }

    /// <summary>一覧テスト用の execution 行を作る。</summary>
    private static ExecutionRow CreateExecution(Guid executionId, Guid tenantId, Guid definitionId, DateTime updatedAt) =>
        new()
        {
            ExecutionId = executionId,
            TenantId = tenantId,
            DefinitionId = definitionId,
            Status = "Running",
            StartedAt = updatedAt,
            UpdatedAt = updatedAt,
            CancelRequested = false,
            RestartLost = false
        };

    /// <summary>子 execution を <c>execution_branches.execution_id</c> に載せる。</summary>
    private static ExecutionBranchRow CreateBranch(
        Guid parentExecutionId,
        Guid childExecutionId,
        string forkNodeId,
        DateTime updatedAt) =>
        new()
        {
            ParentExecutionId = parentExecutionId,
            ExecutionId = childExecutionId,
            ForkNodeId = forkNodeId,
            JoinState = "join",
            BranchState = "branch",
            Status = ExecutionBranchStatuses.Running,
            CreatedAt = updatedAt,
            UpdatedAt = updatedAt
        };

    /// <summary>name に displayId の部分一致のワークフローのみ含める。</summary>
    [Fact]
    public async Task ListWithDisplayIdsPageAsync_FiltersByNameDisplayIdContains()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();
        var tenantId = TestTenantIds.T1TenantId;
        var defId = Guid.NewGuid();
        var wfId = Guid.NewGuid();
        var started = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        Guid principalId;
        await using (var ctx = new CoreDbContext(db.Options))
        {
            principalId = SeedReadableDefinition(ctx, tenantId, defId);
            ctx.Executions.Add(
                new ExecutionRow
                {
                    ExecutionId = wfId,
                    TenantId = tenantId,
                    DefinitionId = defId,
                    Status = "Running",
                    StartedAt = started,
                    UpdatedAt = started,
                    CancelRequested = false,
                    RestartLost = false
                });
            ctx.DisplayIds.Add(new DisplayIdRow
            {
                Kind = "execution",
                DisplayId = "acme-orders-99",
                ResourceId = wfId,
                CreatedAt = started
            });
            var otherWf = Guid.NewGuid();
            ctx.Executions.Add(
                new ExecutionRow
                {
                    ExecutionId = otherWf,
                    TenantId = tenantId,
                    DefinitionId = defId,
                    Status = "Running",
                    StartedAt = started.AddDays(1),
                    UpdatedAt = started.AddDays(1),
                    CancelRequested = false,
                    RestartLost = false
                });
            await ctx.SaveChangesAsync(CancellationToken.None);
        }

        // Act
        await using var uow = await uowFactory.CreateAsync();
        var (total, items) = await repo.ListWithDisplayIdsPageAsync(
            uow, tenantId, principalId,
            new ExecutionListPageQuery(
                Page: new PageQuery(0, 10),
                Sort: new SortQuery(null, null),
                StatusFilter: null,
                DefinitionIdFilter: null,
                NameContains: "orders"),
            default);

        // Assert
        Assert.Equal(1, total);
        Assert.Single(items);
        Assert.Equal(wfId, items[0].Execution.ExecutionId);
    }

    /// <summary>
    /// 両方の行を永続化する の挙動を確認する。
    /// </summary>
    [Fact]
    public async Task AddExecutionAndSnapshotAsync_PersistsBoth()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();

        // Act
        var tenantId = TestTenantIds.T1TenantId;
        var defId = Guid.NewGuid();
        var wfId = Guid.NewGuid();

        var execution = new ExecutionRow
        {
            ExecutionId = wfId,
            TenantId = tenantId,
            DefinitionId = defId,
            Status = "Running",
            StartedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            CancelRequested = false,
            RestartLost = false
        };
        var snapshot = new ExecutionGraphSnapshotRow
        {
            ExecutionId = wfId,
            GraphJson = "{\"nodes\":[]}",
            UpdatedAt = DateTime.UtcNow
        };

        await using var uow = await uowFactory.CreateAsync();
        await repo.AddExecutionAndSnapshotAsync(uow, execution, snapshot, default);
        await uow.SaveChangesAsync(CancellationToken.None);

        await using var ctx = await db.Factory.CreateDbContextAsync();
        // Assert
        Assert.Equal(1, await ctx.Executions.CountAsync(x => x.ExecutionId == wfId));
        Assert.Equal(1, await ctx.ExecutionGraphSnapshots.CountAsync(x => x.ExecutionId == wfId));
    }

    /// <summary>
    /// スナップショットがないとき空値を返す。
    /// </summary>
    [Fact]
    public async Task GetSnapshotByExecutionIdAsync_ReturnsNull_WhenMissing()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();

        // Act
        var wfId = Guid.NewGuid();
        // Assert
        await using var uow = await uowFactory.CreateAsync();
        var snapshot = await repo.GetSnapshotByExecutionIdAsync(uow, wfId, default);
        Assert.Null(snapshot);
    }

    /// <summary>
    /// status とグラフを更新し、Cancelled 以外では cancel_requested を立てない。
    /// </summary>
    [Fact]
    public async Task WriteTerminalStatusAndGraphAsync_WhenCompleted_UpdatesStatusAndGraphWithoutCancelRequested()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();
        var wfId = Guid.NewGuid();
        await SeedExecutionForSnapshotUpdateAsync(
            db,
            wfId,
            graphJson: "{\"nodes\":[1]}");

        // Act
        await using var uow = await uowFactory.CreateAsync();
        await repo.WriteTerminalStatusAndGraphAsync(uow, wfId, "Completed", "{\"nodes\":[2]}", default);
        await uow.SaveChangesAsync(CancellationToken.None);

        await using var verify = new CoreDbContext(db.Options);
        var w = await verify.Executions.FirstAsync(x => x.ExecutionId == wfId);
        var g = await verify.ExecutionGraphSnapshots.FirstAsync(x => x.ExecutionId == wfId);

        // Assert
        Assert.Equal("Completed", w.Status);
        Assert.False(w.CancelRequested);
        Assert.Equal("{\"nodes\":[2]}", g.GraphJson);
    }

    /// <summary>
    /// 世代 3・反映済みの連番 5 のグラフに対して、Engine から作ったグラフは、古い世代か、より前の保存の後に作ったものなら書かない。終端の実行にも書かない。
    /// </summary>
    [Theory]
    [InlineData("Running", 3, 5, ExecutionGraphWriteResult.Written)]
    [InlineData("Running", 4, 5, ExecutionGraphWriteResult.Written)]
    [InlineData("Running", 2, 5, ExecutionGraphWriteResult.Superseded)]
    [InlineData("Running", 3, 4, ExecutionGraphWriteResult.Superseded)]
    [InlineData("Completed", 3, 5, ExecutionGraphWriteResult.NotActive)]
    public async Task TryWriteGraphFromEngineAsync_WritesOnlyWhenActiveAndNotSuperseded(
        string status,
        long ownerGeneration,
        long checkpointSeq,
        ExecutionGraphWriteResult expected)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var executionId = Guid.NewGuid();
        await SeedExecutionForSnapshotUpdateAsync(db, executionId, graphJson: "{\"nodes\":[1]}", snapshotUpdatedAt: DateTime.UtcNow);
        await using (var setup = new CoreDbContext(db.Options))
        {
            await setup.Executions.ExecuteUpdateAsync(x => x.SetProperty(e => e.Status, status));
            await setup.ExecutionGraphSnapshots.ExecuteUpdateAsync(
                x => x.SetProperty(s => s.OwnerGeneration, 3).SetProperty(s => s.ProjectedSeq, 5));
        }

        // Act
        await using var uow = await uowFactory.CreateAsync();
        var result = await new ExecutionGraphProjectionRepository(new ExecutionRepository()).TryWriteGraphFromEngineAsync(
            uow, executionId, "{\"nodes\":[2]}", new ExecutionGraphSource(ownerGeneration, checkpointSeq), CancellationToken.None);
        await uow.SaveChangesAsync(CancellationToken.None);

        // Assert
        await using var verify = new CoreDbContext(db.Options);
        var snapshot = await verify.ExecutionGraphSnapshots.SingleAsync(x => x.ExecutionId == executionId);
        Assert.Equal(expected, result);
        Assert.Equal(expected == ExecutionGraphWriteResult.Written ? "{\"nodes\":[2]}" : "{\"nodes\":[1]}", snapshot.GraphJson);
        Assert.Equal(Math.Max(3, ownerGeneration), snapshot.OwnerGeneration);
        Assert.Equal(5, snapshot.ProjectedSeq);
    }

    /// <summary>どの所有で作ったか分からないグラフは、所有を持つ Worker がまだ書いていない実行にだけ書く。</summary>
    [Theory]
    [InlineData(0, ExecutionGraphWriteResult.Written)]
    [InlineData(1, ExecutionGraphWriteResult.Superseded)]
    public async Task TryWriteGraphFromEngineAsync_WithoutSource_WritesOnlyUnownedGraph(
        long storedGeneration,
        ExecutionGraphWriteResult expected)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedExecutionForSnapshotUpdateAsync(db, executionId, graphJson: "{\"nodes\":[1]}", snapshotUpdatedAt: DateTime.UtcNow);
        await using (var setup = new CoreDbContext(db.Options))
            await setup.ExecutionGraphSnapshots.ExecuteUpdateAsync(x => x.SetProperty(s => s.OwnerGeneration, storedGeneration));

        // Act
        await using var uow = await new TestCoreUnitOfWorkFactory(db.Factory).CreateAsync();
        var result = await new ExecutionGraphProjectionRepository(new ExecutionRepository()).TryWriteGraphFromEngineAsync(
            uow, executionId, "{\"nodes\":[2]}", source: null, CancellationToken.None);

        // Assert
        Assert.Equal(expected, result);
    }

    /// <summary>graph JSON が未変化なら snapshot 行を UPDATE しない。</summary>
    [Fact]
    public async Task WriteTerminalStatusAndGraphAsync_WhenGraphUnchanged_DoesNotTouchSnapshotUpdatedAt()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();
        var wfId = Guid.NewGuid();
        var originalGraph = "{\"nodes\":[1]}";
        var originalSnapshotAt = new DateTime(2026, 5, 16, 11, 0, 0, DateTimeKind.Utc);
        await SeedExecutionForSnapshotUpdateAsync(
            db,
            wfId,
            graphJson: originalGraph,
            snapshotUpdatedAt: originalSnapshotAt);

        // Act
        await using var uow = await uowFactory.CreateAsync();
        await repo.WriteTerminalStatusAndGraphAsync(uow, wfId, "Completed", originalGraph, default);
        await uow.SaveChangesAsync(CancellationToken.None);

        await using var verify = new CoreDbContext(db.Options);
        var w = await verify.Executions.FirstAsync(x => x.ExecutionId == wfId);
        var g = await verify.ExecutionGraphSnapshots.FirstAsync(x => x.ExecutionId == wfId);

        // Assert
        Assert.Equal("Completed", w.Status);
        Assert.Equal(originalGraph, g.GraphJson);
        Assert.Equal(originalSnapshotAt, g.UpdatedAt);
    }

    /// <summary>
    /// ワークフローが存在しない の場合は スナップショット更新は継続する。
    /// </summary>
    [Fact]
    public async Task WriteTerminalStatusAndGraphAsync_WhenExecutionMissing_StillUpdatesSnapshot()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();
        var wfId = Guid.NewGuid();
        await using (var ctx = db.Factory.CreateDbContext())
        {
            ctx.ExecutionGraphSnapshots.Add(new ExecutionGraphSnapshotRow
            {
                ExecutionId = wfId,
                GraphJson = "{\"nodes\":[1]}",
                UpdatedAt = new DateTime(2026, 5, 16, 11, 0, 0, DateTimeKind.Utc)
            });
            await ctx.SaveChangesAsync(CancellationToken.None);
        }

        // Act
        await using var uow = await uowFactory.CreateAsync();
        await repo.WriteTerminalStatusAndGraphAsync(uow, wfId, "Completed", "{\"nodes\":[2]}", default);
        await uow.SaveChangesAsync(CancellationToken.None);

        await using var verify = new CoreDbContext(db.Options);
        var g = await verify.ExecutionGraphSnapshots.FirstAsync(x => x.ExecutionId == wfId);

        // Assert
        Assert.Equal("{\"nodes\":[2]}", g.GraphJson);
    }

    /// <summary>
    /// スナップショットが存在しない の場合は 実行行のみ更新する。
    /// </summary>
    [Fact]
    public async Task WriteTerminalStatusAndGraphAsync_WhenSnapshotMissing_StillUpdatesExecutionOnly()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();
        var wfId = Guid.NewGuid();
        await SeedExecutionForSnapshotUpdateAsync(db, wfId, graphJson: null);

        // Act
        await using var uow = await uowFactory.CreateAsync();
        await repo.WriteTerminalStatusAndGraphAsync(uow, wfId, "Completed", "{\"nodes\":[2]}", default);
        await uow.SaveChangesAsync(CancellationToken.None);

        await using var verify = new CoreDbContext(db.Options);
        var w = await verify.Executions.FirstAsync(x => x.ExecutionId == wfId);
        var snapshotCount = await verify.ExecutionGraphSnapshots.CountAsync(x => x.ExecutionId == wfId);

        // Assert
        Assert.Equal("Completed", w.Status);
        Assert.Equal(0, snapshotCount);
    }

    /// <summary>受け付けた Cancel のフラグは、どの status を書いても消えない。</summary>
    /// <param name="status">書き込む status。</param>
    [Theory]
    [InlineData("Running")]
    [InlineData("Completed")]
    [InlineData("Failed")]
    [InlineData("Cancelled")]
    public async Task WriteStatus_AfterCancelAccepted_KeepsCancelRequested(string status)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();
        var executionId = Guid.NewGuid();
        await SeedExecutionForSnapshotUpdateAsync(db, executionId, graphJson: "{}");
        await using var uow = await uowFactory.CreateAsync();
        await repo.MarkCancelRequestedAsync(uow, executionId, CancellationToken.None);

        // Act
        if (status == "Running")
            Assert.True(await repo.TryMarkRunningAsync(uow, executionId, CancellationToken.None));
        else
            await repo.WriteTerminalStatusAsync(uow, executionId, status, CancellationToken.None);

        // Assert
        await using var verify = new CoreDbContext(db.Options);
        var execution = await verify.Executions.FirstAsync(x => x.ExecutionId == executionId);
        Assert.Equal(status, execution.Status);
        Assert.True(execution.CancelRequested);
    }

    /// <summary>Cancel を受け付けていなくても、Cancelled を書くと cancel_requested が立つ。</summary>
    [Fact]
    public async Task WriteTerminalStatusAndGraphAsync_WhenCancelled_SetsCancelRequested()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();
        var executionId = Guid.NewGuid();
        await SeedExecutionForSnapshotUpdateAsync(db, executionId, graphJson: "{}");
        await using var uow = await uowFactory.CreateAsync();

        // Act
        await repo.WriteTerminalStatusAndGraphAsync(uow, executionId, "Cancelled", "{}", CancellationToken.None);

        // Assert
        await using var verify = new CoreDbContext(db.Options);
        Assert.True((await verify.Executions.FirstAsync(x => x.ExecutionId == executionId)).CancelRequested);
    }

    /// <summary>終端 status を Running で上書きせず、graph も戻さず、書かなかったことを返す。</summary>
    [Fact]
    public async Task TryMarkRunningAsync_WhenTerminal_DoesNotRegressToRunning()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();
        var wfId = Guid.NewGuid();
        var completedGraph = "{\"nodes\":[\"end\"]}";
        await SeedExecutionForSnapshotUpdateAsync(db, wfId, graphJson: "{\"nodes\":[1]}");
        await using (var setup = await uowFactory.CreateAsync())
        {
            await repo.WriteTerminalStatusAndGraphAsync(setup, wfId, "Completed", completedGraph, default);
            await setup.SaveChangesAsync(CancellationToken.None);
        }

        DateTime snapshotAt;
        await using (var peek = new CoreDbContext(db.Options))
        {
            snapshotAt = (await peek.ExecutionGraphSnapshots.FirstAsync(x => x.ExecutionId == wfId)).UpdatedAt;
        }

        // Act
        await using var uow = await uowFactory.CreateAsync();
        var written = await repo.TryMarkRunningAsync(uow, wfId, default);
        await uow.SaveChangesAsync(CancellationToken.None);

        await using var verify = new CoreDbContext(db.Options);
        var execution = await verify.Executions.FirstAsync(x => x.ExecutionId == wfId);
        var snapshot = await verify.ExecutionGraphSnapshots.FirstAsync(x => x.ExecutionId == wfId);

        // Assert
        Assert.False(written);
        Assert.Equal("Completed", execution.Status);
        Assert.Equal(completedGraph, snapshot.GraphJson);
        Assert.Equal(snapshotAt, snapshot.UpdatedAt);
    }

    /// <summary>実行もグラフも無いとき、投影の進みは null。</summary>
    [Fact]
    public async Task TryGetProgressAsync_ReturnsNull_WhenMissing()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionGraphProjectionRepository(new ExecutionRepository());

        // Act
        await using var uow = await uowFactory.CreateAsync();
        var progress = await repo.TryGetProgressAsync(uow, Guid.NewGuid(), default);

        // Assert
        Assert.Null(progress);
    }

    /// <summary>投影の進みは、Checkpoint が無ければ追いついたとみなし、graph_json 列は読まない。</summary>
    [Fact]
    public async Task TryGetProgressAsync_WithoutCheckpoint_IsUpToDateWithoutReadingGraphJson()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        var expected = new DateTime(2026, 5, 16, 11, 0, 0, DateTimeKind.Utc);
        await SeedExecutionForSnapshotUpdateAsync(db, executionId, "{\"nodes\":[1]}", expected);
        var commands = new List<string>();
        var options = new DbContextOptionsBuilder<CoreDbContext>()
            .UseSqlite(db.Connection)
            .LogTo(commands.Add, [RelationalEventId.CommandExecuted])
            .Options;
        var factory = new SqliteTestDbContextFactory(options, db.TenantAccessor);
        var repo = new ExecutionGraphProjectionRepository(new ExecutionRepository());

        // Act
        await using var uow = await new TestCoreUnitOfWorkFactory(factory).CreateAsync();
        var progress = await repo.TryGetProgressAsync(uow, executionId, CancellationToken.None);

        // Assert
        Assert.Equal(new ExecutionGraphProgress("Running", expected, IsUpToDate: true), progress);
        var snapshotSql = Assert.Single(commands, sql => sql.Contains("execution_graph_snapshots", StringComparison.Ordinal));
        Assert.DoesNotContain("graph_json", snapshotSql, StringComparison.Ordinal);
    }

    /// <summary>
    /// 保存の連番が反映済みの連番より進んでいれば追いついていない。同じでも、持ち主がいれば追いついていない
    /// （動いている Action の取り消しの直後など、終端の後に最後のグラフを書くため）。
    /// </summary>
    [Theory]
    [InlineData(2, 1, null, false)]
    [InlineData(2, 2, null, true)]
    [InlineData(0, 0, "worker-a", false)]
    public async Task TryGetProgressAsync_IsUpToDateOnlyWhenUnownedAndProjected(
        long checkpointSeq,
        long projectedSeq,
        string? ownerWorkerId,
        bool expected)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedExecutionForSnapshotUpdateAsync(db, executionId, "{}");
        await using (var seed = await db.Factory.CreateDbContextAsync())
        {
            (await seed.ExecutionGraphSnapshots.SingleAsync(x => x.ExecutionId == executionId)).ProjectedSeq = projectedSeq;
            seed.ExecutionCheckpoints.Add(new ExecutionCheckpointDocument
            {
                ExecutionId = executionId,
                CheckpointJson = "{}",
                CheckpointSeq = checkpointSeq,
                OwnerWorkerId = ownerWorkerId,
                UpdatedAt = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        var repo = new ExecutionGraphProjectionRepository(new ExecutionRepository());

        // Act
        await using var uow = await new TestCoreUnitOfWorkFactory(db.Factory).CreateAsync();
        var progress = await repo.TryGetProgressAsync(uow, executionId, CancellationToken.None);

        // Assert
        Assert.Equal(expected, progress!.IsUpToDate);
    }

    /// <summary>実行行があるとき status だけを返す。</summary>
    [Fact]
    public async Task TryGetExecutionStatusByExecutionIdAsync_ReturnsStatus_WhenRowExists()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedExecutionForSnapshotUpdateAsync(db, executionId, "{\"nodes\":[1]}");
        var repo = new ExecutionRepository();

        // Act
        await using var uow = await new TestCoreUnitOfWorkFactory(db.Factory).CreateAsync();
        var status = await repo.TryGetExecutionStatusByExecutionIdAsync(uow, executionId, CancellationToken.None);

        // Assert
        Assert.Equal("Running", status);
    }

    /// <summary>実行行が無いとき status は null。</summary>
    [Fact]
    public async Task TryGetExecutionStatusByExecutionIdAsync_ReturnsNull_WhenMissing()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var repo = new ExecutionRepository();

        // Act
        await using var uow = await new TestCoreUnitOfWorkFactory(db.Factory).CreateAsync();
        var status = await repo.TryGetExecutionStatusByExecutionIdAsync(uow, Guid.NewGuid(), CancellationToken.None);

        // Assert
        Assert.Null(status);
    }

    /// <summary>
    /// 終端でない実行行だけをロックする。Cancel を受け付け済みでもロックし、status・cancel_requested・updated_at を変えない。
    /// </summary>
    [Theory]
    [InlineData("Running", false, true)]
    [InlineData("Running", true, true)]
    [InlineData("Completed", false, false)]
    [InlineData("Failed", false, false)]
    [InlineData("Cancelled", true, false)]
    public async Task TryLockActiveAsync_LocksOnlyNonTerminal_WithoutChangingRow(
        string status,
        bool cancelRequested,
        bool expected)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();
        var executionId = Guid.NewGuid();
        await SeedExecutionForSnapshotUpdateAsync(db, executionId, graphJson: null);
        DateTime updatedAt;
        await using (var setup = new CoreDbContext(db.Options))
        {
            var row = await setup.Executions.SingleAsync(x => x.ExecutionId == executionId);
            row.Status = status;
            row.CancelRequested = cancelRequested;
            updatedAt = row.UpdatedAt;
            await setup.SaveChangesAsync();
        }

        // Act
        bool locked;
        await using (var uow = await uowFactory.CreateAsync())
        {
            locked = await repo.TryLockActiveAsync(uow, executionId, CancellationToken.None);
            await uow.SaveChangesAsync(CancellationToken.None);
        }

        // Assert
        await using var verify = new CoreDbContext(db.Options);
        var after = await verify.Executions.SingleAsync(x => x.ExecutionId == executionId);
        Assert.Equal(expected, locked);
        Assert.Equal((status, cancelRequested, updatedAt), (after.Status, after.CancelRequested, after.UpdatedAt));
    }

    /// <summary>Cancel の受け付けのフラグだけを立て、status と実行グラフは、終端でも実行中でも変えない。</summary>
    [Theory]
    [InlineData("Running")]
    [InlineData("Completed")]
    public async Task MarkCancelRequestedAsync_KeepsStatusAndGraph(string status)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();
        var executionId = Guid.NewGuid();
        var graphJson = "{\"nodes\":[\"end\"]}";
        await SeedExecutionForSnapshotUpdateAsync(db, executionId, graphJson);
        DateTime updatedAtBefore;
        await using (var setup = new CoreDbContext(db.Options))
        {
            var row = await setup.Executions.SingleAsync(x => x.ExecutionId == executionId);
            row.Status = status;
            updatedAtBefore = row.UpdatedAt;
            await setup.SaveChangesAsync();
        }

        // Act
        await using (var uow = await uowFactory.CreateAsync())
        {
            await repo.MarkCancelRequestedAsync(uow, executionId, CancellationToken.None);
            await uow.SaveChangesAsync(CancellationToken.None);
        }

        // Assert
        await using var verify = new CoreDbContext(db.Options);
        var after = await verify.Executions.SingleAsync(x => x.ExecutionId == executionId);
        var snapshot = await verify.ExecutionGraphSnapshots.SingleAsync(x => x.ExecutionId == executionId);
        Assert.True(after.CancelRequested);
        Assert.Equal(status, after.Status);
        Assert.True(after.UpdatedAt > updatedAtBefore);
        Assert.Equal(graphJson, snapshot.GraphJson);
        Assert.Equal(updatedAtBefore, snapshot.UpdatedAt);
    }

    /// <summary>実行行が無ければロックできない。</summary>
    [Fact]
    public async Task TryLockActiveAsync_WhenExecutionMissing_ReturnsFalse()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionRepository();

        // Act
        await using var uow = await uowFactory.CreateAsync();
        var locked = await repo.TryLockActiveAsync(uow, Guid.NewGuid(), CancellationToken.None);

        // Assert
        Assert.False(locked);
    }

    /// <summary>
    /// ExecuteUpdate 検証用に、定義 FK 付きの実行行と任意の snapshot を投入する。
    /// </summary>
    private static async Task SeedExecutionForSnapshotUpdateAsync(
        SqliteTestDatabase db,
        Guid executionId,
        string? graphJson,
        DateTime? snapshotUpdatedAt = null)
    {
        var tenantId = TestTenantIds.T1TenantId;
        var definitionId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var now = new DateTime(2026, 5, 16, 12, 0, 0, DateTimeKind.Utc);

        await using var ctx = db.Factory.CreateDbContext();
        ProjectTestData.AddDefaultProject(ctx, tenantId, "t1", projectId);
        DefinitionTestData.AddDefinitionWithVersion(
            ctx,
            tenantId,
            definitionId,
            "wf-exec-repo",
            projectId,
            versionId: versionId);
        ctx.Executions.Add(new ExecutionRow
        {
            ExecutionId = executionId,
            TenantId = tenantId,
            DefinitionId = definitionId,
            DefinitionVersionId = versionId,
            Status = "Running",
            StartedAt = now,
            UpdatedAt = now,
            CancelRequested = false,
            RestartLost = false
        });
        if (graphJson is not null)
        {
            ctx.ExecutionGraphSnapshots.Add(new ExecutionGraphSnapshotRow
            {
                ExecutionId = executionId,
                GraphJson = graphJson,
                UpdatedAt = snapshotUpdatedAt ?? now
            });
        }

        await ctx.SaveChangesAsync(CancellationToken.None);
    }
}

