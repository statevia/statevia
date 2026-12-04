using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Core.Application.Services;
using Statevia.Service.Api.Tests.Infrastructure;
using System.Text.Json;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>定期実行の手動実行が、求めた人を監査記録（<c>schedule.run_requested</c>）に枠結果と同じトランザクションで残すこと。</summary>
public sealed partial class ExecutionScheduleDispatchServiceTests
{
    /// <summary>
    /// 手動実行は、テナント文脈を run-as に差し替える前の呼び出し元を Actor にして schedule.run_requested を残す。
    /// 枠結果の ID を payload に、渡した Project ID を記録の Project ID に残す。
    /// </summary>
    [Fact]
    public async Task RunManuallyAsync_WritesRunRequestedWithCallerActor()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var runAs = Guid.NewGuid();
        var caller = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var scheduleId = await SeedDueScheduleAsync(db, runAs);
        var sut = CreateCallerAuditedSut(db, runAs, caller);

        // Act
        await sut.RunManuallyAsync(scheduleId, "once", projectId, CancellationToken.None);

        // Assert
        var record = Assert.Single(await AuditRecordTestDatabase.ReadAllAsync(db));
        Assert.Equal(AuditOperations.ScheduleRunRequested, record.Operation);
        Assert.Equal(AuditTargetKinds.Schedule, record.TargetKind);
        Assert.Equal(scheduleId.ToString("D"), record.TargetId);
        Assert.Equal(projectId, record.ProjectId);
        Assert.Equal(TestTenantIds.DefaultTenantId, record.TenantId);
        Assert.Equal(AuditActorKinds.User, record.ActorKind);
        Assert.Equal(caller.ToString("D"), record.ActorId);
        Assert.Equal("trace-manual-run", record.CorrelationId);
        await using var verify = db.Factory.CreateDbContext();
        var runId = verify.ExecutionScheduleRuns.Single().ScheduleRunId;
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        Assert.Equal(runId, payload.RootElement.GetProperty("scheduleRunId").GetGuid());
    }

    /// <summary>無効なスケジュールの手動実行は検証で弾き、監査記録を残さない。</summary>
    [Fact]
    public async Task RunManuallyAsync_WritesNoAuditRecord_WhenScheduleDisabled()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var runAs = Guid.NewGuid();
        var scheduleId = await SeedDueScheduleAsync(db, runAs, enabled: false);
        var sut = CreateCallerAuditedSut(db, runAs, Guid.NewGuid());

        // Act
        var act = () => sut.RunManuallyAsync(scheduleId, "once", Guid.NewGuid(), CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<ApiValidationException>(act);
        Assert.Empty(await AuditRecordTestDatabase.ReadAllAsync(db));
    }

    /// <summary>監査記録の INSERT が失敗すると、手動実行の枠結果も残らず、Start もしない。</summary>
    [Fact]
    public async Task RunManuallyAsync_RollsBack_WhenAuditInsertFails()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var runAs = Guid.NewGuid();
        var scheduleId = await SeedDueScheduleAsync(db, runAs);
        var executions = new FakeExecutionService(db.TenantAccessor);
        var sut = CreateSut(db, runAs, executions);
        AuditRecordTestDatabase.RejectInserts(db);

        // Act
        var act = () => sut.RunManuallyAsync(scheduleId, "once", Guid.NewGuid(), CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<DbUpdateException>(act);
        Assert.Equal(0, executions.StartCount);
        await using var verify = db.Factory.CreateDbContext();
        Assert.False(await verify.ExecutionScheduleRuns.IgnoreQueryFilters().AnyAsync());
    }

    /// <summary>呼び出し元を User として解決する本物の <see cref="AuditContext"/> で組み立てる。</summary>
    private static ExecutionScheduleDispatchService CreateCallerAuditedSut(SqliteTestDatabase db, Guid runAs, Guid caller)
    {
        db.TenantAccessor.Set(TestTenantIds.DefaultContext with { PrincipalId = caller });
        var auditContext = new AuditContext(
            db.TenantAccessor,
            new FixedUserPrincipalDataAccess(caller, TestTenantIds.DefaultTenantId),
            new FixedCorrelationIdAccessor("trace-manual-run"));
        return CreateSut(db, runAs, new FakeExecutionService(db.TenantAccessor), auditContext: auditContext);
    }

    private sealed class FixedCorrelationIdAccessor(string correlationId) : ICorrelationIdAccessor
    {
        public string GetCorrelationId() => correlationId;
    }
}
