using Microsoft.EntityFrameworkCore;

namespace Statevia.Infrastructure.Persistence.Repositories;

/// <summary>
/// PostgreSQL 上の実行チェックポイント文書ストア実装。
/// </summary>
/// <remarks>
/// 物理テーブルは <c>execution_runtime_checkpoints</c>。
/// 所有の獲得・lease の延長・Checkpoint の保存・所有の解除は、世代（<c>owner_generation</c>）か所有の条件を
/// WHERE に入れた 1 文の UPDATE（獲得の初回は INSERT … ON CONFLICT DO NOTHING）で行い、影響行数で成否を決める（fencing）。
/// 読み取りと保存の間に他の Worker や回復が世代を上げても、古い世代の書き込みは 0 行になる。
/// これらの文は SaveChanges を待たずに、参加中のトランザクションの中ですぐ実行される。
/// 保存の連番（<c>checkpoint_seq</c>）は、中身を書く文（<see cref="UpsertAsync"/>・<see cref="TryUpsertRuntimeWithGenerationAsync"/>）だけが同じ文の中で 1 増やす。
/// 所有の獲得・lease の延長・所有の解除では変えない。
/// </remarks>
internal sealed class PostgresExecutionCheckpointStore : IExecutionCheckpointStore
{
    /// <summary>文書を作って初めて獲得したときの所有の世代。</summary>
    private const long InitialOwnerGeneration = 1;

    /// <summary>所有の種の行の保存の連番。中身（<c>{}</c>）はまだ保存していないので 0 にする。</summary>
    private const long InitialCheckpointSeq = 0;

    /// <inheritdoc />
    /// <remarks>
    /// 行があれば、中身と保存の連番の +1 を 1 文の UPDATE で書く（同時の保存でも連番の加算を取りこぼさない）。
    /// 行が無ければ、連番 1 の行を足す（SaveChanges で INSERT される）。
    /// </remarks>
    public async Task UpsertAsync(
        ICoreUnitOfWork uow,
        ExecutionCheckpointDocument document,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        var db = uow.GetDb();
        // runtime JSON のみ更新。所有メタは専用 API（acquire / renew / clear）で更新する。
        var updated = await db.ExecutionCheckpoints
            .Where(x => x.ExecutionId == document.ExecutionId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(x => x.CheckpointJson, document.CheckpointJson)
                    .SetProperty(x => x.SchemaVersion, document.SchemaVersion)
                    .SetProperty(x => x.UpdatedAt, document.UpdatedAt)
                    .SetProperty(x => x.CheckpointSeq, x => x.CheckpointSeq + 1),
                ct)
            .ConfigureAwait(false);
        if (updated == 1)
            return;

        document.CheckpointSeq = 1;
        db.ExecutionCheckpoints.Add(document);
    }

    /// <inheritdoc />
    public Task<ExecutionCheckpointDocument?> GetByExecutionIdAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        CancellationToken ct) =>
        uow.GetDb().ExecutionCheckpoints.AsNoTracking()
            .FirstOrDefaultAsync(x => x.ExecutionId == executionId, ct);

    /// <inheritdoc />
    public async Task DeleteAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        CancellationToken ct)
    {
        var documents = await uow.GetDb().ExecutionCheckpoints
            .Where(x => x.ExecutionId == executionId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (documents.Count == 0)
            return;

        uow.GetDb().ExecutionCheckpoints.RemoveRange(documents);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>文書が無く <paramref name="seed"/> があるときは、<c>INSERT … ON CONFLICT DO NOTHING</c> で世代 1 の行を作る。
    /// 同時に作ろうとした他方は 0 行になり、下の UPDATE へ進む。</para>
    /// <para>EF Core の LINQ では <c>ON CONFLICT DO NOTHING</c> を書けないので、この INSERT だけ生の SQL にしている（値はパラメーター）。
    /// <paramref name="seed"/> から使うのは <c>CheckpointJson</c> と <c>SchemaVersion</c> だけで、更新日時は現在時刻にする。</para>
    /// <para>行があるときは、未所有・同じ Worker・lease 切れを条件にした 1 文の UPDATE で世代を +1 する。
    /// 同時の獲得では後の文が先のコミットを待って条件を評価し直すので（PostgreSQL の READ COMMITTED）、
    /// 他の Worker が先に獲得していれば 0 行になる。世代と保存の連番は同じトランザクションで読み直す（行ロックを持っているので変わらない）。</para>
    /// </remarks>
    public async Task<ExecutionOwnershipAcquisition?> TryAcquireOwnershipAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        string workerId,
        DateTime leaseUntilUtc,
        ExecutionCheckpointDocument? seed,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        var db = uow.GetDb();
        var nowUtc = DateTime.UtcNow;

        if (seed is not null)
        {
            var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    INSERT INTO execution_runtime_checkpoints (
                        execution_id,
                        checkpoint_json,
                        schema_version,
                        updated_at,
                        owner_worker_id,
                        lease_until,
                        owner_generation,
                        checkpoint_seq)
                    VALUES (
                        {executionId},
                        {seed.CheckpointJson},
                        {seed.SchemaVersion},
                        {nowUtc},
                        {workerId},
                        {leaseUntilUtc},
                        {InitialOwnerGeneration},
                        {InitialCheckpointSeq})
                    ON CONFLICT (execution_id) DO NOTHING
                    """,
                    ct)
                .ConfigureAwait(false);
            if (inserted == 1)
                return new ExecutionOwnershipAcquisition(InitialOwnerGeneration, InitialCheckpointSeq);
        }

        var acquired = await db.ExecutionCheckpoints
            .Where(x => x.ExecutionId == executionId
                && (x.OwnerWorkerId == null
                    || x.OwnerWorkerId == workerId
                    || x.LeaseUntil == null
                    || x.LeaseUntil < nowUtc))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(x => x.OwnerWorkerId, workerId)
                    .SetProperty(x => x.LeaseUntil, leaseUntilUtc)
                    .SetProperty(x => x.OwnerGeneration, x => x.OwnerGeneration + 1)
                    .SetProperty(x => x.UpdatedAt, nowUtc),
                ct)
            .ConfigureAwait(false);
        if (acquired == 0)
            return null;

        return await db.ExecutionCheckpoints.AsNoTracking()
            .Where(x => x.ExecutionId == executionId)
            .Select(x => new ExecutionOwnershipAcquisition(x.OwnerGeneration, x.CheckpointSeq))
            .SingleAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>値を変えない UPDATE（<c>updated_at = updated_at</c>）で行ロックを取る。取れなければ、行の有無を読んで分ける。</remarks>
    public async Task<ExecutionOwnershipLockResult> TryLockOwnershipAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long ownerGeneration,
        CancellationToken ct)
    {
        var db = uow.GetDb();
        var locked = await db.ExecutionCheckpoints
            .Where(x => x.ExecutionId == executionId && x.OwnerGeneration == ownerGeneration)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UpdatedAt, x => x.UpdatedAt), ct)
            .ConfigureAwait(false);
        if (locked == 1)
            return ExecutionOwnershipLockResult.Held;

        var exists = await db.ExecutionCheckpoints.AsNoTracking()
            .AnyAsync(x => x.ExecutionId == executionId, ct)
            .ConfigureAwait(false);
        return exists ? ExecutionOwnershipLockResult.OtherGeneration : ExecutionOwnershipLockResult.Missing;
    }

    /// <inheritdoc />
    public async Task<bool> TryRenewOwnershipLeaseAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long ownerGeneration,
        DateTime leaseUntilUtc,
        CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        var updated = await uow.GetDb().ExecutionCheckpoints
            .Where(x => x.ExecutionId == executionId && x.OwnerGeneration == ownerGeneration)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(x => x.LeaseUntil, leaseUntilUtc)
                    .SetProperty(x => x.UpdatedAt, nowUtc),
                ct)
            .ConfigureAwait(false);
        return updated == 1;
    }

    /// <inheritdoc />
    public async Task<bool> TryUpsertRuntimeWithGenerationAsync(
        ICoreUnitOfWork uow,
        ExecutionCheckpointRuntimeUpsert upsert,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(upsert);
        ArgumentException.ThrowIfNullOrWhiteSpace(upsert.CheckpointJson);
        var leaseUntilUtc = upsert.LeaseUntilUtc;
        var updated = await uow.GetDb().ExecutionCheckpoints
            .Where(x => x.ExecutionId == upsert.ExecutionId && x.OwnerGeneration == upsert.OwnerGeneration)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(x => x.CheckpointJson, upsert.CheckpointJson)
                    .SetProperty(x => x.SchemaVersion, upsert.SchemaVersion)
                    .SetProperty(x => x.UpdatedAt, upsert.UpdatedAtUtc)
                    .SetProperty(x => x.LeaseUntil, x => leaseUntilUtc ?? x.LeaseUntil)
                    .SetProperty(x => x.CheckpointSeq, x => x.CheckpointSeq + 1),
                ct)
            .ConfigureAwait(false);
        return updated == 1;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>同じトランザクションで、世代が一致する行を次の順に処理する。先に、実行が終端なら行を消す（終端の実行に所有の種を空の Checkpoint として残さない）。
    /// 消した行が無ければ、実行が終端でないときだけ持ち主と lease を外す。どちらも 0 件なら、もう一度だけ消す文を流す。</para>
    /// <para>最後の 1 回は、消す文が終端でない状態を読んだ直後に、別のトランザクション（同じ持ち主のローカルの Cancel など）が終端をコミットした並びのため。
    /// READ COMMITTED では文ごとにコミット済みの状態を読むので、持ち主を外す文が終端を見て 0 件になり、続く消す文が行を消す。
    /// 終端の状態は戻らない（終端を守る書き込み）ので、終端を見た後に状態が変わることは考えなくてよい。</para>
    /// <para>実行の状態はテナントのクエリフィルタを外して読む。Worker は所有を手放す処理を、テナントの文脈を外した後
    /// （work item の後片付け）に呼ぶので、フィルタが効くと実行が見えず、終端の行も消えずに残る。
    /// 消せるのは世代が一致する持ち主だけで、この表にはもともとテナントのフィルタが無い。</para>
    /// </remarks>
    public async Task<bool> TryClearOwnershipAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long ownerGeneration,
        CancellationToken ct)
    {
        var db = uow.GetDb();
        if (await TryDeleteTerminalCheckpointAsync(db, executionId, ownerGeneration, ct).ConfigureAwait(false))
            return true;

        var nowUtc = DateTime.UtcNow;
        var updated = await db.ExecutionCheckpoints
            .Where(x => x.ExecutionId == executionId
                && x.OwnerGeneration == ownerGeneration
                && !db.Executions.IgnoreQueryFilters().Any(e => e.ExecutionId == x.ExecutionId
                    && (e.Status == ExecutionProjectionStatuses.Completed
                        || e.Status == ExecutionProjectionStatuses.Failed
                        || e.Status == ExecutionProjectionStatuses.Cancelled)))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(x => x.OwnerWorkerId, (string?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTime?)null)
                    .SetProperty(x => x.UpdatedAt, nowUtc),
                ct)
            .ConfigureAwait(false);
        if (updated == 1)
            return true;

        return await TryDeleteTerminalCheckpointAsync(db, executionId, ownerGeneration, ct).ConfigureAwait(false);
    }

    /// <summary>世代が一致し、実行が終端（Completed / Failed / Cancelled）なら Checkpoint の行を消す。</summary>
    /// <param name="db">参加中のトランザクションの DbContext。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ownerGeneration">一致を求める所有の世代。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>行を消したら <see langword="true"/>。</returns>
    private static async Task<bool> TryDeleteTerminalCheckpointAsync(
        CoreDbContext db,
        Guid executionId,
        long ownerGeneration,
        CancellationToken ct)
    {
        var deleted = await db.ExecutionCheckpoints
            .Where(x => x.ExecutionId == executionId
                && x.OwnerGeneration == ownerGeneration
                && db.Executions.IgnoreQueryFilters().Any(e => e.ExecutionId == x.ExecutionId
                    && (e.Status == ExecutionProjectionStatuses.Completed
                        || e.Status == ExecutionProjectionStatuses.Failed
                        || e.Status == ExecutionProjectionStatuses.Cancelled)))
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        return deleted == 1;
    }
}
