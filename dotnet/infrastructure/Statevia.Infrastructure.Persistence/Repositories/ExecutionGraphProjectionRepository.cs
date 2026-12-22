using Microsoft.EntityFrameworkCore;

namespace Statevia.Infrastructure.Persistence.Repositories;

/// <summary>保存済みの Checkpoint からの投影の、書き込みと遅れの検索の実装。</summary>
/// <param name="executions">実行の行のロックに使うリポジトリ。</param>
internal sealed class ExecutionGraphProjectionRepository(IExecutionRepository executions) : IExecutionGraphProjectionRepository
{
    /// <inheritdoc />
    /// <remarks>グラフが同じでも世代は進める。前の持ち主の遅れた書き込みを、次から退けるため。</remarks>
    public async Task<ExecutionGraphWriteResult> TryWriteGraphFromEngineAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        string graphJson,
        ExecutionGraphSource? source,
        CancellationToken ct)
    {
        if (!await executions.TryLockActiveAsync(uow, executionId, ct).ConfigureAwait(false))
            return ExecutionGraphWriteResult.NotActive;

        var snapshot = await uow.GetDb().ExecutionGraphSnapshots
            .FirstOrDefaultAsync(x => x.ExecutionId == executionId, ct)
            .ConfigureAwait(false);
        if (snapshot is null)
            return ExecutionGraphWriteResult.NotActive;

        if (source is not null)
        {
            if (snapshot.OwnerGeneration > source.OwnerGeneration || snapshot.ProjectedSeq > source.CheckpointSeq)
                return ExecutionGraphWriteResult.Superseded;

            snapshot.OwnerGeneration = source.OwnerGeneration;
        }
        else if (snapshot.OwnerGeneration > 0)
        {
            // 所有を手放した直後の Engine など。どの世代か分からないグラフで、所有を持つ Worker のグラフを上書きしない。
            return ExecutionGraphWriteResult.Superseded;
        }

        if (!string.Equals(snapshot.GraphJson, graphJson, StringComparison.Ordinal))
        {
            snapshot.GraphJson = graphJson;
            snapshot.UpdatedAt = DateTime.UtcNow;
        }

        return ExecutionGraphWriteResult.Written;
    }

    /// <inheritdoc />
    /// <remarks>グラフが同じなら <c>graph_json</c> と <c>updated_at</c> は変えず、連番と世代だけを進める。</remarks>
    public async Task<bool> TryWriteGraphFromCheckpointAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        string graphJson,
        ExecutionGraphSource source,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (await executions.LockAndGetStatusAsync(uow, executionId, ct).ConfigureAwait(false) is not { } status)
            return false;

        var db = uow.GetDb();
        var isTerminal = ExecutionProjectionStatuses.IsTerminal(status);
        if (isTerminal && !await db.ExecutionCheckpoints.AnyAsync(
                c => c.ExecutionId == executionId
                    && c.OwnerWorkerId == null
                    && c.OwnerGeneration == source.OwnerGeneration
                    && c.CheckpointSeq == source.CheckpointSeq,
                ct)
            .ConfigureAwait(false))
        {
            return false;
        }

        var snapshot = await db.ExecutionGraphSnapshots
            .FirstOrDefaultAsync(x => x.ExecutionId == executionId, ct)
            .ConfigureAwait(false);
        if (snapshot is null
            || (!isTerminal
                && (snapshot.OwnerGeneration > source.OwnerGeneration || snapshot.ProjectedSeq >= source.CheckpointSeq)))
        {
            return false;
        }

        snapshot.OwnerGeneration = Math.Max(snapshot.OwnerGeneration, source.OwnerGeneration);
        snapshot.ProjectedSeq = Math.Max(snapshot.ProjectedSeq, source.CheckpointSeq);
        if (!string.Equals(snapshot.GraphJson, graphJson, StringComparison.Ordinal))
        {
            snapshot.GraphJson = graphJson;
            snapshot.UpdatedAt = DateTime.UtcNow;
        }

        return true;
    }

    /// <inheritdoc />
    /// <remarks>
    /// 実行の状態は <c>executions</c> と主キーで結合して読む。<c>EXISTS</c> を OR でつなぐと、Checkpoint が多いときに
    /// PostgreSQL が <c>executions</c> を全件読む計画（hashed SubPlan）を選び、1 回の時間が実行の総数に比例して延びるため。
    /// Checkpoint の行には必ず実行の行があるので、結合しても対象は変わらない。
    /// </remarks>
    public async Task<IReadOnlyList<Guid>> ListLaggingExecutionIdsAsync(
        ICoreUnitOfWork uow,
        LaggingProjectionQuery query,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var db = uow.GetDb();
        var excluded = query.ExcludedExecutionIds;
        return await db.ExecutionCheckpoints.AsNoTracking()
            .Where(c => c.UpdatedAt < query.UpdatedBeforeUtc
                && c.OwnerWorkerId == null
                && !excluded.Contains(c.ExecutionId)
                && c.CheckpointSeq > 0)
            .Join(
                db.Executions.IgnoreQueryFilters(),
                c => c.ExecutionId,
                e => e.ExecutionId,
                (c, e) => new { Checkpoint = c, e.Status })
            .Where(x => x.Status == ExecutionProjectionStatuses.Completed
                || x.Status == ExecutionProjectionStatuses.Failed
                || x.Status == ExecutionProjectionStatuses.Cancelled
                || db.ExecutionGraphSnapshots.IgnoreQueryFilters().Any(s => s.ExecutionId == x.Checkpoint.ExecutionId
                    && s.ProjectedSeq < x.Checkpoint.CheckpointSeq
                    && s.OwnerGeneration <= x.Checkpoint.OwnerGeneration))
            .OrderBy(x => x.Checkpoint.UpdatedAt)
            .Select(x => x.Checkpoint.ExecutionId)
            .Take(query.Limit)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ExecutionGraphProgress?> TryGetProgressAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
    {
        var db = uow.GetDb();
        var unprojected = WhereUnprojected(db);
        var progress = await db.Executions.AsNoTracking()
            .Where(e => e.ExecutionId == executionId)
            .Join(
                db.ExecutionGraphSnapshots,
                e => e.ExecutionId,
                s => s.ExecutionId,
                (e, s) => new ExecutionGraphProgress(
                    e.Status,
                    s.UpdatedAt,
                    !unprojected.Any(c => c.ExecutionId == s.ExecutionId)))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (progress is not { IsUpToDate: true } || !ExecutionProjectionStatuses.IsTerminal(progress.Status))
            return progress;

        var descendantIds = await ExecutionWaitingQueries.LoadDescendantIdsAsync(db, executionId, ct).ConfigureAwait(false);
        if (descendantIds.Count == 0)
            return progress;

        // 親の Cancel や合流の失敗では、子が終端になる前に親が終端になる。子のグラフはその後も変わる。
        var isDescendantGraphPending = await db.Executions.AsNoTracking()
            .AnyAsync(
                e => descendantIds.Contains(e.ExecutionId)
                    && ((e.Status != ExecutionProjectionStatuses.Completed
                            && e.Status != ExecutionProjectionStatuses.Failed
                            && e.Status != ExecutionProjectionStatuses.Cancelled)
                        || unprojected.Any(c => c.ExecutionId == e.ExecutionId)),
                ct)
            .ConfigureAwait(false);
        return progress with { IsUpToDate = !isDescendantGraphPending };
    }

    /// <summary>グラフがまだ追いついていない実行の Checkpoint に絞る。</summary>
    /// <remarks>持ち主の Worker がいるか、反映していない保存があるか、終端で最後のグラフを作る前（中身のある行が残っている）のもの。</remarks>
    private static IQueryable<ExecutionCheckpointDocument> WhereUnprojected(CoreDbContext db) =>
        db.ExecutionCheckpoints.AsNoTracking().Where(c => c.OwnerWorkerId != null
            || db.ExecutionGraphSnapshots.Any(s => s.ExecutionId == c.ExecutionId && s.ProjectedSeq < c.CheckpointSeq)
            || (c.CheckpointSeq > 0
                && db.Executions.Any(e => e.ExecutionId == c.ExecutionId
                    && (e.Status == ExecutionProjectionStatuses.Completed
                        || e.Status == ExecutionProjectionStatuses.Failed
                        || e.Status == ExecutionProjectionStatuses.Cancelled))));
}
