using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Service.Api.Contracts.Admin;
using Statevia.Service.Api.Tests.Infrastructure;
using Statevia.Service.Api.Tests.Infrastructure.Security;
using System.Text.Json;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>Action の別名の作成・更新・削除が、監査記録（<c>audit_records</c>）を同じ保存で残すこと。</summary>
public sealed partial class TenantActionBindingTests
{
    /// <summary>作成は action_binding.created を残し、シークレットの値を残さない。</summary>
    [Fact]
    public async Task CreateAsync_WritesAuditRecordWithoutValue()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "bind-audit@example.com", "password", isTenantAdmin: true);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);

        // Act
        await service.CreateAsync(adminId, Create("order-db", "secret", SecretValue), CancellationToken.None);

        // Assert
        var record = Assert.Single(await AuditRecordTestDatabase.ReadAllAsync(database));
        Assert.Equal(AuditOperations.ActionBindingCreated, record.Operation);
        Assert.Equal(AuditTargetKinds.ActionBinding, record.TargetKind);
        AuditRecordTestDatabase.AssertDefaultOrigin(record);
        await using var db = await database.Factory.CreateDbContextAsync();
        var bindingId = await db.TenantActionBindings.Select(b => b.BindingId).SingleAsync();
        Assert.Equal(bindingId.ToString("D"), record.TargetId);
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        Assert.Equal("order-db", payload.RootElement.GetProperty("name").GetString());
        Assert.Equal("secret", payload.RootElement.GetProperty("kind").GetString());
        Assert.DoesNotContain(SecretValue, record.PayloadJson, StringComparison.Ordinal);
    }

    /// <summary>変数の値も残さない（秘密を含みうるため）。値を送った更新は名前だけを残し、許可する actionId は前後を残す。</summary>
    [Fact]
    public async Task UpdateAsync_WritesValueFieldNameAndAllowedChanges()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "bind-audit-update@example.com", "password", isTenantAdmin: true);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        await service.CreateAsync(adminId, Create("page-size", "variable", "25"), CancellationToken.None);

        // Act
        await service.UpdateAsync(
            adminId,
            "page-size",
            new UpdateTenantActionBindingRequest
            {
                Kind = "variable",
                Value = "variable-value-7c1d",
                AllowedActionIds = ["acme.order.other"]
            },
            CancellationToken.None);

        // Assert
        var record = await AuditRecordTestDatabase.ReadLatestAsync(database, AuditOperations.ActionBindingUpdated);
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        var allowed = payload.RootElement.GetProperty("changes").GetProperty("allowedActionIds");
        Assert.Equal([ActionId], allowed.GetProperty("before").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["acme.order.other"], allowed.GetProperty("after").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["value"], payload.RootElement.GetProperty("changedFields").EnumerateArray().Select(e => e.GetString()));
        Assert.DoesNotContain("variable-value-7c1d", record.PayloadJson, StringComparison.Ordinal);
    }

    /// <summary>シークレットの値を送らない更新は、値を変えていないので changedFields を空にする。</summary>
    [Fact]
    public async Task UpdateAsync_LeavesChangedFieldsEmpty_WhenSecretKept()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "bind-audit-keep@example.com", "password", isTenantAdmin: true);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        await service.CreateAsync(adminId, Create("order-db", "secret", SecretValue), CancellationToken.None);

        // Act
        await service.UpdateAsync(
            adminId,
            "order-db",
            new UpdateTenantActionBindingRequest { Kind = "secret", AllowedActionIds = [ActionId] },
            CancellationToken.None);

        // Assert
        var record = await AuditRecordTestDatabase.ReadLatestAsync(database, AuditOperations.ActionBindingUpdated);
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        Assert.Empty(payload.RootElement.GetProperty("changedFields").EnumerateArray());
        Assert.False(payload.RootElement.GetProperty("changes").TryGetProperty("allowedActionIds", out _));
    }

    /// <summary>削除は action_binding.deleted に名前を残す。</summary>
    [Fact]
    public async Task DeleteAsync_WritesAuditRecord()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "bind-audit-delete@example.com", "password", isTenantAdmin: true);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        await service.CreateAsync(adminId, Create("order-db", "secret", SecretValue), CancellationToken.None);

        // Act
        await service.DeleteAsync(adminId, "order-db", CancellationToken.None);

        // Assert
        var record = await AuditRecordTestDatabase.ReadLatestAsync(database, AuditOperations.ActionBindingDeleted);
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        Assert.Equal("order-db", payload.RootElement.GetProperty("name").GetString());
    }

    /// <summary>監査記録の INSERT が失敗すると、作成も残らない。</summary>
    [Fact]
    public async Task CreateAsync_RollsBack_WhenAuditInsertFails()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "bind-audit-rollback@example.com", "password", isTenantAdmin: true);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        AuditRecordTestDatabase.RejectInserts(database);

        // Act
        var act = () => service.CreateAsync(adminId, Create("order-db", "secret", SecretValue), CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<DbUpdateException>(act);
        await using var db = await database.Factory.CreateDbContextAsync();
        Assert.False(await db.TenantActionBindings.IgnoreQueryFilters().AnyAsync());
    }

    /// <summary>検証で弾いた作成（名前の重複）は、監査記録を増やさない。</summary>
    [Fact]
    public async Task CreateAsync_WritesNoAuditRecord_WhenValidationFails()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "bind-audit-invalid@example.com", "password", isTenantAdmin: true);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        await service.CreateAsync(adminId, Create("order-db", "secret", SecretValue), CancellationToken.None);
        var before = (await AuditRecordTestDatabase.ReadAllAsync(database)).Count;

        // Act
        var act = () => service.CreateAsync(adminId, Create("order-db", "variable", "1"), CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<ArgumentException>(act);
        Assert.Equal(before, (await AuditRecordTestDatabase.ReadAllAsync(database)).Count);
    }
}
