using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Services;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>
/// <see cref="ExecutionScheduleService"/> の作成が、テナント上限（ソフトリミット）の <c>tenant.schedules</c> で止まることを確かめる。
/// </summary>
public sealed partial class ExecutionScheduleServiceTests
{
    /// <summary>削除していない定期実行の件数が上限に達していると、作成は保存されず、監査記録も残らない。</summary>
    [Fact]
    public async Task CreateAsync_WhenScheduleCountReachesLimit_ThrowsAndDoesNotSave()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var definitionId = Guid.NewGuid();
        var runAs = Guid.NewGuid();
        await SeedDefinitionAsync(db, definitionId, executorMembers: [runAs]);
        await SeedScheduleAsync(db, definitionId, "existing");
        var sut = CreateSut(db, Guid.NewGuid(), runAs, limits: LimitsWithSchedules(1));

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.CreateAsync(NewCreateRequest(definitionId, runAs), CancellationToken.None));

        // Assert
        var exceeded = Assert.IsType<TenantLimitExceededException>(exception);
        Assert.Equal(("tenant.schedules", 1), (exceeded.LimitKey, exceeded.Limit));
        await using var verify = db.Factory.CreateDbContext();
        Assert.Equal(["existing"], await verify.ExecutionSchedules.Select(row => row.Name).ToListAsync());
        Assert.Empty(await verify.AuditRecords.ToListAsync());
    }

    /// <summary>件数が上限より 1 少ないときは作成でき、ちょうど上限の件数になる。</summary>
    [Fact]
    public async Task CreateAsync_WhenScheduleCountIsOneBelowLimit_Creates()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var definitionId = Guid.NewGuid();
        var runAs = Guid.NewGuid();
        await SeedDefinitionAsync(db, definitionId, executorMembers: [runAs]);
        await SeedScheduleAsync(db, definitionId, "existing");
        var sut = CreateSut(db, Guid.NewGuid(), runAs, limits: LimitsWithSchedules(2));

        // Act
        await sut.CreateAsync(NewCreateRequest(definitionId, runAs), CancellationToken.None);

        // Assert
        await using var verify = db.Factory.CreateDbContext();
        Assert.Equal(2, await verify.ExecutionSchedules.CountAsync());
    }

    /// <summary>無効にした定期実行は件数に数えるので、無効のものだけで上限に達していても作成を拒否する。</summary>
    [Fact]
    public async Task CreateAsync_WhenDisabledScheduleFillsLimit_Throws()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var definitionId = Guid.NewGuid();
        var runAs = Guid.NewGuid();
        await SeedDefinitionAsync(db, definitionId, executorMembers: [runAs]);
        await SeedScheduleAsync(db, definitionId, "disabled", enabled: false);
        var sut = CreateSut(db, Guid.NewGuid(), runAs, limits: LimitsWithSchedules(1));

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.CreateAsync(NewCreateRequest(definitionId, runAs), CancellationToken.None));

        // Assert
        Assert.IsType<TenantLimitExceededException>(exception);
    }

    /// <summary>削除した定期実行とシステムの定期実行は件数に数えないので、それらが上限の数だけあっても作成できる。</summary>
    [Fact]
    public async Task CreateAsync_WhenOnlyDeletedAndSystemSchedulesExist_Creates()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var definitionId = Guid.NewGuid();
        var runAs = Guid.NewGuid();
        await SeedDefinitionAsync(db, definitionId, executorMembers: [runAs]);
        await SeedScheduleAsync(db, definitionId, "deleted", deleted: true);
        await SeedScheduleAsync(db, definitionId: null, "stuck-execution-report", jobKey: "stuck-execution-report");
        var sut = CreateSut(db, Guid.NewGuid(), runAs, limits: LimitsWithSchedules(1));

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.CreateAsync(NewCreateRequest(definitionId, runAs), CancellationToken.None));

        // Assert
        Assert.Null(exception);
    }

    /// <summary>上限に達していても、1 件を削除すると枠が空いて作成できる。</summary>
    [Fact]
    public async Task CreateAsync_AfterDeletingOneScheduleAtLimit_Creates()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var definitionId = Guid.NewGuid();
        var runAs = Guid.NewGuid();
        await SeedDefinitionAsync(db, definitionId, executorMembers: [runAs]);
        var existingId = await SeedScheduleAsync(db, definitionId, "existing");
        var sut = CreateSut(db, Guid.NewGuid(), runAs, limits: LimitsWithSchedules(1));
        await sut.DeleteAsync(existingId, CancellationToken.None);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.CreateAsync(NewCreateRequest(definitionId, runAs), CancellationToken.None));

        // Assert
        Assert.Null(exception);
    }

    /// <summary>名前が重複しているときは、上限に達していても名前の 422 を先に返す。</summary>
    [Fact]
    public async Task CreateAsync_WhenNameDuplicatedAtLimit_ThrowsValidationBeforeLimit()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var definitionId = Guid.NewGuid();
        var runAs = Guid.NewGuid();
        await SeedDefinitionAsync(db, definitionId, executorMembers: [runAs]);
        await SeedScheduleAsync(db, definitionId, "nightly-job");
        var sut = CreateSut(db, Guid.NewGuid(), runAs, limits: LimitsWithSchedules(1));

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.CreateAsync(NewCreateRequest(definitionId, runAs), CancellationToken.None));

        // Assert
        Assert.Equal("name", ReadField(Assert.IsType<ApiValidationException>(exception)));
    }

    /// <summary>cron が不正なときは、上限に達していても cron の 422 を先に返す。</summary>
    [Fact]
    public async Task CreateAsync_WhenCronInvalidAtLimit_ThrowsValidationBeforeLimit()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var definitionId = Guid.NewGuid();
        var runAs = Guid.NewGuid();
        await SeedDefinitionAsync(db, definitionId, executorMembers: [runAs]);
        await SeedScheduleAsync(db, definitionId, "existing");
        var sut = CreateSut(db, Guid.NewGuid(), runAs, limits: LimitsWithSchedules(1));
        var request = NewCreateRequest(definitionId, runAs);
        request.CronExpression = "not-a-cron";

        // Act
        var exception = await Record.ExceptionAsync(() => sut.CreateAsync(request, CancellationToken.None));

        // Assert
        Assert.Equal("cronExpression", ReadField(Assert.IsType<ApiValidationException>(exception)));
    }

    /// <summary>run-as が <c>executions.write</c> を持たないときは、上限に達していても run-as の 422 を先に返す。</summary>
    [Fact]
    public async Task CreateAsync_WhenRunAsLacksExecutionsWriteAtLimit_ThrowsValidationBeforeLimit()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var definitionId = Guid.NewGuid();
        var runAs = Guid.NewGuid();
        await SeedDefinitionAsync(db, definitionId, executorMembers: [runAs]);
        await SeedScheduleAsync(db, definitionId, "existing");
        var sut = CreateSut(
            db,
            Guid.NewGuid(),
            runAs,
            principals: ServiceAccountWithoutExecutionsWrite(runAs),
            limits: LimitsWithSchedules(1));

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.CreateAsync(NewCreateRequest(definitionId, runAs), CancellationToken.None));

        // Assert
        Assert.Equal("runAsPrincipalId", ReadField(Assert.IsType<ApiValidationException>(exception)));
    }

    /// <summary>上限に達していても、既にある定期実行の無効化（更新）は通る。</summary>
    [Fact]
    public async Task UpdateAsync_WhenScheduleCountReachesLimit_Updates()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var definitionId = Guid.NewGuid();
        var runAs = Guid.NewGuid();
        await SeedDefinitionAsync(db, definitionId, executorMembers: [runAs]);
        var existingId = await SeedScheduleAsync(db, definitionId, "existing", runAsPrincipalId: runAs);
        var sut = CreateSut(db, Guid.NewGuid(), runAs, limits: LimitsWithSchedules(1));

        // Act
        var updated = await sut.UpdateAsync(
            existingId,
            new UpdateExecutionScheduleRequest { Name = "renamed", Enabled = false },
            CancellationToken.None);

        // Assert
        Assert.Equal(("renamed", false), (updated.Name, updated.Enabled));
    }

    /// <summary>上限に達していても、既にある定期実行の手動実行は通る。</summary>
    [Fact]
    public async Task RunNowAsync_WhenScheduleCountReachesLimit_Dispatches()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var definitionId = Guid.NewGuid();
        var runAs = Guid.NewGuid();
        await SeedDefinitionAsync(db, definitionId, executorMembers: [runAs]);
        var existingId = await SeedScheduleAsync(db, definitionId, "existing", runAsPrincipalId: runAs);
        var sut = CreateSut(db, Guid.NewGuid(), runAs, limits: LimitsWithSchedules(1));

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.RunNowAsync(existingId, idempotencyKey: null, CancellationToken.None));

        // Assert
        Assert.Null(exception);
    }

    /// <summary>既定のテナントの <c>tenant.schedules</c> に上書きを置いた解決を返す。</summary>
    private static FixedTenantLimitResolver LimitsWithSchedules(int limit)
    {
        var limits = new FixedTenantLimitResolver();
        limits.SetOverride(TestTenantIds.DefaultTenantId, TenantLimitCatalog.TenantSchedules, limit);
        return limits;
    }

    /// <summary>既定のテナントに定期実行を直接追加する。<paramref name="jobKey"/> を渡すとシステムの定期実行になる。</summary>
    /// <returns>追加した定期実行の ID。</returns>
    private static async Task<Guid> SeedScheduleAsync(
        SqliteTestDatabase db,
        Guid? definitionId,
        string name,
        bool enabled = true,
        bool deleted = false,
        string? jobKey = null,
        Guid? runAsPrincipalId = null)
    {
        var now = DateTime.UtcNow;
        var scheduleId = Guid.NewGuid();
        await using var ctx = db.Factory.CreateDbContext();
        ctx.ExecutionSchedules.Add(new ExecutionScheduleRow
        {
            ScheduleId = scheduleId,
            TenantId = TestTenantIds.DefaultTenantId,
            DefinitionId = definitionId,
            RunAsPrincipalId = jobKey is null ? runAsPrincipalId ?? Guid.NewGuid() : null,
            CreatedByPrincipalId = Guid.NewGuid(),
            JobKey = jobKey,
            Name = name,
            CronExpression = "0 3 * * *",
            TimeZone = "UTC",
            OverlapPolicy = "skip",
            Enabled = enabled,
            NextFireAt = now.AddHours(1),
            CreatedAt = now,
            UpdatedAt = now,
            DeletedAt = deleted ? now : null
        });
        await ctx.SaveChangesAsync();
        return scheduleId;
    }
}
