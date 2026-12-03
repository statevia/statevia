using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Service.Api.Tests.Infrastructure;
using System.Text.Json;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>定期実行の作成・更新・削除が、監査記録（<c>audit_records</c>）を同じ保存で残すこと。</summary>
public sealed partial class ExecutionScheduleServiceTests
{
    private const string AuditInputMarker = "input-value-4b2e";

    /// <summary>作成は schedule.created を残し、開始 input の本体を残さない。</summary>
    [Fact]
    public async Task CreateAsync_WritesAuditRecordWithoutInput()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var definitionId = Guid.NewGuid();
        var runAs = Guid.NewGuid();
        var projectId = await SeedDefinitionAsync(db, definitionId, executorMembers: [runAs]);
        var sut = CreateSut(db, Guid.NewGuid(), runAs);
        var request = NewCreateRequest(definitionId, runAs);
        request.Input = JsonDocument.Parse($$"""{"secret":"{{AuditInputMarker}}"}""").RootElement.Clone();

        // Act
        var created = await sut.CreateAsync(request, CancellationToken.None);

        // Assert
        var record = Assert.Single(await AuditRecordTestDatabase.ReadAllAsync(db));
        Assert.Equal(AuditOperations.ScheduleCreated, record.Operation);
        Assert.Equal(AuditTargetKinds.Schedule, record.TargetKind);
        Assert.Equal(created.ScheduleId.ToString("D"), record.TargetId);
        Assert.Equal(projectId, record.ProjectId);
        AuditRecordTestDatabase.AssertDefaultOrigin(record);
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        Assert.Equal("nightly-job", payload.RootElement.GetProperty("name").GetString());
        Assert.Equal(runAs, payload.RootElement.GetProperty("runAsPrincipalId").GetGuid());
        Assert.DoesNotContain(AuditInputMarker, record.PayloadJson, StringComparison.Ordinal);
        Assert.False(payload.RootElement.TryGetProperty("input", out _));
    }

    /// <summary>更新は schedule.updated に変わった項目の前後を残し、開始 input は名前だけを残す。</summary>
    [Fact]
    public async Task UpdateAsync_WritesChangesAndInputFieldNameOnly()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var definitionId = Guid.NewGuid();
        var runAs = Guid.NewGuid();
        await SeedDefinitionAsync(db, definitionId, executorMembers: [runAs]);
        var sut = CreateSut(db, Guid.NewGuid(), runAs);
        var created = await sut.CreateAsync(NewCreateRequest(definitionId, runAs), CancellationToken.None);

        // Act
        await sut.UpdateAsync(
            created.ScheduleId,
            new UpdateExecutionScheduleRequest
            {
                CronExpression = "0 4 * * *",
                Input = JsonDocument.Parse($$"""{"secret":"{{AuditInputMarker}}"}""").RootElement.Clone()
            },
            CancellationToken.None);

        // Assert
        var record = await AuditRecordTestDatabase.ReadLatestAsync(db, AuditOperations.ScheduleUpdated);
        using var payload = JsonDocument.Parse(record.PayloadJson!);
        var changes = payload.RootElement.GetProperty("changes");
        Assert.Equal("0 3 * * *", changes.GetProperty("cronExpression").GetProperty("before").GetString());
        Assert.Equal("0 4 * * *", changes.GetProperty("cronExpression").GetProperty("after").GetString());
        Assert.False(changes.TryGetProperty("name", out _));
        Assert.Equal(["input"], payload.RootElement.GetProperty("changedFields").EnumerateArray().Select(e => e.GetString()));
        Assert.DoesNotContain(AuditInputMarker, record.PayloadJson, StringComparison.Ordinal);
    }

    /// <summary>削除は schedule.deleted を残す。</summary>
    [Fact]
    public async Task DeleteAsync_WritesAuditRecord()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var definitionId = Guid.NewGuid();
        var runAs = Guid.NewGuid();
        await SeedDefinitionAsync(db, definitionId, executorMembers: [runAs]);
        var sut = CreateSut(db, Guid.NewGuid(), runAs);
        var created = await sut.CreateAsync(NewCreateRequest(definitionId, runAs), CancellationToken.None);

        // Act
        await sut.DeleteAsync(created.ScheduleId, CancellationToken.None);

        // Assert
        var record = await AuditRecordTestDatabase.ReadLatestAsync(db, AuditOperations.ScheduleDeleted);
        Assert.Equal(created.ScheduleId.ToString("D"), record.TargetId);
    }

    /// <summary>監査記録の INSERT が失敗すると、スケジュールも残らない。</summary>
    [Fact]
    public async Task CreateAsync_RollsBack_WhenAuditInsertFails()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var definitionId = Guid.NewGuid();
        var runAs = Guid.NewGuid();
        await SeedDefinitionAsync(db, definitionId, executorMembers: [runAs]);
        var sut = CreateSut(db, Guid.NewGuid(), runAs);
        AuditRecordTestDatabase.RejectInserts(db);

        // Act
        var act = () => sut.CreateAsync(NewCreateRequest(definitionId, runAs), CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<DbUpdateException>(act);
        await using var verify = db.Factory.CreateDbContext();
        Assert.False(await verify.ExecutionSchedules.IgnoreQueryFilters().AnyAsync(row => row.JobKey == null));
    }

    /// <summary>検証で弾いた作成（名前の重複）は、監査記録を増やさない。</summary>
    [Fact]
    public async Task CreateAsync_WritesNoAuditRecord_WhenValidationFails()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var definitionId = Guid.NewGuid();
        var runAs = Guid.NewGuid();
        await SeedDefinitionAsync(db, definitionId, executorMembers: [runAs]);
        var sut = CreateSut(db, Guid.NewGuid(), runAs);
        await sut.CreateAsync(NewCreateRequest(definitionId, runAs), CancellationToken.None);
        var before = (await AuditRecordTestDatabase.ReadAllAsync(db)).Count;

        // Act
        var act = () => sut.CreateAsync(NewCreateRequest(definitionId, runAs), CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<ApiValidationException>(act);
        Assert.Equal(before, (await AuditRecordTestDatabase.ReadAllAsync(db)).Count);
    }
}
