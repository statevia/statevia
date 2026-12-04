using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Infrastructure.Persistence;
using Statevia.Service.Api.Tests.Infrastructure;
using System.Text.Json;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>Project の作成・更新・所属の変更が、監査記録（<c>audit_records</c>）を同じトランザクションで残すこと。</summary>
/// <remarks>成功時は EF InMemory で、ロールバックはトランザクションを持つ SQLite で確かめる。</remarks>
public sealed partial class ProjectServiceTests
{
    /// <summary>作成は project.created を残し、対象と Project ID はどちらも作った Project。</summary>
    [Fact]
    public async Task CreateAsync_WritesAuditRecord()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        await SeedTenantWithProjectAsync(db, grantCreatorAdmin: false);
        var sut = CreateSut(db.Factory, CreatorPrincipalId);

        // Act
        var created = await sut.CreateAsync(
            new CreateProjectRequest { Slug = "alpha", DisplayName = "Alpha" },
            CancellationToken.None);

        // Assert
        var record = Assert.Single(await AuditRecordTestDatabase.ReadAllAsync(db.Factory));
        Assert.Equal(AuditOperations.ProjectCreated, record.Operation);
        Assert.Equal(AuditTargetKinds.Project, record.TargetKind);
        Assert.Equal(created.ProjectId.ToString("D"), record.TargetId);
        Assert.Equal(created.ProjectId, record.ProjectId);
        AuditRecordTestDatabase.AssertDefaultOrigin(record);
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        Assert.Equal("alpha", payload.RootElement.GetProperty("slug").GetString());
    }

    /// <summary>PATCH は project.updated に、変わった項目だけ前後を残す。</summary>
    [Fact]
    public async Task UpdateAsync_WritesChangedFieldsOnly()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var projectId = await SeedTenantWithProjectAsync(db, grantCreatorAdmin: true);
        var sut = CreateSut(db.Factory, CreatorPrincipalId);

        // Act
        await sut.UpdateAsync(projectId, new UpdateProjectRequest { Slug = "renamed" }, CancellationToken.None);

        // Assert
        var record = await AuditRecordTestDatabase.ReadLatestAsync(db.Factory, AuditOperations.ProjectUpdated);
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        var changes = payload.RootElement.GetProperty("changes");
        Assert.Equal("default", changes.GetProperty("slug").GetProperty("before").GetString());
        Assert.Equal("renamed", changes.GetProperty("slug").GetProperty("after").GetString());
        Assert.False(changes.TryGetProperty("displayName", out _));
    }

    /// <summary>所属のロール変更は project.member_set に、Upsert 前のロールと後のロールを残す。</summary>
    [Fact]
    public async Task UpsertMemberAsync_WritesRoleBeforeAndAfter()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var projectId = await SeedTenantWithProjectAsync(db, grantCreatorAdmin: true);
        await using (var seed = new CoreDbContext(db.Options))
        {
            ProjectTestData.AddPrincipal(seed, TestTenantIds.DefaultTenantId, OtherPrincipalId);
            ProjectTestData.GrantAccess(seed, projectId, OtherPrincipalId, ProjectAccessRole.Reader);
            await seed.SaveChangesAsync();
        }

        var sut = CreateSut(db.Factory, CreatorPrincipalId);

        // Act
        await sut.UpsertMemberAsync(
            projectId,
            OtherPrincipalId,
            new UpsertProjectMemberRequest { Role = "executor" },
            CancellationToken.None);

        // Assert
        var record = await AuditRecordTestDatabase.ReadLatestAsync(db.Factory, AuditOperations.ProjectMemberSet);
        Assert.Equal(projectId, record.ProjectId);
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        Assert.Equal(OtherPrincipalId, payload.RootElement.GetProperty("principalId").GetGuid());
        Assert.Equal("reader", payload.RootElement.GetProperty("role").GetProperty("before").GetString());
        Assert.Equal("executor", payload.RootElement.GetProperty("role").GetProperty("after").GetString());
    }

    /// <summary>所属を外すと project.member_removed に、外す前のロールを残す。</summary>
    [Fact]
    public async Task RemoveMemberAsync_WritesRemovedRole()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var projectId = await SeedTenantWithProjectAsync(db, grantCreatorAdmin: true);
        await using (var seed = new CoreDbContext(db.Options))
        {
            ProjectTestData.AddPrincipal(seed, TestTenantIds.DefaultTenantId, OtherPrincipalId);
            ProjectTestData.GrantAccess(seed, projectId, OtherPrincipalId, ProjectAccessRole.Publisher);
            await seed.SaveChangesAsync();
        }

        var sut = CreateSut(db.Factory, CreatorPrincipalId);

        // Act
        await sut.RemoveMemberAsync(projectId, OtherPrincipalId, CancellationToken.None);

        // Assert
        var record = await AuditRecordTestDatabase.ReadLatestAsync(db.Factory, AuditOperations.ProjectMemberRemoved);
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        Assert.Equal(OtherPrincipalId, payload.RootElement.GetProperty("principalId").GetGuid());
        Assert.Equal("publisher", payload.RootElement.GetProperty("role").GetString());
    }

    /// <summary>最後の admin を外せないときは、監査記録を残さない。</summary>
    [Fact]
    public async Task RemoveMemberAsync_WritesNoAuditRecord_WhenRejected()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var projectId = await SeedTenantWithProjectAsync(db, grantCreatorAdmin: true);
        var sut = CreateSut(db.Factory, CreatorPrincipalId);

        // Act
        var act = () => sut.RemoveMemberAsync(projectId, CreatorPrincipalId, CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<ApiValidationException>(act);
        Assert.Empty(await AuditRecordTestDatabase.ReadAllAsync(db.Factory));
    }

    /// <summary>監査記録の INSERT が失敗すると、Project も作成者の所属も残らない。</summary>
    [Fact]
    public async Task CreateAsync_RollsBack_WhenAuditInsertFails()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        await using (var seed = database.Factory.CreateDbContext())
        {
            ProjectTestData.AddPrincipal(seed, TestTenantIds.DefaultTenantId, CreatorPrincipalId);
            await seed.SaveChangesAsync();
        }

        var sut = CreateSut(database.Factory, CreatorPrincipalId);
        AuditRecordTestDatabase.RejectInserts(database);

        // Act
        var act = () => sut.CreateAsync(
            new CreateProjectRequest { Slug = "rolled-back", DisplayName = "Rolled back" },
            CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(act);
        await using var verify = database.Factory.CreateDbContext();
        Assert.False(verify.Projects.Any(p => p.Slug == "rolled-back"));
        Assert.False(verify.ProjectAccesses.Any(a => a.PrincipalId == CreatorPrincipalId));
    }
}
