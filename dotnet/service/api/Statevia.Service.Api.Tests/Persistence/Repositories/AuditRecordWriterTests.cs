using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Infrastructure.Persistence;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Tests.Infrastructure;
using System.Data;

namespace Statevia.Service.Api.Tests.Persistence.Repositories;

/// <summary><see cref="AuditRecordWriter"/> が監査記録を業務の変更と同じ書き込み単位に載せること。</summary>
public sealed class AuditRecordWriterTests
{
    private static AuditRecord CreateRecord(Guid tenantId, string operation = "api_key.issued") =>
        new(
            tenantId,
            AuditActor.ForUser(Guid.Parse("11111111-1111-1111-1111-111111111111")),
            CorrelationId: "trace-1",
            Operation: operation,
            TargetKind: "api_key",
            TargetId: "22222222-2222-2222-2222-222222222222",
            ProjectId: null,
            PayloadJson: """{"fields":["name"]}""");

    /// <summary>保存すると、渡した項目と版 1 の監査記録が 1 件残る。</summary>
    [Fact]
    public async Task Append_PersistsRecord_WhenSaved()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(database.Factory);
        var writer = new AuditRecordWriter(new DefaultIdGenerator());
        var record = CreateRecord(TestTenantIds.DefaultTenantId);

        // Act
        await using (var uow = await uowFactory.CreateAsync())
        {
            writer.Append(uow, record);
            await uow.SaveChangesAsync(CancellationToken.None);
        }

        // Assert
        await using var db = new CoreDbContext(database.Options);
        var row = Assert.Single(await db.AuditRecords.AsNoTracking().ToListAsync());
        Assert.Equal(TestTenantIds.DefaultTenantId, row.TenantId);
        Assert.Equal(AuditActorKinds.User, row.ActorKind);
        Assert.Equal("11111111-1111-1111-1111-111111111111", row.ActorId);
        Assert.Equal("trace-1", row.CorrelationId);
        Assert.Equal("api_key.issued", row.Operation);
        Assert.Equal("api_key", row.TargetKind);
        Assert.Equal("22222222-2222-2222-2222-222222222222", row.TargetId);
        Assert.Null(row.ProjectId);
        Assert.Equal("""{"fields":["name"]}""", row.PayloadJson);
        Assert.Equal(1, row.SchemaVersion);
        Assert.NotEqual(Guid.Empty, row.AuditRecordId);
    }

    /// <summary>続けて書くと、連番は書いた順に増える。</summary>
    [Fact]
    public async Task Append_AssignsIncreasingSeq_InWriteOrder()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(database.Factory);
        var writer = new AuditRecordWriter(new DefaultIdGenerator());

        // Act
        await using (var uow = await uowFactory.CreateAsync())
        {
            writer.Append(uow, CreateRecord(TestTenantIds.DefaultTenantId, "first"));
            await uow.SaveChangesAsync(CancellationToken.None);
            writer.Append(uow, CreateRecord(TestTenantIds.DefaultTenantId, "second"));
            await uow.SaveChangesAsync(CancellationToken.None);
        }

        // Assert
        await using var db = new CoreDbContext(database.Options);
        var operations = await db.AuditRecords.AsNoTracking()
            .OrderBy(r => r.Seq)
            .Select(r => r.Operation)
            .ToListAsync();
        Assert.Equal(["first", "second"], operations);
    }

    /// <summary>トランザクションをロールバックすると、業務の変更と一緒に監査記録も残らない。</summary>
    [Fact]
    public async Task Append_LeavesNoRecord_WhenTransactionRolledBack()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(database.Factory);
        var writer = new AuditRecordWriter(new DefaultIdGenerator());

        // Act
        await using (var uow = await uowFactory.CreateAsync())
        {
            await uow.BeginTransactionAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
            writer.Append(uow, CreateRecord(TestTenantIds.DefaultTenantId));
            await uow.SaveChangesAsync(CancellationToken.None);
            await uow.RollbackAsync(CancellationToken.None);
        }

        // Assert
        await using var db = new CoreDbContext(database.Options);
        Assert.Empty(await db.AuditRecords.AsNoTracking().ToListAsync());
    }

    /// <summary>テナントの絞り込みが有効なとき、別テナントの監査記録は読めない。</summary>
    [Fact]
    public async Task AuditRecords_ReturnsOnlyCurrentTenant_WhenQueryFilterEnabled()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(database.Factory);
        var writer = new AuditRecordWriter(new DefaultIdGenerator());
        await using (var uow = await uowFactory.CreateAsync())
        {
            writer.Append(uow, CreateRecord(TestTenantIds.DefaultTenantId, "default-tenant"));
            writer.Append(uow, CreateRecord(TestTenantIds.T1TenantId, "t1-tenant"));
            await uow.SaveChangesAsync(CancellationToken.None);
        }

        database.TenantAccessor.Set(TestTenantIds.DefaultContext);

        // Act
        await using var db = new CoreDbContext(
            database.Options,
            database.TenantAccessor,
            EnabledTenantQueryFilterOptions.Instance);
        var operations = await db.AuditRecords.AsNoTracking().Select(r => r.Operation).ToListAsync();

        // Assert
        Assert.Equal(["default-tenant"], operations);
    }
}
