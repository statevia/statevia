using Statevia.Core.Application.Contracts.Auditing;

namespace Statevia.Infrastructure.Persistence.Repositories;

/// <summary><see cref="IAuditRecordWriter"/> の EF Core 実装。<c>audit_records</c> に監査記録を追加する。</summary>
/// <remarks>
/// 追加するだけで保存しない。保存とコミットは呼び出し元が業務の変更と一緒に行う。
/// <see cref="ICoreUnitOfWork"/> を使わず DbContext に直接保存するサービス（Service.Api の管理系）は、
/// <see cref="Append(CoreDbContext, AuditRecord)"/> で同じ DbContext に載せる。
/// </remarks>
/// <param name="ids">監査記録の ID を採番するジェネレーター。</param>
internal sealed class AuditRecordWriter(IIdGenerator ids) : IAuditRecordWriter
{
    /// <summary>今の監査記録の形の版。</summary>
    private const int CurrentSchemaVersion = 1;

    /// <inheritdoc />
    public void Append(ICoreUnitOfWork uow, AuditRecord record)
    {
        ArgumentNullException.ThrowIfNull(uow);
        Append(uow.GetDb(), record);
    }

    /// <summary>監査記録を DbContext の変更に追加する。</summary>
    /// <param name="db">業務の変更と同じ DbContext。</param>
    /// <param name="record">書く監査記録。</param>
    internal void Append(CoreDbContext db, AuditRecord record)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(record);

        db.AuditRecords.Add(new AuditRecordRow
        {
            AuditRecordId = ids.NewSequentialGuid(),
            TenantId = record.TenantId,
            OccurredAt = DateTime.UtcNow,
            ActorKind = record.Actor.Kind,
            ActorId = record.Actor.Id,
            CorrelationId = record.CorrelationId,
            Operation = record.Operation,
            TargetKind = record.TargetKind,
            TargetId = record.TargetId,
            ProjectId = record.ProjectId,
            PayloadJson = record.PayloadJson,
            SchemaVersion = CurrentSchemaVersion
        });
    }
}
