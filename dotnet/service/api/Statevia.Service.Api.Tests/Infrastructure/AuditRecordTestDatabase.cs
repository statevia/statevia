using Microsoft.EntityFrameworkCore;
using Statevia.Infrastructure.Persistence;

namespace Statevia.Service.Api.Tests.Infrastructure;

/// <summary>監査記録（<c>audit_records</c>）を読むか、INSERT を失敗させるテスト用の操作。</summary>
internal static class AuditRecordTestDatabase
{
    /// <summary>監査記録を書いた順に読む。</summary>
    public static Task<List<AuditRecordRow>> ReadAllAsync(SqliteTestDatabase database) =>
        ReadAllAsync(database.Factory);

    /// <summary>監査記録を書いた順に読む（EF InMemory でも使えるよう、連番が同じなら時刻で並べる）。</summary>
    public static async Task<List<AuditRecordRow>> ReadAllAsync(IDbContextFactory<CoreDbContext> factory)
    {
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.AuditRecords.AsNoTracking().ToListAsync();
        return rows.OrderBy(r => r.Seq).ThenBy(r => r.OccurredAt).ToList();
    }

    /// <summary>指定の操作の監査記録のうち、最後に書いたものを読む。</summary>
    public static Task<AuditRecordRow> ReadLatestAsync(SqliteTestDatabase database, string operation) =>
        ReadLatestAsync(database.Factory, operation);

    /// <summary>指定の操作の監査記録のうち、最後に書いたものを読む。</summary>
    public static async Task<AuditRecordRow> ReadLatestAsync(IDbContextFactory<CoreDbContext> factory, string operation) =>
        (await ReadAllAsync(factory)).Last(r => r.Operation == operation);

    /// <summary>
    /// <see cref="FixedAuditContext"/> の既定値（既定テナント・<see cref="FixedAuditContext.DefaultOrigin"/> の Actor と相関 ID）で
    /// 書いた記録であることを確かめる。
    /// </summary>
    public static void AssertDefaultOrigin(AuditRecordRow record)
    {
        Assert.Equal(TestTenantIds.DefaultTenantId, record.TenantId);
        Assert.Equal(FixedAuditContext.DefaultOrigin.Actor.Kind, record.ActorKind);
        Assert.Equal(FixedAuditContext.DefaultOrigin.Actor.Id, record.ActorId);
        Assert.Equal(FixedAuditContext.DefaultOrigin.CorrelationId, record.CorrelationId);
    }

    /// <summary>以降の監査記録の INSERT を DB で失敗させる（業務の変更が一緒にロールバックされることを確かめる）。</summary>
    public static void RejectInserts(SqliteTestDatabase database)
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
}
