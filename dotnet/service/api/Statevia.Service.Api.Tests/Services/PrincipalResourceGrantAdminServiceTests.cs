using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Services;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Contracts.Admin;
using Statevia.Service.Api.Services;
using Statevia.Service.Api.Tests.Infrastructure;
using Statevia.Service.Api.Tests.Infrastructure.Security;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>
/// 許可の置換（<see cref="PrincipalResourceGrantAdminService.ReplaceAsync"/>）が、件数の上限に呼び出しテナントのテナント上限の実効値を使うことを確かめる（テナント上限の要件 3）。
/// </summary>
public sealed class PrincipalResourceGrantAdminServiceTests
{
    private static PrincipalResourceGrantAdminService CreateService(
        SqliteTestDatabase database,
        Guid callerPrincipalId,
        FixedTenantLimitResolver limits)
    {
        var tenantContext = new SettableTenantContextAccessor();
        tenantContext.Set(TestTenantIds.DefaultContext with { PrincipalId = callerPrincipalId });
        var auditContext = new AuditContext(
            tenantContext,
            new FixedUserPrincipalDataAccess(callerPrincipalId, TestTenantIds.DefaultTenantId),
            new FixedCorrelationIdAccessor("trace-grant-limits"));
        return new PrincipalResourceGrantAdminService(
            database.Factory,
            new PrincipalResourceGrantStore(database.Factory, tenantContext, new AuditRecordWriter(new DefaultIdGenerator())),
            new ProjectRepository(new DefaultIdGenerator()),
            new TestCoreTransactionExecutor(new TestCoreUnitOfWorkFactory(database.Factory)),
            auditContext,
            limits);
    }

    /// <summary>default テナントに、操作するテナント管理者と、許可を付ける対象のユーザーを作る。</summary>
    private static async Task<(Guid AdminId, Guid TargetId)> SeedAdminAndTargetAsync(SqliteTestDatabase database) =>
        (await SecurityTestSeed.SeedUserAsync(database, "grant-admin@example.com", "password"),
            await SecurityTestSeed.SeedUserAsync(database, "grant-target@example.com", "password", isTenantAdmin: false));

    /// <summary>default テナントに、対象 Principal が executor で所属する project を指定の数だけ作る。</summary>
    private static async Task<Guid[]> SeedExecutableProjectsAsync(SqliteTestDatabase database, Guid principalId, int count)
    {
        await using var db = database.Factory.CreateDbContext();
        var projectIds = Enumerable.Range(0, count)
            .Select(_ =>
            {
                var projectId = Guid.NewGuid();
                db.Projects.Add(new ProjectRow
                {
                    ProjectId = projectId,
                    TenantId = TestTenantIds.DefaultTenantId,
                    Slug = $"p{projectId:N}"[..16],
                    DisplayName = "grant",
                    CreatedAt = DateTime.UtcNow,
                });
                ProjectTestData.GrantAccess(db, projectId, principalId, ProjectAccessRole.Executor);
                return projectId;
            })
            .ToArray();
        await db.SaveChangesAsync();
        return projectIds;
    }

    private static Task<PrincipalResourceGrantsDto> ReplaceAsync(
        PrincipalResourceGrantAdminService service,
        Guid principalId,
        IReadOnlyList<Guid> projectIds,
        IReadOnlyList<Guid> definitionIds) =>
        service.ReplaceAsync(
            TestTenantIds.DefaultTenantId,
            principalId,
            new ReplacePrincipalResourceGrantsRequest { ProjectIds = projectIds, DefinitionIds = definitionIds },
            new ResourceGrantAuditTarget(AuditTargetKinds.User, Guid.NewGuid()),
            CancellationToken.None);

    /// <summary>テナントの実効件数ちょうどの project 許可は保存し、別のテナントのより低い上書きは使わない。</summary>
    [Fact]
    public async Task ReplaceAsync_WithinTenantLimit_SavesAndIgnoresOtherTenantLimit()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var (adminId, targetId) = await SeedAdminAndTargetAsync(database);
        var projectIds = await SeedExecutableProjectsAsync(database, targetId, 2);
        var limits = new FixedTenantLimitResolver();
        limits.SetOverride(TestTenantIds.DefaultTenantId, TenantLimitCatalog.PrincipalGrantProjects, 2m);
        limits.SetOverride(TestTenantIds.T1TenantId, TenantLimitCatalog.PrincipalGrantProjects, 1m);
        var service = CreateService(database, adminId, limits);

        // Act
        var result = await ReplaceAsync(service, targetId, projectIds, []);

        // Assert
        Assert.Equal(projectIds.Order(), result.ProjectIds.Order());
    }

    /// <summary>テナントの実効件数を超える project 許可は、件数超過の検証失敗にし、既存の許可を変えない。</summary>
    [Fact]
    public async Task ReplaceAsync_ProjectsAboveTenantLimit_ThrowsAndKeepsGrants()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var (adminId, targetId) = await SeedAdminAndTargetAsync(database);
        var projectIds = await SeedExecutableProjectsAsync(database, targetId, 2);
        var limits = new FixedTenantLimitResolver();
        var service = CreateService(database, adminId, limits);
        await ReplaceAsync(service, targetId, projectIds[..1], []);
        limits.SetOverride(TestTenantIds.DefaultTenantId, TenantLimitCatalog.PrincipalGrantProjects, 1m);

        // Act
        var exception = await Record.ExceptionAsync(() => ReplaceAsync(service, targetId, projectIds, []));

        // Assert
        Assert.Equal("projectIds exceeds the limit of 1.", Assert.IsType<ApiValidationException>(exception).Message);
        Assert.Equal(projectIds[..1], (await service.GetAsync(targetId, CancellationToken.None)).ProjectIds);
    }

    /// <summary>テナントの実効件数を超える definition 許可は、定義の存在を見る前に件数超過の検証失敗にする。</summary>
    [Fact]
    public async Task ReplaceAsync_DefinitionsAboveTenantLimit_Throws()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var (adminId, targetId) = await SeedAdminAndTargetAsync(database);
        var limits = new FixedTenantLimitResolver();
        limits.SetOverride(TestTenantIds.DefaultTenantId, TenantLimitCatalog.PrincipalGrantDefinitions, 1m);
        var service = CreateService(database, adminId, limits);

        // Act
        var exception = await Record.ExceptionAsync(() => ReplaceAsync(service, targetId, [], [Guid.NewGuid(), Guid.NewGuid()]));

        // Assert
        Assert.Equal("definitionIds exceeds the limit of 1.", Assert.IsType<ApiValidationException>(exception).Message);
    }

    /// <summary>空配列は件数上限に関わらず受け付け、その種別の許可を消す。</summary>
    [Fact]
    public async Task ReplaceAsync_EmptyArraysUnderLowLimit_ClearsGrants()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var (adminId, targetId) = await SeedAdminAndTargetAsync(database);
        var projectIds = await SeedExecutableProjectsAsync(database, targetId, 1);
        var limits = new FixedTenantLimitResolver();
        var service = CreateService(database, adminId, limits);
        await ReplaceAsync(service, targetId, projectIds, []);
        limits.SetOverride(TestTenantIds.DefaultTenantId, TenantLimitCatalog.PrincipalGrantProjects, 1m);
        limits.SetOverride(TestTenantIds.DefaultTenantId, TenantLimitCatalog.PrincipalGrantDefinitions, 1m);

        // Act
        var result = await ReplaceAsync(service, targetId, [], []);

        // Assert
        Assert.Equal((0, 0), (result.ProjectIds.Count, result.DefinitionIds.Count));
    }

    /// <summary>上限を下げても、保存済みで上限を超えている許可は消さない。</summary>
    [Fact]
    public async Task GetAsync_AfterLimitLowered_KeepsExistingGrants()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var (adminId, targetId) = await SeedAdminAndTargetAsync(database);
        var projectIds = await SeedExecutableProjectsAsync(database, targetId, 2);
        var limits = new FixedTenantLimitResolver();
        var service = CreateService(database, adminId, limits);
        await ReplaceAsync(service, targetId, projectIds, []);

        // Act
        limits.SetOverride(TestTenantIds.DefaultTenantId, TenantLimitCatalog.PrincipalGrantProjects, 1m);
        var result = await service.GetAsync(targetId, CancellationToken.None);

        // Assert
        Assert.Equal(projectIds.Order(), result.ProjectIds.Order());
    }

    /// <summary>監査記録の相関 ID を固定する。</summary>
    private sealed class FixedCorrelationIdAccessor(string correlationId) : ICorrelationIdAccessor
    {
        public string GetCorrelationId() => correlationId;
    }
}
