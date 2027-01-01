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
/// 保存の連番（<c>checkpoint_seq</c>）は、中身を書く文（<see cref="TryUpsertRuntimeWithGenerationAsync"/>・<see cref="TrySaveStepAsync"/>）だけが、Engine の連番をそのまま写す。
/// 保存済みの連番より大きいときだけ書くので、並行するステップの保存が逆の順に届いても、新しい断面が残る。
/// 所有の獲得・lease の延長・所有の解除では変えない。
/// </remarks>
internal sealed class PostgresExecutionCheckpointStore : IExecutionCheckpointStore
{
    /// <summary>文書を作って初めて獲得したときの所有の世代。</summary>
    private const long InitialOwnerGeneration = 1;

    /// <summary>所有の種の行の保存の連番。中身（<c>{}</c>）はまだ保存していないので 0 にする。</summary>
    private const long InitialCheckpointSeq = 0;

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
    /// <remarks>書けたときは 1 文で終える。0 件のときだけ世代を読み直し、「古い断面」と「所有を失った」を分ける。</remarks>
    public async Task<ExecutionCheckpointSaveResult> TryUpsertRuntimeWithGenerationAsync(
        ICoreUnitOfWork uow,
        ExecutionCheckpointRuntimeUpsert upsert,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(upsert);
        ArgumentException.ThrowIfNullOrWhiteSpace(upsert.CheckpointJson);
        var leaseUntilUtc = upsert.LeaseUntilUtc;
        var resetsRestoreCount = upsert.ResetsRestoreCount;
        var db = uow.GetDb();
        var updated = await db.ExecutionCheckpoints
            .Where(x => x.ExecutionId == upsert.ExecutionId
                && x.OwnerGeneration == upsert.OwnerGeneration
                && x.CheckpointSeq < upsert.CheckpointSeq)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(x => x.CheckpointJson, upsert.CheckpointJson)
                    .SetProperty(x => x.SchemaVersion, upsert.SchemaVersion)
                    .SetProperty(x => x.UpdatedAt, upsert.UpdatedAtUtc)
                    .SetProperty(x => x.LeaseUntil, x => leaseUntilUtc ?? x.LeaseUntil)
                    .SetProperty(x => x.RestoreCount, x => resetsRestoreCount ? 0 : x.RestoreCount)
                    .SetProperty(x => x.CheckpointSeq, upsert.CheckpointSeq),
                ct)
            .ConfigureAwait(false);
        if (updated == 1)
            return ExecutionCheckpointSaveResult.Saved;

        // 呼び出し元のトランザクションの終わりまで所有が変わらないよう、読むだけでなくロックして確かめる。
        return await TryLockOwnershipAsync(uow, upsert.ExecutionId, upsert.OwnerGeneration, ct).ConfigureAwait(false)
            is ExecutionOwnershipLockResult.Held
                ? ExecutionCheckpointSaveResult.AlreadySaved
                : ExecutionCheckpointSaveResult.OwnershipLost;
    }

    /// <inheritdoc />
    public async Task<int?> TryCountRestoreAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long ownerGeneration,
        CancellationToken ct)
    {
        var owned = uow.GetDb().ExecutionCheckpoints
            .Where(x => x.ExecutionId == executionId && x.OwnerGeneration == ownerGeneration);
        var updated = await owned
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RestoreCount, x => x.RestoreCount + 1), ct)
            .ConfigureAwait(false);
        if (updated == 0)
            return null;

        // 上の文がレコードをロックしているので、読むまでに変わらない。
        return await owned.AsNoTracking().Select(x => x.RestoreCount).SingleAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>実行をロックして終端でないことを確かめ、Checkpoint を条件つきで書き、書けたときだけ実行の状態を書く。ロックの順序は、ほかの経路と同じ <c>executions</c> → Checkpoint。
    /// 並行する書き込みを待った後は、PostgreSQL が最新の値で条件を評価し直す（READ COMMITTED）。</para>
    /// <para>EF Core の LINQ では、更新の結果を次の更新の条件にする文を書けないので、生の SQL にしている（値はすべてパラメーター）。
    /// 生の SQL にはテナントのクエリフィルタが効かないので、テナントを条件に書く。</para>
    /// </remarks>
    public async Task<bool> TrySaveStepAsync(ICoreUnitOfWork uow, ExecutionStepSave step, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(step);
        var checkpoint = step.Checkpoint;
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpoint.CheckpointJson);
        var updated = await uow.GetDb().Database.ExecuteSqlAsync(
                $"""
                WITH active AS (
                    SELECT execution_id
                    FROM executions
                    WHERE execution_id = {checkpoint.ExecutionId}
                        AND tenant_id = {step.TenantId}
                        AND status NOT IN ({ExecutionProjectionStatuses.Completed}, {ExecutionProjectionStatuses.Failed}, {ExecutionProjectionStatuses.Cancelled})
                    FOR UPDATE),
                saved AS (
                    UPDATE execution_runtime_checkpoints AS stored
                    SET checkpoint_json = {checkpoint.CheckpointJson},
                        schema_version = {checkpoint.SchemaVersion},
                        checkpoint_seq = {checkpoint.CheckpointSeq},
                        restore_count = CASE WHEN {checkpoint.ResetsRestoreCount} THEN 0 ELSE stored.restore_count END,
                        updated_at = {checkpoint.UpdatedAtUtc}
                    FROM active
                    WHERE stored.execution_id = active.execution_id
                        AND stored.owner_generation = {checkpoint.OwnerGeneration}
                        AND stored.checkpoint_seq < {checkpoint.CheckpointSeq}
                    RETURNING stored.execution_id)
                UPDATE executions
                SET status = {ExecutionProjectionStatuses.Running}, updated_at = {checkpoint.UpdatedAtUtc}
                FROM saved
                WHERE executions.execution_id = saved.execution_id
                """,
                ct)
            .ConfigureAwait(false);
        return updated == 1;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>先に持ち主と lease を外し、続けて、実行が終端で、中身を保存していない（連番 0）行なら消す。
    /// 先の文が行をロックするので、READ COMMITTED でも、消す文までに別のトランザクションが終端の Checkpoint を保存することは無い。
    /// 消す文の後に終端がコミットされる並び（同じ持ち主のローカルの Cancel など）では、終端を書く側が、外した後の行に終端の Checkpoint を保存し、投影が消す。</para>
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
        var nowUtc = DateTime.UtcNow;
        var cleared = await db.ExecutionCheckpoints
            .Where(x => x.ExecutionId == executionId && x.OwnerGeneration == ownerGeneration)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(x => x.OwnerWorkerId, (string?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTime?)null)
                    .SetProperty(x => x.UpdatedAt, nowUtc),
                ct)
            .ConfigureAwait(false);
        if (cleared == 0)
            return false;

        await WhereTerminal(db, executionId, ownerGeneration)
            .Where(x => x.CheckpointSeq == 0)
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> TryDeleteProjectedTerminalAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        ExecutionGraphSource projected,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(projected);
        var deleted = await WhereTerminal(uow.GetDb(), executionId, projected.OwnerGeneration)
            .Where(x => x.OwnerWorkerId == null && x.CheckpointSeq == projected.CheckpointSeq)
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        return deleted == 1;
    }

    /// <summary>世代が一致し、実行が終端（Completed / Failed / Cancelled）の Checkpoint の行に絞る。テナントのクエリフィルタは外す。</summary>
    private static IQueryable<ExecutionCheckpointDocument> WhereTerminal(
        CoreDbContext db,
        Guid executionId,
        long ownerGeneration) =>
        db.ExecutionCheckpoints.Where(x => x.ExecutionId == executionId
            && x.OwnerGeneration == ownerGeneration
            && db.Executions.IgnoreQueryFilters().Any(e => e.ExecutionId == x.ExecutionId
                && (e.Status == ExecutionProjectionStatuses.Completed
                    || e.Status == ExecutionProjectionStatuses.Failed
                    || e.Status == ExecutionProjectionStatuses.Cancelled)));
}
