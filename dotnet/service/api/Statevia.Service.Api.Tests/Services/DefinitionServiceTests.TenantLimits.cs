using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Services;
using Statevia.Infrastructure.Persistence;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>
/// <see cref="DefinitionService"/> の作成と復元が、テナント上限（ソフトリミット）の <c>tenant.definitions</c> で止まることを確かめる。
/// </summary>
public sealed partial class DefinitionServiceTests
{
    private const string ValidYaml = "workflow:\n  name: x\nstates: {}";

    /// <summary>論理削除していない定義の件数が上限に達していると、作成は保存されず、監査記録も残らない。</summary>
    [Fact]
    public async Task CreateAsync_WhenDefinitionCountReachesLimit_ThrowsAndDoesNotSave()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        await SeedDefinitionsAsync(inDb.Options, projectId, activeCount: 1, deletedCount: 0);
        var sut = CreateLimitedDefinitionService(inDb.Factory, new StubDisplayIdService(), limit: 1);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.CreateAsync(
                new CreateDefinitionRequest { Name = "second", Yaml = ValidYaml, ProjectId = projectId },
                CancellationToken.None));

        // Assert
        var exceeded = Assert.IsType<TenantLimitExceededException>(exception);
        Assert.Equal(("tenant.definitions", 1), (exceeded.LimitKey, exceeded.Limit));
        await using var verify = new CoreDbContext(inDb.Options);
        Assert.Equal(1, await verify.Definitions.CountAsync());
        Assert.Empty(await verify.AuditRecords.ToListAsync());
    }

    /// <summary>論理削除した定義は件数に数えないので、削除済みが多くても上限の内側なら作成できる。</summary>
    [Fact]
    public async Task CreateAsync_WhenOnlyDeletedDefinitionsFillLimit_Creates()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        await SeedDefinitionsAsync(inDb.Options, projectId, activeCount: 1, deletedCount: 3);
        var sut = CreateLimitedDefinitionService(inDb.Factory, new StubDisplayIdService(), limit: 2);

        // Act
        var created = await sut.CreateAsync(
            new CreateDefinitionRequest { Name = "second", Yaml = ValidYaml, ProjectId = projectId },
            CancellationToken.None);

        // Assert
        Assert.Equal("second", created.Name);
        await using var verify = new CoreDbContext(inDb.Options);
        Assert.Equal(2, await verify.Definitions.CountAsync(x => x.DeletedAt == null));
    }

    /// <summary>上限に達していても、1 件を削除すると枠が空いて作成できる。</summary>
    [Fact]
    public async Task CreateAsync_AfterDeletingOneDefinitionAtLimit_Creates()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var existing = await SeedDefinitionsAsync(inDb.Options, projectId, activeCount: 1, deletedCount: 0);
        var display = new StubDisplayIdService();
        display.ResolveMap["definition|DEF-1"] = existing[0];
        var sut = CreateLimitedDefinitionService(inDb.Factory, display, limit: 1);
        await sut.DeleteAsync("DEF-1", CancellationToken.None);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.CreateAsync(
                new CreateDefinitionRequest { Name = "second", Yaml = ValidYaml, ProjectId = projectId },
                CancellationToken.None));

        // Assert
        Assert.Null(exception);
    }

    /// <summary>Project の publisher 未満は、上限に達していても 403 を先に返す。</summary>
    [Fact]
    public async Task CreateAsync_WhenReaderAtLimit_ThrowsForbiddenBeforeLimit()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        await SeedDefinitionsAsync(inDb.Options, projectId, activeCount: 1, deletedCount: 0);
        var sut = CreateLimitedDefinitionService(
            inDb.Factory,
            new StubDisplayIdService(),
            limit: 1,
            projectAuth: new ProjectAuthorizationService(
                new ProjectRepository(new DefaultIdGenerator()),
                new FixedTenantContextAccessor(TestTenantIds.DefaultContext with { PrincipalId = TestPrincipalId }),
                new DenyTenantAdminAuthorization()));

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.CreateAsync(
                new CreateDefinitionRequest { Name = "second", Yaml = ValidYaml, ProjectId = projectId },
                CancellationToken.None));

        // Assert
        Assert.Equal("PROJECT_ACCESS_DENIED", Assert.IsType<ForbiddenException>(exception).Code);
    }

    /// <summary>YAML が不正なときは、上限に達していても入力の検証の 422 を先に返す。</summary>
    [Fact]
    public async Task CreateAsync_WhenYamlInvalidAtLimit_ThrowsApiValidationBeforeLimit()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        await SeedDefinitionsAsync(inDb.Options, projectId, activeCount: 1, deletedCount: 0);
        var sut = CreateLimitedDefinitionService(
            inDb.Factory,
            new StubDisplayIdService(),
            limit: 1,
            compiler: new ThrowingCompiler(new ArgumentException("invalid yaml")));

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.CreateAsync(
                new CreateDefinitionRequest { Name = "second", Yaml = "broken", ProjectId = projectId },
                CancellationToken.None));

        // Assert
        Assert.IsType<ApiValidationException>(exception);
    }

    /// <summary>上限に達していても、既にある定義の版の公開は通る。</summary>
    [Fact]
    public async Task UpdateAsync_WhenDefinitionCountReachesLimit_PublishesVersion()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var existing = await SeedDefinitionsAsync(inDb.Options, projectId, activeCount: 1, deletedCount: 0);
        var display = new StubDisplayIdService();
        display.ResolveMap["definition|DEF-1"] = existing[0];
        var sut = CreateLimitedDefinitionService(inDb.Factory, display, limit: 1);

        // Act
        var updated = await sut.UpdateAsync(
            "DEF-1",
            new UpdateDefinitionRequest { Name = "renamed", Yaml = ValidYaml },
            CancellationToken.None);

        // Assert
        Assert.Equal(2, updated.LatestVersion);
    }

    /// <summary>上限に達していると、削除済みの定義の復元は保存されず、監査記録も残らない。</summary>
    [Fact]
    public async Task RestoreAsync_WhenDefinitionCountReachesLimit_ThrowsAndDoesNotRestore()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var deleted = await SeedDefinitionsAsync(inDb.Options, projectId, activeCount: 0, deletedCount: 1);
        await SeedDefinitionsAsync(inDb.Options, projectId, activeCount: 1, deletedCount: 0);
        var display = new StubDisplayIdService();
        display.ResolveMap["definition|DEF-1"] = deleted[0];
        var sut = CreateLimitedDefinitionService(inDb.Factory, display, limit: 1);

        // Act
        var exception = await Record.ExceptionAsync(() => sut.RestoreAsync("DEF-1", CancellationToken.None));

        // Assert
        var exceeded = Assert.IsType<TenantLimitExceededException>(exception);
        Assert.Equal(("tenant.definitions", 1), (exceeded.LimitKey, exceeded.Limit));
        await using var verify = new CoreDbContext(inDb.Options);
        Assert.NotNull((await verify.Definitions.SingleAsync(x => x.DefinitionId == deleted[0])).DeletedAt);
        Assert.Empty(await verify.AuditRecords.ToListAsync());
    }

    /// <summary>件数が上限より 1 少ないときは復元でき、ちょうど上限の件数になる。</summary>
    [Fact]
    public async Task RestoreAsync_WhenDefinitionCountIsOneBelowLimit_Restores()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var deleted = await SeedDefinitionsAsync(inDb.Options, projectId, activeCount: 0, deletedCount: 1);
        await SeedDefinitionsAsync(inDb.Options, projectId, activeCount: 1, deletedCount: 0);
        var display = new StubDisplayIdService();
        display.ResolveMap["definition|DEF-1"] = deleted[0];
        var sut = CreateLimitedDefinitionService(inDb.Factory, display, limit: 2);

        // Act
        await sut.RestoreAsync("DEF-1", CancellationToken.None);

        // Assert
        await using var verify = new CoreDbContext(inDb.Options);
        Assert.Equal(2, await verify.Definitions.CountAsync(x => x.DeletedAt == null));
    }

    /// <summary>削除していない定義の復元は、上限に達していても 409（状態の競合）を先に返す。</summary>
    [Fact]
    public async Task RestoreAsync_WhenDefinitionIsActiveAtLimit_ThrowsStateConflictBeforeLimit()
    {
        // Arrange
        using var inDb = new InMemoryTestDatabase();
        var projectId = await SeedDefaultTenantAndProjectAsync(inDb.Options);
        var existing = await SeedDefinitionsAsync(inDb.Options, projectId, activeCount: 1, deletedCount: 0);
        var display = new StubDisplayIdService();
        display.ResolveMap["definition|DEF-1"] = existing[0];
        var sut = CreateLimitedDefinitionService(inDb.Factory, display, limit: 1);

        // Act
        var exception = await Record.ExceptionAsync(() => sut.RestoreAsync("DEF-1", CancellationToken.None));

        // Assert
        Assert.IsType<StateConflictException>(exception);
    }

    /// <summary>既定のテナントの <c>tenant.definitions</c> を上書きした、実リポジトリの定義サービスを作る。</summary>
    private static DefinitionService CreateLimitedDefinitionService(
        IDbContextFactory<CoreDbContext> dbFactory,
        StubDisplayIdService display,
        int limit,
        IProjectAuthorizationService? projectAuth = null,
        IDefinitionCompilerService? compiler = null)
    {
        var limits = new FixedTenantLimitResolver();
        limits.SetOverride(TestTenantIds.DefaultTenantId, TenantLimitCatalog.TenantDefinitions, limit);
        return CreateDefinitionService(
            dbFactory,
            display,
            compiler ?? new StubCompiler(compiledJson: "{}"),
            TestRepositoryFactory.CreateDefinitionRepository(),
            new DefaultIdGenerator(),
            new DefinitionServiceTestOverrides { ProjectAuth = projectAuth, Limits = limits });
    }

    /// <summary>既定のテナントに、削除していない定義と論理削除した定義を追加し、追加した定義 ID を返す。</summary>
    private static async Task<List<Guid>> SeedDefinitionsAsync(
        DbContextOptions<CoreDbContext> options,
        Guid projectId,
        int activeCount,
        int deletedCount)
    {
        await using var ctx = new CoreDbContext(options);
        var deletedAt = DateTime.UtcNow.AddHours(-1);
        var rows = Enumerable.Range(0, activeCount + deletedCount)
            .Select(index =>
            {
                var definitionId = Guid.NewGuid();
                var (definition, _) = DefinitionTestData.AddDefinitionWithVersion(
                    ctx,
                    TestTenantIds.DefaultTenantId,
                    definitionId,
                    $"seed-{definitionId:N}",
                    projectId);
                definition.DeletedAt = index < activeCount ? null : deletedAt;
                return definitionId;
            })
            .ToList();
        await ctx.SaveChangesAsync().ConfigureAwait(false);
        return rows;
    }
}
