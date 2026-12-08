using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Services;
using Statevia.Infrastructure.Persistence;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>
/// <see cref="ProjectService"/> の作成が、テナント上限（ソフトリミット）の <c>tenant.projects</c> で止まることを確かめる。
/// </summary>
public sealed partial class ProjectServiceTests
{
    /// <summary>Project の件数が上限に達していると、作成は保存されず、監査記録も残らない。</summary>
    [Fact]
    public async Task CreateAsync_WhenProjectCountReachesLimit_ThrowsAndDoesNotSave()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        await SeedTenantWithProjectAsync(db, grantCreatorAdmin: false);
        var sut = CreateSut(db.Factory, CreatorPrincipalId, limits: LimitsWithProjects(1));

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.CreateAsync(
                new CreateProjectRequest { Slug = "second", DisplayName = "Second" },
                CancellationToken.None));

        // Assert
        var exceeded = Assert.IsType<TenantLimitExceededException>(exception);
        Assert.Equal(("tenant.projects", 1), (exceeded.LimitKey, exceeded.Limit));
        await using var verify = new CoreDbContext(db.Options);
        Assert.Equal(1, await verify.Projects.CountAsync());
        Assert.Empty(await verify.AuditRecords.ToListAsync());
    }

    /// <summary>件数が上限より 1 少ないときは作成でき、ちょうど上限の件数になる。</summary>
    [Fact]
    public async Task CreateAsync_WhenProjectCountIsOneBelowLimit_Creates()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        await SeedTenantWithProjectAsync(db, grantCreatorAdmin: false);
        var sut = CreateSut(db.Factory, CreatorPrincipalId, limits: LimitsWithProjects(2));

        // Act
        var created = await sut.CreateAsync(
            new CreateProjectRequest { Slug = "second", DisplayName = "Second" },
            CancellationToken.None);

        // Assert
        Assert.Equal("second", created.Slug);
        await using var verify = new CoreDbContext(db.Options);
        Assert.Equal(2, await verify.Projects.CountAsync(p => p.TenantId == TestTenantIds.DefaultTenantId));
    }

    /// <summary>ほかのテナントの Project は件数に数えない。</summary>
    [Fact]
    public async Task CreateAsync_WhenOtherTenantHasManyProjects_CountsOnlyOwnTenant()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        await SeedTenantWithProjectAsync(db, grantCreatorAdmin: false);
        await using (var seed = new CoreDbContext(db.Options))
        {
            seed.Projects.AddRange(Enumerable.Range(0, 3).Select(index => new ProjectRow
            {
                ProjectId = Guid.NewGuid(),
                TenantId = TestTenantIds.OtherTenantId,
                Slug = $"other-{index}",
                DisplayName = "Other",
                CreatedAt = DateTime.UtcNow
            }));
            await seed.SaveChangesAsync();
        }

        var sut = CreateSut(db.Factory, CreatorPrincipalId, limits: LimitsWithProjects(2));

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.CreateAsync(
                new CreateProjectRequest { Slug = "second", DisplayName = "Second" },
                CancellationToken.None));

        // Assert
        Assert.Null(exception);
    }

    /// <summary><c>projects.create</c> が無いときは、上限に達していても 403 を先に返す。</summary>
    [Fact]
    public async Task CreateAsync_WithoutProjectsCreateAtLimit_ThrowsForbiddenBeforeLimit()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        await SeedTenantWithProjectAsync(db, grantCreatorAdmin: false);
        var sut = CreateSut(
            db.Factory,
            CreatorPrincipalId,
            denyProjectsCreate: true,
            limits: LimitsWithProjects(1));

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.CreateAsync(
                new CreateProjectRequest { Slug = "second", DisplayName = "Second" },
                CancellationToken.None));

        // Assert
        Assert.Equal("PERMISSION_DENIED", Assert.IsType<ForbiddenException>(exception).Code);
    }

    /// <summary>上限に達しているときは、slug が重複していても上限の拒否を返す（入力を直しても通らないため）。</summary>
    [Fact]
    public async Task CreateAsync_DuplicateSlugAtLimit_ThrowsLimitExceeded()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        await SeedTenantWithProjectAsync(db, grantCreatorAdmin: false);
        var sut = CreateSut(db.Factory, CreatorPrincipalId, limits: LimitsWithProjects(1));

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.CreateAsync(
                new CreateProjectRequest { Slug = "default", DisplayName = "Dup" },
                CancellationToken.None));

        // Assert
        Assert.IsType<TenantLimitExceededException>(exception);
    }

    /// <summary>上限に達していても、既にある Project の更新は通る。</summary>
    [Fact]
    public async Task UpdateAsync_WhenProjectCountReachesLimit_Updates()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var projectId = await SeedTenantWithProjectAsync(db, grantCreatorAdmin: true);
        var sut = CreateSut(db.Factory, CreatorPrincipalId, limits: LimitsWithProjects(1));

        // Act
        var updated = await sut.UpdateAsync(
            projectId,
            new UpdateProjectRequest { DisplayName = "Renamed" },
            CancellationToken.None);

        // Assert
        Assert.Equal("Renamed", updated.DisplayName);
    }

    /// <summary>上限に達していても、メンバーの変更は通る。</summary>
    [Fact]
    public async Task UpsertMemberAsync_WhenProjectCountReachesLimit_GrantsMember()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var projectId = await SeedTenantWithProjectAsync(db, grantCreatorAdmin: true);
        await using (var seed = new CoreDbContext(db.Options))
        {
            ProjectTestData.AddPrincipal(seed, TestTenantIds.DefaultTenantId, OtherPrincipalId);
            await seed.SaveChangesAsync();
        }

        var sut = CreateSut(db.Factory, CreatorPrincipalId, limits: LimitsWithProjects(1));

        // Act
        await sut.UpsertMemberAsync(
            projectId,
            OtherPrincipalId,
            new UpsertProjectMemberRequest { Role = "reader" },
            CancellationToken.None);

        // Assert
        await using var verify = new CoreDbContext(db.Options);
        var access = await verify.ProjectAccesses.SingleAsync(
            a => a.ProjectId == projectId && a.PrincipalId == OtherPrincipalId);
        Assert.Equal(ProjectAccessRole.Reader, access.Role);
    }

    /// <summary>既定のテナントの <c>tenant.projects</c> に上書きを置いた解決を返す。</summary>
    private static FixedTenantLimitResolver LimitsWithProjects(int limit)
    {
        var limits = new FixedTenantLimitResolver();
        limits.SetOverride(TestTenantIds.DefaultTenantId, TenantLimitCatalog.TenantProjects, limit);
        return limits;
    }
}
