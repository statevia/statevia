using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Infrastructure.Persistence;
using Statevia.Service.Api.Contracts;
using Statevia.Service.Api.Services;
using Statevia.Service.Api.Tests.Infrastructure;
using Statevia.Service.Api.Tests.Infrastructure.Security;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>テナント管理者が自テナントの監査記録を、絞り込みとページングで <c>seq</c> の降順に読めること。</summary>
public sealed class TenantAuditRecordServiceTests
{
    private static readonly AuditRecordListFilter NoFilter = new([], null, null, null, null, null, null, null);
    private static readonly DateTime BaseTime = new(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>自テナントの記録だけが seq の降順で返り、他テナントの記録は含まない。</summary>
    [Fact]
    public async Task ListAsync_ReturnsOwnTenantRecordsInSeqDescendingOrder()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "audit-read-admin@example.com", "password", isTenantAdmin: true);
        await SeedAsync(database, Row(AuditOperations.UserCreated, BaseTime), Row(AuditOperations.ApiKeyIssued, BaseTime.AddMinutes(1)));
        await SeedAsync(database, Row(AuditOperations.GroupCreated, BaseTime) with { TenantId = TestTenantIds.T1TenantId });
        var service = CreateService(database, adminId);

        // Act
        var page = await service.ListAsync(adminId, NoFilter, new PageQuery(0, 10), CancellationToken.None);

        // Assert
        Assert.Equal(2, page.TotalCount);
        Assert.Equal([AuditOperations.ApiKeyIssued, AuditOperations.UserCreated], page.Items.Select(item => item.Operation));
        Assert.True(page.Items[0].Seq > page.Items[1].Seq);
        Assert.False(page.HasMore);
    }

    /// <summary>offset と limit でページを切り、残りがあるときは hasMore が true になる。</summary>
    [Fact]
    public async Task ListAsync_PagesWithOffsetAndLimit()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "audit-read-page@example.com", "password", isTenantAdmin: true);
        await SeedAsync(database, [.. Enumerable.Range(0, 5).Select(index => Row(AuditOperations.UserUpdated, BaseTime.AddMinutes(index), targetId: $"t{index}"))]);
        var service = CreateService(database, adminId);

        // Act
        var page = await service.ListAsync(adminId, NoFilter, new PageQuery(1, 2), CancellationToken.None);

        // Assert
        Assert.Equal(5, page.TotalCount);
        Assert.Equal(["t3", "t2"], page.Items.Select(item => item.TargetId));
        Assert.True(page.HasMore);
        Assert.Equal(1, page.Offset);
        Assert.Equal(2, page.Limit);
    }

    /// <summary>絞り込みはすべて AND で効き、操作名はどれかに一致、期間は下限を含み上限を含まない。</summary>
    [Fact]
    public async Task ListAsync_AppliesAllFiltersWithAnd()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "audit-read-filter@example.com", "password", isTenantAdmin: true);
        var projectId = Guid.NewGuid();
        var match = Row(AuditOperations.ProjectUpdated, BaseTime.AddHours(1), targetId: "p1") with
        {
            ActorId = "actor-1",
            TargetKind = "project",
            ProjectId = projectId,
            CorrelationId = "trace-1",
        };
        await SeedAsync(
            database,
            match,
            match with { AuditRecordId = Guid.NewGuid(), CorrelationId = "trace-2" },
            match with { AuditRecordId = Guid.NewGuid(), Operation = AuditOperations.ProjectCreated, ActorId = "actor-2" },
            match with { AuditRecordId = Guid.NewGuid(), OccurredAt = BaseTime.AddHours(2) });
        var service = CreateService(database, adminId);
        var filter = new AuditRecordListFilter(
            Operations: [AuditOperations.ProjectUpdated, AuditOperations.ProjectMemberSet],
            ActorId: "actor-1",
            TargetKind: "project",
            TargetId: "p1",
            ProjectId: projectId,
            CorrelationId: "trace-1",
            OccurredFrom: BaseTime.AddHours(1),
            OccurredTo: BaseTime.AddHours(2));

        // Act
        var page = await service.ListAsync(adminId, filter, new PageQuery(0, 10), CancellationToken.None);

        // Assert
        var item = Assert.Single(page.Items);
        Assert.Equal(match.AuditRecordId, item.AuditRecordId);
        Assert.Equal(1, page.TotalCount);
    }

    /// <summary>他テナントの Project ID で絞っても、他テナントの記録は返らない。</summary>
    [Fact]
    public async Task ListAsync_WhenFilteringByOtherTenantProject_ReturnsEmpty()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "audit-read-other@example.com", "password", isTenantAdmin: true);
        var otherProjectId = Guid.NewGuid();
        await SeedAsync(database, Row(AuditOperations.ProjectCreated, BaseTime) with { TenantId = TestTenantIds.T1TenantId, ProjectId = otherProjectId });
        var service = CreateService(database, adminId);

        // Act
        var page = await service.ListAsync(adminId, NoFilter with { ProjectId = otherProjectId }, new PageQuery(0, 10), CancellationToken.None);

        // Assert
        Assert.Empty(page.Items);
        Assert.Equal(0, page.TotalCount);
    }

    /// <summary>
    /// Actor の表示名は user / service_account の Principal から読んだ時点の名前を引く。
    /// 見つからない Principal と、Principal でない種類（system）は null。
    /// </summary>
    [Fact]
    public async Task ListAsync_ResolvesActorDisplayNames()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "audit-read-names@example.com", "password", isTenantAdmin: true);
        var serviceAccountPrincipalId = await SeedServiceAccountPrincipalAsync(database, "nightly-sync");
        var missingPrincipalId = Guid.NewGuid();
        await SeedAsync(
            database,
            Row(AuditOperations.UserCreated, BaseTime, targetId: "user") with { ActorKind = AuditActorKinds.User, ActorId = adminId.ToString("D") },
            Row(AuditOperations.UserCreated, BaseTime, targetId: "sa") with { ActorKind = AuditActorKinds.ServiceAccount, ActorId = serviceAccountPrincipalId.ToString("D") },
            Row(AuditOperations.UserCreated, BaseTime, targetId: "missing") with { ActorKind = AuditActorKinds.User, ActorId = missingPrincipalId.ToString("D") },
            Row(AuditOperations.UserCreated, BaseTime, targetId: "system"));
        var service = CreateService(database, adminId);

        // Act
        var page = await service.ListAsync(adminId, NoFilter, new PageQuery(0, 10), CancellationToken.None);

        // Assert
        var names = page.Items.ToDictionary(item => item.TargetId!, item => item.ActorDisplayName);
        Assert.Equal("audit-read-names@example.com", names["user"]);
        Assert.Equal("nightly-sync", names["sa"]);
        Assert.Null(names["missing"]);
        Assert.Null(names["system"]);
    }

    /// <summary>
    /// 対象の名前は種類ごとの主キーで今の名前を引く（ユーザーはユーザー ID から Principal の表示名）。
    /// 行が無い対象と、名前を持たない種類（notification_smtp）は null。
    /// </summary>
    [Fact]
    public async Task ListAsync_ResolvesTargetDisplayNames()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "audit-read-targets@example.com", "password", isTenantAdmin: true);
        var groupId = Guid.NewGuid();
        var serviceAccountId = Guid.NewGuid();
        var serviceAccountPrincipalId = await SeedServiceAccountPrincipalAsync(database, "sa-principal");
        Guid userId;
        await using (var db = await database.Factory.CreateDbContextAsync())
        {
            userId = await db.UserPrincipals.Where(link => link.PrincipalId == adminId).Select(link => link.UserId).SingleAsync();
            var now = DateTime.UtcNow;
            db.Groups.Add(new GroupRow { GroupId = groupId, TenantId = TestTenantIds.DefaultTenantId, Name = "operators", CreatedAt = now, UpdatedAt = now });
            db.ServiceAccounts.Add(new ServiceAccountRow
            {
                ServiceAccountId = serviceAccountId,
                TenantId = TestTenantIds.DefaultTenantId,
                PrincipalId = serviceAccountPrincipalId,
                Name = "nightly-sync",
                CreatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        await SeedAsync(
            database,
            Row(AuditOperations.UserUpdated, BaseTime) with { TargetKind = AuditTargetKinds.User, TargetId = userId.ToString("D") },
            Row(AuditOperations.GroupCreated, BaseTime) with { TargetKind = AuditTargetKinds.Group, TargetId = groupId.ToString("D") },
            Row(AuditOperations.ServiceAccountUpdated, BaseTime) with { TargetKind = AuditTargetKinds.ServiceAccount, TargetId = serviceAccountId.ToString("D") },
            Row(AuditOperations.ActionBindingDeleted, BaseTime) with { TargetKind = AuditTargetKinds.ActionBinding, TargetId = Guid.NewGuid().ToString("D") },
            Row(AuditOperations.NotificationSmtpReplaced, BaseTime) with { TargetKind = AuditTargetKinds.NotificationSmtp, TargetId = null });
        var service = CreateService(database, adminId);

        // Act
        var page = await service.ListAsync(adminId, NoFilter, new PageQuery(0, 10), CancellationToken.None);

        // Assert
        var names = page.Items.ToDictionary(item => item.Operation, item => item.TargetDisplayName);
        Assert.Equal("audit-read-targets@example.com", names[AuditOperations.UserUpdated]);
        Assert.Equal("operators", names[AuditOperations.GroupCreated]);
        Assert.Equal("nightly-sync", names[AuditOperations.ServiceAccountUpdated]);
        Assert.Null(names[AuditOperations.ActionBindingDeleted]);
        Assert.Null(names[AuditOperations.NotificationSmtpReplaced]);
    }

    /// <summary>payload は保存した JSON をそのまま返し、無ければ null。</summary>
    [Fact]
    public async Task ListAsync_ReturnsPayloadAsStored()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "audit-read-payload@example.com", "password", isTenantAdmin: true);
        await SeedAsync(
            database,
            Row(AuditOperations.UserUpdated, BaseTime, targetId: "with") with { PayloadJson = """{"changes":{"isActive":{"before":true,"after":false}}}""" },
            Row(AuditOperations.UserUpdated, BaseTime, targetId: "without"));
        var service = CreateService(database, adminId);

        // Act
        var page = await service.ListAsync(adminId, NoFilter, new PageQuery(0, 10), CancellationToken.None);

        // Assert
        var payloads = page.Items.ToDictionary(item => item.TargetId!, item => item.Payload);
        var isActive = payloads["with"]!.Value.GetProperty("changes").GetProperty("isActive");
        Assert.True(isActive.GetProperty("before").GetBoolean());
        Assert.False(isActive.GetProperty("after").GetBoolean());
        Assert.Null(payloads["without"]);
    }

    /// <summary>テナント管理者でない呼び出しは 403（FORBIDDEN）。</summary>
    [Fact]
    public async Task ListAsync_WhenCallerIsNotTenantAdmin_ThrowsForbidden()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var memberId = await SecurityTestSeed.SeedUserAsync(database, "audit-read-member@example.com", "password", isTenantAdmin: false);
        var service = CreateService(database, memberId);

        // Act
        var exception = await Assert.ThrowsAsync<ForbiddenException>(
            () => service.ListAsync(memberId, NoFilter, new PageQuery(0, 10), CancellationToken.None));

        // Assert
        Assert.Equal(ApiErrorCodes.Forbidden, exception.Code);
    }

    /// <summary>読み取りは監査しない（読んでも監査記録が増えない）。</summary>
    [Fact]
    public async Task ListAsync_DoesNotWriteAuditRecords()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var adminId = await SecurityTestSeed.SeedUserAsync(database, "audit-read-noaudit@example.com", "password", isTenantAdmin: true);
        await SeedAsync(database, Row(AuditOperations.UserCreated, BaseTime));
        var service = CreateService(database, adminId);

        // Act
        await service.ListAsync(adminId, NoFilter, new PageQuery(0, 10), CancellationToken.None);

        // Assert
        Assert.Single(await AuditRecordTestDatabase.ReadAllAsync(database));
    }

    private static TenantAuditRecordService CreateService(SqliteTestDatabase database, Guid callerPrincipalId)
    {
        var tenantContext = new SettableTenantContextAccessor();
        tenantContext.Set(TestTenantIds.DefaultContext with { PrincipalId = callerPrincipalId });
        return new TenantAuditRecordService(
            database.Factory,
            tenantContext,
            new TenantAdminAuthorization(new PlatformDataAccess(database.Factory, new DefaultIdGenerator())));
    }

    private static SeedRecord Row(string operation, DateTime occurredAt, string? targetId = null) =>
        new()
        {
            AuditRecordId = Guid.NewGuid(),
            TenantId = TestTenantIds.DefaultTenantId,
            OccurredAt = occurredAt,
            ActorKind = AuditActorKinds.System,
            Operation = operation,
            TargetKind = "test",
            TargetId = targetId,
        };

    /// <summary>引数の順に追加する（seq は追加順に振られる）。</summary>
    private static async Task SeedAsync(SqliteTestDatabase database, params SeedRecord[] records)
    {
        foreach (var record in records)
        {
            await using var db = await database.Factory.CreateDbContextAsync();
            db.AuditRecords.Add(new AuditRecordRow
            {
                AuditRecordId = record.AuditRecordId,
                TenantId = record.TenantId,
                OccurredAt = record.OccurredAt,
                ActorKind = record.ActorKind,
                ActorId = record.ActorId,
                CorrelationId = record.CorrelationId,
                Operation = record.Operation,
                TargetKind = record.TargetKind,
                TargetId = record.TargetId,
                ProjectId = record.ProjectId,
                PayloadJson = record.PayloadJson,
                SchemaVersion = 1,
            });
            await db.SaveChangesAsync();
        }
    }

    private static async Task<Guid> SeedServiceAccountPrincipalAsync(SqliteTestDatabase database, string displayName)
    {
        var principalId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = await database.Factory.CreateDbContextAsync();
        db.Principals.Add(new PrincipalRow
        {
            PrincipalId = principalId,
            TenantId = TestTenantIds.DefaultTenantId,
            PrincipalScope = PrincipalScope.Tenant,
            PrincipalType = PrincipalType.ServiceAccount,
            DisplayName = displayName,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return principalId;
    }

    /// <summary>投入する監査記録（with で派生を作れるよう record にした）。</summary>
    private sealed record SeedRecord
    {
        public Guid AuditRecordId { get; init; }

        public Guid TenantId { get; init; }

        public DateTime OccurredAt { get; init; }

        public string ActorKind { get; init; } = "";

        public string? ActorId { get; init; }

        public string? CorrelationId { get; init; }

        public string Operation { get; init; } = "";

        public string TargetKind { get; init; } = "";

        public string? TargetId { get; init; }

        public Guid? ProjectId { get; init; }

        public string? PayloadJson { get; init; }
    }
}
