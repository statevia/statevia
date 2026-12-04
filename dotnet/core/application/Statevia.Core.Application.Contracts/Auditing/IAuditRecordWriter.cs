using Statevia.Core.Application.Contracts.Persistence;

namespace Statevia.Core.Application.Contracts.Auditing;

/// <summary>管理操作の監査記録を、呼び出し元のトランザクションに載せて書く。</summary>
/// <remarks>
/// 記録は書き込み単位の変更として追加するだけで、保存とコミットは呼び出し元の
/// <see cref="ICoreUnitOfWork.SaveChangesAsync"/> / <see cref="ICoreUnitOfWork.CommitAsync"/> で業務の変更と一緒に行う。
/// 監査記録が書けなければ業務の変更も残らない（安全側）。同期の hash 計算や外部送信はしない。
/// </remarks>
public interface IAuditRecordWriter
{
    /// <summary>監査記録を書き込み単位の変更に追加する。</summary>
    /// <param name="uow">業務の変更と同じ書き込み単位。</param>
    /// <param name="record">書く監査記録。</param>
    void Append(ICoreUnitOfWork uow, AuditRecord record);
}
