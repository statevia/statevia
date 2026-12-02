using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Infrastructure.Persistence;
using Statevia.Service.Api.Contracts.Admin;
using Statevia.Service.Api.Services;
using Statevia.Service.Api.Tests.Infrastructure;
using Statevia.Service.Api.Tests.Infrastructure.Security;
using System.Text.Json;

namespace Statevia.Service.Api.Tests.Services;

/// <summary><see cref="TenantAdministrationService"/> の変更系が監査記録（<c>audit_records</c>）を業務の変更と一緒に残すこと。</summary>
public sealed partial class TenantAdministrationServiceTests
{
    private const string AuditTraceId = "trace-admin-audit";

    /// <summary>ユーザー作成は user.created を 1 件残し、パスワードとメールアドレスを残さない。</summary>
    [Fact]
    public async Task CreateUserAsync_WritesAuditRecordWithoutSecrets()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SeedAdminAsync(database);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);

        // Act
        var created = await service.CreateUserAsync(
            adminId,
            new CreateAdminUserRequest
            {
                Username = "audited-user",
                Email = "audited-user@example.com",
                Password = "initialpw1-secret"
            },
            CancellationToken.None);

        // Assert
        var record = Assert.Single(await ReadAuditRecordsAsync(database));
        Assert.Equal(AuditOperations.UserCreated, record.Operation);
        Assert.Equal(AuditTargetKinds.User, record.TargetKind);
        Assert.Equal(created.UserId.ToString("D"), record.TargetId);
        Assert.Equal(TestTenantIds.DefaultTenantId, record.TenantId);
        Assert.Equal(AuditActorKinds.User, record.ActorKind);
        Assert.Equal(adminId.ToString("D"), record.ActorId);
        Assert.Equal(AuditTraceId, record.CorrelationId);
        Assert.DoesNotContain("initialpw1-secret", record.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("password", record.PayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("audited-user@example.com", record.PayloadJson, StringComparison.Ordinal);
    }

    /// <summary>ユーザー更新は user.updated に、変わった項目の前後の値を残す。</summary>
    [Fact]
    public async Task UpdateUserAsync_WritesChangedFields()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SeedAdminAsync(database);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        var created = await CreateUserAsync(service, adminId, "update-me");

        // Act
        await service.UpdateUserAsync(
            adminId,
            created.UserId,
            new UpdateAdminUserRequest { IsActive = false, IsTenantAdmin = false },
            CancellationToken.None);

        // Assert
        var record = await ReadLatestAsync(database, AuditOperations.UserUpdated);
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        var changes = payload.RootElement.GetProperty("changes");
        Assert.True(changes.GetProperty("isActive").GetProperty("before").GetBoolean());
        Assert.False(changes.GetProperty("isActive").GetProperty("after").GetBoolean());
        Assert.False(changes.TryGetProperty("isTenantAdmin", out _));
    }

    /// <summary>管理者のパスワード上書きは user.password_reset に項目名だけを残し、平文もハッシュも残さない。</summary>
    [Fact]
    public async Task UpdateUserPasswordAsync_WritesFieldNameOnly()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SeedAdminAsync(database);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        var created = await CreateUserAsync(service, adminId, "reset-me");

        // Act
        await service.UpdateUserPasswordAsync(
            adminId,
            created.UserId,
            new UpdateAdminUserPasswordRequest { NewPassword = "replaced-secret-1" },
            CancellationToken.None);

        // Assert
        var record = await ReadLatestAsync(database, AuditOperations.UserPasswordReset);
        Assert.Equal(created.UserId.ToString("D"), record.TargetId);
        Assert.Equal("""{"changedFields":["password"]}""", record.PayloadJson);
        await using var db = await database.Factory.CreateDbContextAsync();
        var hash = await db.Users.Where(u => u.UserId == created.UserId).Select(u => u.PasswordHash).SingleAsync();
        Assert.DoesNotContain(hash, record.PayloadJson, StringComparison.Ordinal);
    }

    /// <summary>グループの作成・メンバー置換・権限置換は、それぞれ監査記録を残し、置換は前後を残す。</summary>
    [Fact]
    public async Task GroupOperations_WriteAuditRecords()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        await new PlatformDataAccess(database.Factory, new DefaultIdGenerator()).EnsurePermissionCatalogAsync(CancellationToken.None);
        var adminId = await SeedAdminAsync(database);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        var member = await CreateUserAsync(service, adminId, "group-member");

        // Act
        var group = await service.CreateGroupAsync(
            adminId,
            new CreateAdminGroupRequest { Name = "audited-group" },
            CancellationToken.None);
        await service.SetGroupMembersAsync(
            adminId,
            group.GroupId,
            new SetAdminGroupMembersRequest { UserIds = [member.UserId] },
            CancellationToken.None);
        await service.SetGroupPermissionsAsync(
            adminId,
            group.GroupId,
            new SetAdminGroupPermissionsRequest { PermissionKeys = [WellKnownPermissionKeys.DefinitionsRead] },
            CancellationToken.None);

        // Assert
        var records = await ReadAuditRecordsAsync(database);
        var groupRecords = records.Where(r => r.TargetKind == AuditTargetKinds.Group).ToList();
        Assert.Equal(
            [AuditOperations.GroupCreated, AuditOperations.GroupMembersReplaced, AuditOperations.GroupPermissionsReplaced],
            groupRecords.Select(r => r.Operation));
        Assert.All(groupRecords, r => Assert.Equal(group.GroupId.ToString("D"), r.TargetId));
        using var members = JsonDocument.Parse(groupRecords[1].PayloadJson!);
        Assert.Equal(0, members.RootElement.GetProperty("userIds").GetProperty("before").GetArrayLength());
        Assert.Equal(
            member.UserId,
            members.RootElement.GetProperty("userIds").GetProperty("after")[0].GetGuid());
        using var permissions = JsonDocument.Parse(groupRecords[2].PayloadJson!);
        Assert.Equal(
            WellKnownPermissionKeys.DefinitionsRead,
            permissions.RootElement.GetProperty("permissionKeys").GetProperty("after")[0].GetString());
    }

    /// <summary>API キーの発行と失効は監査記録を残し、キー本体・prefix・ハッシュを残さない。</summary>
    [Fact]
    public async Task ApiKeyOperations_WriteAuditRecordsWithoutKey()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        await new PlatformDataAccess(database.Factory, new DefaultIdGenerator()).EnsurePermissionCatalogAsync(CancellationToken.None);
        var adminId = await SeedAdminAsync(database);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);

        // Act
        var created = await service.CreateApiKeyAsync(
            adminId,
            new CreateAdminApiKeyRequest { Name = "audited-key", AllowedScopes = [WellKnownPermissionKeys.ExecutionsRead] },
            CancellationToken.None);
        await service.RevokeApiKeyAsync(adminId, created.ApiKeyId, CancellationToken.None);

        // Assert
        var records = await ReadAuditRecordsAsync(database);
        Assert.Equal([AuditOperations.ApiKeyIssued, AuditOperations.ApiKeyRevoked], records.Select(r => r.Operation));
        Assert.All(records, r => Assert.Equal(created.ApiKeyId.ToString("D"), r.TargetId));
        await using var db = await database.Factory.CreateDbContextAsync();
        var keyHash = await db.ApiKeys.Where(k => k.ApiKeyId == created.ApiKeyId).Select(k => k.KeyHash).SingleAsync();
        Assert.All(records, r =>
        {
            Assert.DoesNotContain(created.PlainKey, r.PayloadJson, StringComparison.Ordinal);
            Assert.DoesNotContain(created.KeyPrefix, r.PayloadJson, StringComparison.Ordinal);
            Assert.DoesNotContain(keyHash, r.PayloadJson, StringComparison.Ordinal);
        });
    }

    /// <summary>ServiceAccount の作成と更新は監査記録を残し、更新は変わった項目の前後を残す。</summary>
    [Fact]
    public async Task ServiceAccountOperations_WriteAuditRecords()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SeedAdminAsync(database);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        var group = await service.CreateGroupAsync(
            adminId,
            new CreateAdminGroupRequest { Name = "sa-audit-group" },
            CancellationToken.None);

        // Act
        var created = await service.CreateServiceAccountAsync(
            adminId,
            new CreateAdminServiceAccountRequest { Name = "audited-sa", GroupIds = [group.GroupId] },
            CancellationToken.None);
        await service.UpdateServiceAccountAsync(
            adminId,
            created.ServiceAccountId,
            new UpdateAdminServiceAccountRequest { DisplayName = "renamed-sa" },
            CancellationToken.None);

        // Assert
        var records = (await ReadAuditRecordsAsync(database))
            .Where(r => r.TargetKind == AuditTargetKinds.ServiceAccount)
            .ToList();
        Assert.Equal(
            [AuditOperations.ServiceAccountCreated, AuditOperations.ServiceAccountUpdated],
            records.Select(r => r.Operation));
        using var payload = JsonDocument.Parse(records[1].PayloadJson!);
        var displayName = payload.RootElement.GetProperty("changes").GetProperty("displayName");
        Assert.Equal("audited-sa", displayName.GetProperty("before").GetString());
        Assert.Equal("renamed-sa", displayName.GetProperty("after").GetString());
    }

    /// <summary>実行リソース許可の置換は resource_grants.replaced を対象のユーザー ID で残す。</summary>
    [Fact]
    public async Task ReplaceUserResourceGrantsAsync_WritesAuditRecord()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SeedAdminAsync(database);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        var user = await CreateUserAsync(service, adminId, "grant-target");

        // Act
        await service.ReplaceUserResourceGrantsAsync(
            adminId,
            user.UserId,
            new ReplacePrincipalResourceGrantsRequest { ProjectIds = [], DefinitionIds = [] },
            CancellationToken.None);

        // Assert
        var record = await ReadLatestAsync(database, AuditOperations.ResourceGrantsReplaced);
        Assert.Equal(AuditTargetKinds.User, record.TargetKind);
        Assert.Equal(user.UserId.ToString("D"), record.TargetId);
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        Assert.Equal(user.PrincipalId, payload.RootElement.GetProperty("principalId").GetGuid());
    }

    /// <summary>監査記録の INSERT が失敗すると、ユーザーの作成も残らない。</summary>
    [Fact]
    public async Task CreateUserAsync_RollsBack_WhenAuditInsertFails()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SeedAdminAsync(database);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        RejectAuditInserts(database);

        // Act
        var act = () => CreateUserAsync(service, adminId, "rolled-back");

        // Assert
        await Assert.ThrowsAsync<DbUpdateException>(act);
        await using var db = await database.Factory.CreateDbContextAsync();
        Assert.False(await db.Users.AnyAsync(u => u.Username == "rolled-back"));
    }

    /// <summary>監査記録の INSERT が失敗すると、実行リソース許可の置換も残らない。</summary>
    [Fact]
    public async Task ReplaceUserResourceGrantsAsync_RollsBack_WhenAuditInsertFails()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SeedAdminAsync(database);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        var user = await CreateUserAsync(service, adminId, "grant-rollback");
        var keptProjectId = Guid.NewGuid();
        await using (var seed = await database.Factory.CreateDbContextAsync())
        {
            seed.PrincipalResourceGrants.Add(new PrincipalResourceGrantRow
            {
                TenantId = TestTenantIds.DefaultTenantId,
                PrincipalId = user.PrincipalId,
                ResourceKind = PrincipalResourceGrantKinds.Project,
                ResourceId = keptProjectId,
                CreatedAt = DateTime.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        RejectAuditInserts(database);

        // Act
        var act = () => service.ReplaceUserResourceGrantsAsync(
            adminId,
            user.UserId,
            new ReplacePrincipalResourceGrantsRequest { ProjectIds = [], DefinitionIds = [] },
            CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<DbUpdateException>(act);
        await using var db = await database.Factory.CreateDbContextAsync();
        Assert.True(await db.PrincipalResourceGrants.AnyAsync(g => g.ResourceId == keptProjectId));
    }

    /// <summary>検証で失敗した操作は、業務の変更も監査記録も残さない。</summary>
    [Fact]
    public async Task CreateUserAsync_WritesNoAuditRecord_WhenValidationFails()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SeedAdminAsync(database);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        await CreateUserAsync(service, adminId, "duplicate");
        var before = (await ReadAuditRecordsAsync(database)).Count;

        // Act
        var act = () => CreateUserAsync(service, adminId, "duplicate");

        // Assert
        await Assert.ThrowsAsync<ArgumentException>(act);
        Assert.Equal(before, (await ReadAuditRecordsAsync(database)).Count);
    }

    private static Task<Guid> SeedAdminAsync(SqliteTestDatabase database) =>
        SecurityTestSeed.SeedUserAsync(database, $"admin-{Guid.NewGuid():N}@example.com", "password", isTenantAdmin: true);

    private static Task<AdminUserListItemDto> CreateUserAsync(
        TenantAdministrationService service,
        Guid adminId,
        string username) =>
        service.CreateUserAsync(
            adminId,
            new CreateAdminUserRequest { Username = username, Password = "initialpw1" },
            CancellationToken.None);

    private static async Task<List<AuditRecordRow>> ReadAuditRecordsAsync(SqliteTestDatabase database)
    {
        await using var db = await database.Factory.CreateDbContextAsync();
        return await db.AuditRecords.AsNoTracking().OrderBy(r => r.Seq).ToListAsync();
    }

    private static async Task<AuditRecordRow> ReadLatestAsync(SqliteTestDatabase database, string operation) =>
        (await ReadAuditRecordsAsync(database)).Last(r => r.Operation == operation);

    /// <summary>以降の監査記録の INSERT を DB で失敗させる。</summary>
    private static void RejectAuditInserts(SqliteTestDatabase database)
    {
        using var command = database.Connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER audit_records_reject_insert BEFORE INSERT ON audit_records
            BEGIN
                SELECT RAISE(ABORT, 'audit insert rejected');
            END;
            """;
        command.ExecuteNonQuery();
    }

    private sealed class FixedCorrelationIdAccessor(string correlationId) : ICorrelationIdAccessor
    {
        public string GetCorrelationId() => correlationId;
    }
}
