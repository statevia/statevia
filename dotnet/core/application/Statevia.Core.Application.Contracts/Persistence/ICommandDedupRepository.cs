namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary><c>command_dedup</c>（冪等キーによる Command の重複排除）の永続化。</summary>
public interface ICommandDedupRepository
{
    /// <summary>有効期限内の冪等キーの記録を合成キーで探す。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="dedupKey">冪等キーの合成キー（<c>command_dedup.dedup_key</c>）。</param>
    /// <param name="utcNow">判定に使う現在時刻（UTC）。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>有効な記録。無ければ <see langword="null"/>。</returns>
    Task<CommandDedupRow?> FindValidAsync(ICoreUnitOfWork uow, string dedupKey, DateTime utcNow, CancellationToken ct);

    /// <summary>同じテナント・エンドポイント・冪等キーで、本文ハッシュが違う（または無い）有効な記録を探す。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="tenantKey">テナントキー。</param>
    /// <param name="endpoint">HTTP メソッドとパス。</param>
    /// <param name="idempotencyKey">冪等キー（<c>X-Idempotency-Key</c> の値）。</param>
    /// <param name="requestHash">リクエスト本文のハッシュ。</param>
    /// <param name="utcNow">判定に使う現在時刻（UTC）。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>本文ハッシュが食い違う有効な記録。無ければ <see langword="null"/>。</returns>
    Task<CommandDedupRow?> FindValidConflictingRequestHashAsync(
        ICoreUnitOfWork uow,
        string tenantKey,
        string endpoint,
        string idempotencyKey,
        string requestHash,
        DateTime utcNow,
        CancellationToken ct);

    /// <summary>冪等キーの記録をユニットオブワークに追加する。SaveChanges は呼び出し側。</summary>
    /// <remarks>同じキーの期限切れの記録（<c>ExpiresAt</c> が新しい記録の <c>CreatedAt</c> 以前）は、同じトランザクションで消してから追加する。保持時間を過ぎたキーを使い直せるようにするため。</remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="row">保存する冪等キーの記録。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>追加が終わると完了するタスク。</returns>
    Task SaveAsync(ICoreUnitOfWork uow, CommandDedupRow row, CancellationToken ct);

    /// <summary>期限切れの冪等キーの記録（<c>ExpiresAt</c> が <paramref name="utcNow"/> 以前）を、期限の古い順に <paramref name="limit"/> 件まで消す。</summary>
    /// <remarks>
    /// <para>有効な記録は消さない。全テナントの記録が対象で、保持時間を過ぎた記録を定期的に消すために使う。</para>
    /// <para>複数のプロセスが同時に呼んでもよい。ほかのトランザクションがロック中の記録は、待たずに飛ばす（<c>FOR UPDATE SKIP LOCKED</c>。PostgreSQL 専用）。</para>
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。削除はそのコミットで確定する。</param>
    /// <param name="utcNow">判定に使う現在時刻（UTC）。</param>
    /// <param name="limit">1 回に消す件数の上限（1 以上）。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>消した件数。<paramref name="limit"/> と同じなら、まだ残っている可能性がある。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> が 1 未満。</exception>
    Task<int> DeleteExpiredAsync(ICoreUnitOfWork uow, DateTime utcNow, int limit, CancellationToken ct);
}
