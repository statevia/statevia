using Microsoft.EntityFrameworkCore;
using Statevia.Infrastructure.Persistence;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Persistence.Repositories;

/// <summary><see cref="ExecutionBranchRepository"/> の永続化シナリオ。</summary>
public sealed class ExecutionBranchRepositoryTests
{
    /// <summary>InsertBranchesIdempotentAsync は新規行を挿入する。</summary>
    [Fact]
    public async Task InsertBranchesIdempotentAsync_InsertsNewRows()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionBranchRepository();
        var parentId = Guid.NewGuid();
        var childA = Guid.NewGuid();
        var childB = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await SeedExecutionsAsync(db.Options, now, parentId, childA, childB);

        var branches = new[]
        {
            CreateBranch(parentId, childA, "n1", "Join1", "A", now),
            CreateBranch(parentId, childB, "n1", "Join1", "B", now)
        };

        // Act
        await using var uow = await uowFactory.CreateAsync();
        await repo.InsertBranchesIdempotentAsync(uow, branches, CancellationToken.None);
        await uow.SaveChangesAsync(CancellationToken.None);

        // Assert
        await using var verify = new CoreDbContext(db.Options);
        var rows = await verify.ExecutionBranches
            .Where(x => x.ParentExecutionId == parentId)
            .OrderBy(x => x.BranchState)
            .ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal("A", rows[0].BranchState);
        Assert.Equal(childA, rows[0].ExecutionId);
        Assert.Equal("B", rows[1].BranchState);
        Assert.Equal(childB, rows[1].ExecutionId);
    }

    /// <summary>同一キー再挿入は execution_id 一致なら冪等に何もしない。</summary>
    [Fact]
    public async Task InsertBranchesIdempotentAsync_IsIdempotentWhenExecutionIdMatches()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionBranchRepository();
        var parentId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await SeedExecutionsAsync(db.Options, now, parentId, childId);

        var branch = CreateBranch(parentId, childId, "n1", "Join1", "A", now);
        await using (var uow1 = await uowFactory.CreateAsync())
        {
            await repo.InsertBranchesIdempotentAsync(uow1, [branch], CancellationToken.None);
            await uow1.SaveChangesAsync(CancellationToken.None);
        }

        // Act
        await using var uow2 = await uowFactory.CreateAsync();
        await repo.InsertBranchesIdempotentAsync(uow2, [branch], CancellationToken.None);
        await uow2.SaveChangesAsync(CancellationToken.None);

        // Assert
        await using var verify = new CoreDbContext(db.Options);
        var count = await verify.ExecutionBranches.CountAsync(x => x.ParentExecutionId == parentId);
        Assert.Equal(1, count);
    }

    /// <summary>同一キーで異なる execution_id は衝突として失敗する。</summary>
    [Fact]
    public async Task InsertBranchesIdempotentAsync_ThrowsWhenExecutionIdConflicts()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionBranchRepository();
        var parentId = Guid.NewGuid();
        var child1 = Guid.NewGuid();
        var child2 = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await SeedExecutionsAsync(db.Options, now, parentId, child1, child2);

        await using (var uow1 = await uowFactory.CreateAsync())
        {
            await repo.InsertBranchesIdempotentAsync(
                uow1,
                [CreateBranch(parentId, child1, "n1", "Join1", "A", now)],
                CancellationToken.None);
            await uow1.SaveChangesAsync(CancellationToken.None);
        }

        // Act
        await using var uow2 = await uowFactory.CreateAsync();
        var act = () => repo.InsertBranchesIdempotentAsync(
            uow2,
            [CreateBranch(parentId, child2, "n1", "Join1", "A", now)],
            CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<InvalidOperationException>(act);
    }

    /// <summary>TryUpdateStatusAsync は status / output を更新する。</summary>
    [Fact]
    public async Task TryUpdateStatusAsync_UpdatesMatchingRow()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionBranchRepository();
        var now = DateTime.UtcNow;
        var (parentId, childId) = await SeedParentAndChildAsync(db, now);

        await using (var uow1 = await uowFactory.CreateAsync())
        {
            await repo.InsertBranchesIdempotentAsync(
                uow1,
                [CreateBranch(parentId, childId, "n1", "Join1", "A", now)],
                CancellationToken.None);
            await uow1.SaveChangesAsync(CancellationToken.None);
        }

        var updatedAt = now.AddMinutes(1);

        // Act
        await using var uow2 = await uowFactory.CreateAsync();
        var updated = await repo.TryUpdateStatusAsync(
            uow2,
            parentId,
            "n1",
            "A",
            new ExecutionBranchStatusUpdate(
                ExecutionBranchStatuses.Completed,
                updatedAt,
                """{"ok":true}"""),
            CancellationToken.None);
        await uow2.SaveChangesAsync(CancellationToken.None);

        // Assert
        Assert.True(updated);
        await using var verify = new CoreDbContext(db.Options);
        var row = await verify.ExecutionBranches.SingleAsync();
        Assert.Equal(ExecutionBranchStatuses.Completed, row.Status);
        Assert.Equal("""{"ok":true}""", row.OutputJson);
        Assert.Equal(updatedAt, row.UpdatedAt);
    }

    /// <summary>
    /// 終端の枝は、別の終端で上書きせず false を返し、output・states・vars・updated_at も変えない。
    /// </summary>
    [Theory]
    [InlineData(ExecutionBranchStatuses.Completed, ExecutionBranchStatuses.Cancelled)]
    [InlineData(ExecutionBranchStatuses.Failed, ExecutionBranchStatuses.Completed)]
    [InlineData(ExecutionBranchStatuses.Cancelled, ExecutionBranchStatuses.Failed)]
    public async Task TryUpdateStatusAsync_WhenAlreadyTerminal_ReturnsFalseWithoutOverwriting(
        string currentStatus,
        string newStatus)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionBranchRepository();
        var now = DateTime.UtcNow;
        var (parentId, childId) = await SeedParentAndChildAsync(db, now);
        await using (var setup = new CoreDbContext(db.Options))
        {
            var branch = CreateBranch(parentId, childId, "n1", "Join1", "A", now);
            branch.Status = currentStatus;
            branch.OutputJson = """{"first":true}""";
            setup.ExecutionBranches.Add(branch);
            await setup.SaveChangesAsync();
        }

        // Act
        bool updated;
        await using (var uow = await uowFactory.CreateAsync())
        {
            updated = await repo.TryUpdateStatusAsync(
                uow,
                parentId,
                "n1",
                "A",
                new ExecutionBranchStatusUpdate(newStatus, now.AddMinutes(1), """{"second":true}""", "{}", "{}"),
                CancellationToken.None);
            await uow.SaveChangesAsync(CancellationToken.None);
        }

        // Assert
        Assert.False(updated);
        await using var verify = new CoreDbContext(db.Options);
        var row = await verify.ExecutionBranches.SingleAsync();
        Assert.Equal(currentStatus, row.Status);
        Assert.Equal("""{"first":true}""", row.OutputJson);
        Assert.Null(row.StatesJson);
        Assert.Null(row.VarsJson);
        Assert.Equal(now, row.UpdatedAt);
    }

    /// <summary>output・states・vars を渡さない更新は、状態と updated_at だけを書き、それらの値を残す。</summary>
    [Fact]
    public async Task TryUpdateStatusAsync_WhenPayloadsAreNull_KeepsStoredPayloads()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionBranchRepository();
        var now = DateTime.UtcNow;
        var (parentId, childId) = await SeedParentAndChildAsync(db, now);
        await using (var setup = new CoreDbContext(db.Options))
        {
            var branch = CreateBranch(parentId, childId, "n1", "Join1", "A", now);
            branch.OutputJson = """{"o":1}""";
            branch.StatesJson = """{"s":1}""";
            branch.VarsJson = """{"v":1}""";
            setup.ExecutionBranches.Add(branch);
            await setup.SaveChangesAsync();
        }

        // Act
        bool updated;
        await using (var uow = await uowFactory.CreateAsync())
        {
            updated = await repo.TryUpdateStatusAsync(
                uow,
                parentId,
                "n1",
                "A",
                new ExecutionBranchStatusUpdate(ExecutionBranchStatuses.Cancelled, now.AddMinutes(1), OutputJson: null),
                CancellationToken.None);
            await uow.SaveChangesAsync(CancellationToken.None);
        }

        // Assert
        Assert.True(updated);
        await using var verify = new CoreDbContext(db.Options);
        var row = await verify.ExecutionBranches.SingleAsync();
        Assert.Equal(ExecutionBranchStatuses.Cancelled, row.Status);
        Assert.Equal(
            ("""{"o":1}""", """{"s":1}""", """{"v":1}"""),
            (row.OutputJson, row.StatesJson, row.VarsJson));
        Assert.Equal(now.AddMinutes(1), row.UpdatedAt);
    }

    /// <summary>GetByChildExecutionIdAsync は子 ID で取得する。</summary>
    [Fact]
    public async Task GetByChildExecutionIdAsync_ReturnsMatchingRow()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var repo = new ExecutionBranchRepository();
        var parentId = Guid.NewGuid();
        var childId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await SeedExecutionsAsync(db.Options, now, parentId, childId);

        await using (var uow = await uowFactory.CreateAsync())
        {
            await repo.InsertBranchesIdempotentAsync(
                uow,
                [CreateBranch(parentId, childId, "n1", "Join1", "A", now)],
                CancellationToken.None);
            await uow.SaveChangesAsync(CancellationToken.None);
        }

        // Act
        await using var readUow = await uowFactory.CreateAsync();
        var found = await repo.GetByChildExecutionIdAsync(readUow, childId, CancellationToken.None);

        // Assert
        Assert.NotNull(found);
        Assert.Equal(parentId, found.ParentExecutionId);
        Assert.Equal("Join1", found.JoinState);
    }

    private static ExecutionBranchRow CreateBranch(
        Guid parentId,
        Guid childId,
        string forkNodeId,
        string joinState,
        string branchState,
        DateTime now) =>
        new()
        {
            ParentExecutionId = parentId,
            ExecutionId = childId,
            ForkNodeId = forkNodeId,
            JoinState = joinState,
            BranchState = branchState,
            Status = ExecutionBranchStatuses.Running,
            CreatedAt = now,
            UpdatedAt = now
        };

    private static async Task SeedExecutionsAsync(
        DbContextOptions<CoreDbContext> options,
        DateTime now,
        params Guid[] executionIds)
    {
        await using var ctx = new CoreDbContext(options);
        foreach (var id in executionIds)
        {
            ctx.Executions.Add(new ExecutionRow
            {
                ExecutionId = id,
                TenantId = TestTenantIds.T1TenantId,
                DefinitionId = Guid.NewGuid(),
                DefinitionVersionId = Guid.NewGuid(),
                Status = "Running",
                StartedAt = now,
                UpdatedAt = now,
                CancelRequested = false,
                RestartLost = false
            });
        }

        await ctx.SaveChangesAsync();
    }

    /// <summary>外部キーを確かめる SQLite に、定義・版つきで親と子の実行を入れる。</summary>
    /// <param name="db">テスト用 DB。</param>
    /// <param name="now">開始・更新の時刻。</param>
    /// <returns>親と子の実行 ID。</returns>
    private static async Task<(Guid ParentId, Guid ChildId)> SeedParentAndChildAsync(SqliteTestDatabase db, DateTime now)
    {
        var tenantId = TestTenantIds.T1TenantId;
        var (definitionId, versionId, projectId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (parentId, childId) = (Guid.NewGuid(), Guid.NewGuid());
        await using var ctx = db.Factory.CreateDbContext();
        ProjectTestData.AddDefaultProject(ctx, tenantId, "t1", projectId);
        DefinitionTestData.AddDefinitionWithVersion(
            ctx, tenantId, definitionId, "wf-branch-repo", projectId, versionId: versionId);
        ctx.Executions.AddRange(new[] { parentId, childId }.Select(id => new ExecutionRow
        {
            ExecutionId = id,
            TenantId = tenantId,
            DefinitionId = definitionId,
            DefinitionVersionId = versionId,
            Status = "Running",
            StartedAt = now,
            UpdatedAt = now,
            CancelRequested = false,
            RestartLost = false
        }));
        await ctx.SaveChangesAsync();
        return (parentId, childId);
    }
}
