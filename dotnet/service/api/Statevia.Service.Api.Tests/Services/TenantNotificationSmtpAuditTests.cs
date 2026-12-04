using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Service.Api.Contracts.Admin;
using Statevia.Service.Api.Tests.Infrastructure;
using Statevia.Service.Api.Tests.Infrastructure.Security;
using System.Text.Json;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>通知 SMTP の置換と削除が、監査記録（<c>audit_records</c>）を同じ保存で残すこと。</summary>
public sealed partial class TenantNotificationSmtpTests
{
    /// <summary>
    /// 最初の置換は notification_smtp.replaced を 1 件残す。ホストとポートは前後の値、
    /// ユーザー・パスワード・既定 From は名前だけで、値は残さない。
    /// </summary>
    [Fact]
    public async Task ReplaceAsync_WritesAuditRecordWithoutSecrets()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "smtp-audit@example.com", "password", isTenantAdmin: true);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);

        // Act
        await service.ReplaceAsync(adminId, NewRequest("smtp.example.com"), CancellationToken.None);

        // Assert
        var record = Assert.Single(await AuditRecordTestDatabase.ReadAllAsync(database));
        Assert.Equal(AuditOperations.NotificationSmtpReplaced, record.Operation);
        Assert.Equal(AuditTargetKinds.NotificationSmtp, record.TargetKind);
        Assert.Null(record.TargetId);
        AuditRecordTestDatabase.AssertDefaultOrigin(record);
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        var changes = payload.RootElement.GetProperty("changes");
        Assert.Equal(JsonValueKind.Null, changes.GetProperty("host").GetProperty("before").ValueKind);
        Assert.Equal("smtp.example.com", changes.GetProperty("host").GetProperty("after").GetString());
        Assert.Equal(587, changes.GetProperty("port").GetProperty("after").GetInt32());
        Assert.Equal(
            ["user", "password", "defaultFrom"],
            payload.RootElement.GetProperty("changedFields").EnumerateArray().Select(e => e.GetString()));
        Assert.DoesNotContain(Password, record.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("mailer", record.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("from@example.com", record.PayloadJson, StringComparison.Ordinal);
    }

    /// <summary>ホストだけを変えた置換は、ホストの前後と、比べられないパスワードの名前だけを残す。</summary>
    [Fact]
    public async Task ReplaceAsync_WritesOnlyChangedFields_WhenHostChanged()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "smtp-audit-host@example.com", "password", isTenantAdmin: true);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        await service.ReplaceAsync(adminId, NewRequest("smtp.example.com"), CancellationToken.None);

        // Act
        await service.ReplaceAsync(adminId, NewRequest("smtp2.example.com"), CancellationToken.None);

        // Assert
        var record = await AuditRecordTestDatabase.ReadLatestAsync(database, AuditOperations.NotificationSmtpReplaced);
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        var changes = payload.RootElement.GetProperty("changes");
        Assert.Equal("smtp.example.com", changes.GetProperty("host").GetProperty("before").GetString());
        Assert.False(changes.TryGetProperty("port", out _));
        Assert.Equal(
            ["password"],
            payload.RootElement.GetProperty("changedFields").EnumerateArray().Select(e => e.GetString()));
    }

    /// <summary>削除は notification_smtp.deleted を残す。行が無い削除は変更が無いので残さない。</summary>
    [Fact]
    public async Task DeleteAsync_WritesAuditRecord_OnlyWhenRowExists()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "smtp-audit-delete@example.com", "password", isTenantAdmin: true);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        await service.ReplaceAsync(adminId, NewRequest("smtp.example.com"), CancellationToken.None);

        // Act
        await service.DeleteAsync(adminId, CancellationToken.None);
        await service.DeleteAsync(adminId, CancellationToken.None);

        // Assert
        var deleted = (await AuditRecordTestDatabase.ReadAllAsync(database))
            .Where(r => r.Operation == AuditOperations.NotificationSmtpDeleted)
            .ToList();
        Assert.Null(Assert.Single(deleted).PayloadJson);
    }

    /// <summary>監査記録の INSERT が失敗すると、置換も残らない。</summary>
    [Fact]
    public async Task ReplaceAsync_RollsBack_WhenAuditInsertFails()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "smtp-audit-rollback@example.com", "password", isTenantAdmin: true);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        AuditRecordTestDatabase.RejectInserts(database);

        // Act
        var act = () => service.ReplaceAsync(adminId, NewRequest("smtp.example.com"), CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<DbUpdateException>(act);
        await using var db = await database.Factory.CreateDbContextAsync();
        Assert.False(await db.TenantNotificationSmtps.AnyAsync());
    }

    private static PutTenantNotificationSmtpRequest NewRequest(string host) =>
        new()
        {
            Host = host,
            Port = 587,
            User = "mailer",
            Password = Password,
            DefaultFrom = "from@example.com"
        };

    /// <summary>検証で弾いた置換（ポートが範囲外）は、監査記録を残さない。</summary>
    [Fact]
    public async Task ReplaceAsync_WritesNoAuditRecord_WhenValidationFails()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "smtp-audit-invalid@example.com", "password", isTenantAdmin: true);
        var service = CreateService(database, new SettableTenantContextAccessor(), adminId);
        var request = NewRequest("smtp.example.com");
        request.Port = 0;

        // Act
        var act = () => service.ReplaceAsync(adminId, request, CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<ArgumentException>(act);
        Assert.Empty(await AuditRecordTestDatabase.ReadAllAsync(database));
    }
}
