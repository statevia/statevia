using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>
/// 管理操作の監査記録（<c>audit_records</c>）が PostgreSQL で append-only であること。
/// </summary>
/// <remarks>
/// マイグレーションを当てた DB で、DI から取った書き手で 1 件書き、
/// その後の UPDATE / DELETE / TRUNCATE がトリガーで拒否されることを確かめる。
/// </remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class AuditRecordsAppendOnlyScenarioTests : ScenarioTestBase
{
    /// <summary>テストクラスを初期化する。</summary>
    public AuditRecordsAppendOnlyScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }

    /// <summary>書いた監査記録は、連番が振られて読める。</summary>
    [SkippableFact]
    public async Task Append_PersistsRecordWithSeq()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var operation = $"scenario.append.{Guid.NewGuid():N}";

        // Act
        await AppendRecordAsync(operation);

        // Assert
        await using var db = await CreateDbAsync();
        var row = await db.AuditRecords.IgnoreQueryFilters().SingleAsync(r => r.Operation == operation);
        Assert.True(row.Seq > 0);
    }

    /// <summary>監査記録の UPDATE はトリガーで拒否される。</summary>
    [SkippableFact]
    public async Task Update_IsRejected()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var operation = $"scenario.update.{Guid.NewGuid():N}";
        await AppendRecordAsync(operation);
        await using var db = await CreateDbAsync();

        // Act
        var exception = await Assert.ThrowsAsync<PostgresException>(() =>
            db.AuditRecords.IgnoreQueryFilters()
                .Where(r => r.Operation == operation)
                .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.TargetKind, "tampered")));

        // Assert
        Assert.Contains("append-only", exception.MessageText, StringComparison.Ordinal);
    }

    /// <summary>監査記録の DELETE はトリガーで拒否される。</summary>
    [SkippableFact]
    public async Task Delete_IsRejected()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var operation = $"scenario.delete.{Guid.NewGuid():N}";
        await AppendRecordAsync(operation);
        await using var db = await CreateDbAsync();

        // Act
        var exception = await Assert.ThrowsAsync<PostgresException>(() =>
            db.AuditRecords.IgnoreQueryFilters()
                .Where(r => r.Operation == operation)
                .ExecuteDeleteAsync());

        // Assert
        Assert.Contains("append-only", exception.MessageText, StringComparison.Ordinal);
    }

    /// <summary>監査記録の TRUNCATE はトリガーで拒否される。</summary>
    [SkippableFact]
    public async Task Truncate_IsRejected()
    {
        // Arrange
        SkipIfDockerUnavailable();
        await AppendRecordAsync($"scenario.truncate.{Guid.NewGuid():N}");
        await using var db = await CreateDbAsync();

        // Act
        var exception = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlRawAsync("TRUNCATE audit_records"));

        // Assert
        Assert.Contains("append-only", exception.MessageText, StringComparison.Ordinal);
    }

    private async Task<CoreDbContext> CreateDbAsync()
    {
        using var scope = Fixture.Factory!.Services.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<CoreDbContext>>();
        return await dbFactory.CreateDbContextAsync();
    }

    private async Task AppendRecordAsync(string operation)
    {
        Guid tenantId;
        await using (var db = await CreateDbAsync())
        {
            tenantId = await db.Tenants.IgnoreQueryFilters()
                .Where(t => t.TenantKey == "default")
                .Select(t => t.TenantId)
                .SingleAsync();
        }

        using var scope = Fixture.Factory!.Services.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<IAuditRecordWriter>();
        var uowFactory = scope.ServiceProvider.GetRequiredService<ICoreUnitOfWorkFactory>();
        await using var uow = await uowFactory.CreateAsync();
        writer.Append(
            uow,
            new AuditRecord(
                tenantId,
                AuditActor.System,
                CorrelationId: null,
                Operation: operation,
                TargetKind: "scenario",
                TargetId: null,
                ProjectId: null,
                PayloadJson: null));
        await uow.SaveChangesAsync(CancellationToken.None);
    }
}
