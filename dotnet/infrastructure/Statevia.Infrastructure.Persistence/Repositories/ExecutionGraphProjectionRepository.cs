using Microsoft.EntityFrameworkCore;

namespace Statevia.Infrastructure.Persistence.Repositories;

/// <summary>保存済みの Checkpoint からの投影の、書き込みと遅れの検索の実装。</summary>
/// <param name="executions">実行の行のロックに使うリポジトリ。</param>
internal sealed class ExecutionGraphProjectionRepository(IExecutionRepository executions) : IExecutionGraphProjectionRepository
{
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
        if (!await executions.TryLockActiveAsync(uow, executionId, ct).ConfigureAwait(false))
            return false;

        var snapshot = await uow.GetDb().ExecutionGraphSnapshots
            .FirstOrDefaultAsync(x => x.ExecutionId == executionId, ct)
            .ConfigureAwait(false);
        if (snapshot is null
            || snapshot.OwnerGeneration > source.OwnerGeneration
            || snapshot.ProjectedSeq >= source.CheckpointSeq)
        {
            return false;
        }

        snapshot.OwnerGeneration = source.OwnerGeneration;
        snapshot.ProjectedSeq = source.CheckpointSeq;
        if (!string.Equals(snapshot.GraphJson, graphJson, StringComparison.Ordinal))
        {
            snapshot.GraphJson = graphJson;
            snapshot.UpdatedAt = DateTime.UtcNow;
        }

        return true;
    }

    /// <inheritdoc />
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
                && db.ExecutionGraphSnapshots.IgnoreQueryFilters().Any(s => s.ExecutionId == c.ExecutionId
                    && s.ProjectedSeq < c.CheckpointSeq
                    && s.OwnerGeneration <= c.OwnerGeneration)
                && db.Executions.IgnoreQueryFilters().Any(e => e.ExecutionId == c.ExecutionId
                    && e.Status != ExecutionProjectionStatuses.Completed
                    && e.Status != ExecutionProjectionStatuses.Failed
                    && e.Status != ExecutionProjectionStatuses.Cancelled))
            .OrderBy(c => c.UpdatedAt)
            .Select(c => c.ExecutionId)
            .Take(query.Limit)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<ExecutionGraphProgress?> TryGetProgressAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
    {
        var db = uow.GetDb();
        return db.Executions.AsNoTracking()
            .Where(e => e.ExecutionId == executionId)
            .Join(
                db.ExecutionGraphSnapshots,
                e => e.ExecutionId,
                s => s.ExecutionId,
                (e, s) => new ExecutionGraphProgress(
                    e.Status,
                    s.UpdatedAt,
                    !db.ExecutionCheckpoints.Any(c => c.ExecutionId == s.ExecutionId
                        && (c.OwnerWorkerId != null || c.CheckpointSeq > s.ProjectedSeq))))
            .FirstOrDefaultAsync(ct);
    }
}
