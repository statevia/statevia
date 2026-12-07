using Statevia.Core.Application.Contracts.Auditing;

namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary><c>schedules</c> / <c>schedule_runs</c> の永続化。</summary>
/// <remarks>
/// Dispatcher の due claim は QueryFilter を外し全テナントを見る。
/// CRUD は呼び出し側テナント文脈に従う。
/// </remarks>
public interface IExecutionScheduleRepository
{
    /// <summary>テナントから見える未削除スケジュールを 1 件取得する。システムスケジュールは不在と同じ。</summary>
    /// <param name="scheduleId">スケジュール ID。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>スケジュール。無いか、削除済みかシステムスケジュールなら <see langword="null"/>。</returns>
    Task<ExecutionScheduleRow?> GetByIdAsync(Guid scheduleId, CancellationToken cancellationToken);

    /// <summary>呼び出し元が閲覧できる未削除スケジュールを一覧する。システムスケジュールは含めない。</summary>
    /// <remarks>
    /// 定義の Project で reader 以上のメンバーであり、かつ実行リソース許可の範囲に入るスケジュールだけを返す。
    /// 定義が論理削除されていても、その所属 Project で判定する（実行一覧と同じ）。
    /// </remarks>
    /// <param name="tenantId">呼び出しテナント。</param>
    /// <param name="principalId">呼び出し元 Principal。</param>
    /// <param name="cancellationToken">キャンセル。</param>
    /// <returns>名前順のスケジュール。</returns>
    Task<IReadOnlyList<ExecutionScheduleRow>> ListVisibleAsync(
        Guid tenantId,
        Guid principalId,
        CancellationToken cancellationToken);

    /// <summary>未削除のシステムスケジュールがあるか。テナントフィルタは使わない。</summary>
    /// <param name="tenantId">対象テナント。</param>
    /// <param name="jobKey">ジョブ識別子。</param>
    /// <param name="cancellationToken">キャンセル。</param>
    /// <returns>あれば <see langword="true"/>。</returns>
    Task<bool> SystemJobExistsAsync(Guid tenantId, string jobKey, CancellationToken cancellationToken);

    /// <summary>テナント内の未削除スケジュールを名前で取得する。</summary>
    /// <param name="tenantId">テナントの内部 ID（<c>tenants.tenant_id</c>）。</param>
    /// <param name="name">スケジュール名。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>スケジュール。無ければ <see langword="null"/>。</returns>
    Task<ExecutionScheduleRow?> GetByNameAsync(Guid tenantId, string name, CancellationToken cancellationToken);

    /// <summary>テナント内の、削除していない定期実行の件数を返す。システムの定期実行は数えない。</summary>
    /// <remarks>
    /// 定期実行の作成が、テナント上限（ソフトリミット）の <c>tenant.schedules</c> と比べるために呼ぶ。
    /// 無効にした定期実行は数える。論理削除したもの、システムの定期実行（<c>job_key</c> があるもの）、
    /// ほかのテナントのものは数えない。定義の Project の所属では絞らない。
    /// </remarks>
    /// <param name="tenantId">テナントの内部 ID（<c>tenants.tenant_id</c>）。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>削除していない定期実行の件数。</returns>
    Task<int> CountTenantSchedulesAsync(Guid tenantId, CancellationToken cancellationToken);

    /// <summary>スケジュールを追加し、同じ保存で管理操作の監査記録を書く。</summary>
    /// <param name="row">追加するスケジュール。</param>
    /// <param name="auditRecord">
    /// 作成の監査記録。書き込みに失敗するとスケジュールも残らない。起動時のシステムスケジュールの補完は
    /// 管理操作ではないので <see langword="null"/> を渡す。
    /// </param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>追加が終わると完了するタスク。</returns>
    Task AddAsync(ExecutionScheduleRow row, AuditRecord? auditRecord, CancellationToken cancellationToken);

    /// <summary>既存のスケジュールを保存し、同じ保存で管理操作の監査記録を書く。</summary>
    /// <param name="row">保存するスケジュール。</param>
    /// <param name="auditRecord">更新か削除の監査記録。書き込みに失敗するとスケジュールの変更も残らない。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>保存が終わると完了するタスク。</returns>
    Task UpdateAsync(ExecutionScheduleRow row, AuditRecord auditRecord, CancellationToken cancellationToken);

    /// <summary>枠結果を追加する。同一枠の二重 INSERT は一意制約で失敗する。</summary>
    /// <param name="row">追加する枠結果。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>追加が終わると完了するタスク。</returns>
    Task AddRunAsync(ExecutionScheduleRunRow row, CancellationToken cancellationToken);

    /// <summary>枠結果を UoW に追加する。SaveChanges は呼び出し側。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="row">追加する枠結果。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>追加が終わると完了するタスク。</returns>
    Task AddRunAsync(ICoreUnitOfWork uow, ExecutionScheduleRunRow row, CancellationToken cancellationToken);

    /// <summary>同一スケジュール由来の非終端実行があるか。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="scheduleId">スケジュール ID。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>あれば <see langword="true"/>。</returns>
    Task<bool> HasNonTerminalStartedRunAsync(
        ICoreUnitOfWork uow,
        Guid scheduleId,
        CancellationToken cancellationToken);

    /// <summary><c>next_fire_at</c> を進める。ExecuteUpdate のため即時反映する。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="scheduleId">スケジュール ID。</param>
    /// <param name="nextFireAtUtc">次の発火時刻（UTC）。</param>
    /// <param name="updatedAtUtc">更新日時として書く時刻（UTC）。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>更新が終わると完了するタスク。</returns>
    Task AdvanceNextFireAtAsync(
        ICoreUnitOfWork uow,
        Guid scheduleId,
        DateTime nextFireAtUtc,
        DateTime updatedAtUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// due かつ enabled の行を排他取得する（PostgreSQL は <c>FOR UPDATE SKIP LOCKED</c>）。
    /// </summary>
    /// <param name="uow">開始済みトランザクションを持つ UoW。コミットは呼び出し側。</param>
    /// <param name="utcNow">現在 UTC。</param>
    /// <param name="limit">最大件数。</param>
    /// <param name="cancellationToken">キャンセル。</param>
    /// <returns>ロックした due 行。</returns>
    Task<IReadOnlyList<ExecutionScheduleRow>> ClaimDueAsync(
        ICoreUnitOfWork uow,
        DateTime utcNow,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>
    /// 待機が無く、投影が <paramref name="updatedAtOrBefore"/> 以前の Running 件数。
    /// </summary>
    /// <param name="uow">読み取りに使う UoW。</param>
    /// <param name="tenantId">点検中スケジュールのテナント。他テナントは数えない。</param>
    /// <param name="updatedAtOrBefore">この時刻以前の <c>updated_at</c> を停滞とする。</param>
    /// <param name="cancellationToken">キャンセル。</param>
    /// <returns>該当する Execution の件数。</returns>
    Task<int> CountStuckExecutionsAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        DateTime updatedAtOrBefore,
        CancellationToken cancellationToken);

    /// <summary>テナントスケジュールの failed run で、<paramref name="createdAfter"/> より後の件数。</summary>
    /// <param name="uow">読み取りに使う UoW。</param>
    /// <param name="tenantId">点検中スケジュールのテナント。</param>
    /// <param name="createdAfter">この時刻より後の <c>created_at</c>。</param>
    /// <param name="cancellationToken">キャンセル。</param>
    /// <returns>該当する run の件数。</returns>
    Task<int> CountFailedTenantScheduleRunsAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        DateTime createdAfter,
        CancellationToken cancellationToken);

    /// <summary>当該システムスケジュールの直近 <c>completed</c> の <c>scheduled_fire_at</c>。無ければ null。</summary>
    /// <param name="uow">読み取りに使う UoW。</param>
    /// <param name="scheduleId">点検中のシステムスケジュール。</param>
    /// <param name="tenantId">点検中スケジュールのテナント。</param>
    /// <param name="cancellationToken">キャンセル。</param>
    /// <returns>直近の発火予定時刻。無ければ <see langword="null"/>。</returns>
    Task<DateTime?> FindLatestCompletedFireAtAsync(
        ICoreUnitOfWork uow,
        Guid scheduleId,
        Guid tenantId,
        CancellationToken cancellationToken);
}
