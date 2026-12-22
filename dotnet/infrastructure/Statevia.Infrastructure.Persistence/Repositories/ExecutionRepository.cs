using Microsoft.EntityFrameworkCore;

namespace Statevia.Infrastructure.Persistence.Repositories;

/// <summary><see cref="IExecutionRepository"/> の EF Core 実装。<c>executions</c> と <c>execution_graph_snapshots</c> を読み書きする。</summary>
internal sealed class ExecutionRepository : IExecutionRepository
{
    /// <summary>終端の投影 status。<see cref="ExecutionProjectionStatuses.IsTerminal"/> と同じ集合を SQL の条件へ渡すために配列で持つ。</summary>
    private static readonly string[] TerminalProjectionStatuses =
    [
        ExecutionProjectionStatuses.Completed,
        ExecutionProjectionStatuses.Cancelled,
        ExecutionProjectionStatuses.Failed
    ];

    /// <inheritdoc />
    public Task<ExecutionRow?> GetByIdAsync(ICoreUnitOfWork uow, Guid tenantId, Guid executionId, CancellationToken ct) =>
        uow.GetDb().Executions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.ExecutionId == executionId && x.TenantId == tenantId, ct);

    /// <inheritdoc />
    public Task<ExecutionRow?> GetByExecutionIdAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct) =>
        uow.GetDb().Executions.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.ExecutionId == executionId, ct);

    /// <summary>
    /// テナント内 execution をページングする。件数と items は <c>execution_branches.execution_id</c> に無いルートのみ。
    /// </summary>
    /// <remarks>
    /// 範囲と絞り込みは <see cref="ExecutionListScope"/>、待機の判定は <see cref="ExecutionWaitingQueries"/> を通る。
    /// <c>Waiting</c> / <c>NeedsAttention</c> は他の条件と AND で効く。各要素の待機中かどうかもあわせて返す。
    /// </remarks>
    /// <param name="uow">読み取り単位。</param>
    /// <param name="tenantId">対象テナント。</param>
    /// <param name="principalId">呼び出し元 Principal。</param>
    /// <param name="query">フィルタ、ソート、ページ。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>ルートだけの件数と、そのページの execution と displayId と待機中かどうか。</returns>
    public async Task<(int TotalCount, List<(ExecutionRow Execution, string? DisplayId, bool Waiting)> Items)> ListWithDisplayIdsPageAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        Guid principalId,
        ExecutionListPageQuery query,
        CancellationToken ct)
    {
        var db = uow.GetDb();
        var scoped = await ExecutionListScope.BuildAsync(
            db,
            tenantId,
            principalId,
            new ExecutionScopeFilter(
                query.StatusFilter,
                query.DefinitionIdFilter,
                query.NameContains,
                query.ProjectId,
                query.StartedFrom,
                query.StartedTo),
            ct).ConfigureAwait(false);
        var waitingIds = await ExecutionWaitingQueries.LoadWaitingExecutionIdsAsync(db, tenantId, ct).ConfigureAwait(false);
        const string running = ExecutionProjectionStatuses.Running;
        const string failed = ExecutionProjectionStatuses.Failed;

        if (query.Waiting is bool waiting)
        {
            scoped = scoped.Where(x =>
                (x.Execution.Status == running && waitingIds.Contains(x.Execution.ExecutionId)) == waiting);
        }

        if (query.NeedsAttention is bool needsAttention)
        {
            scoped = scoped.Where(x =>
                ((x.Execution.Status == running && waitingIds.Contains(x.Execution.ExecutionId))
                    || x.Execution.Status == failed) == needsAttention);
        }

        var total = await scoped.CountAsync(ct).ConfigureAwait(false);
        var page = await ApplyExecutionsSort(scoped, query.Sort.SortBy, query.Sort.SortOrder)
            .Skip(query.Page.Offset)
            .Take(query.Page.Limit)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var waitingSet = waitingIds.ToHashSet();
        var list = page.ConvertAll(x => (
            Execution: x.Execution,
            DisplayId: x.DisplayId,
            Waiting: x.Execution.Status == running && waitingSet.Contains(x.Execution.ExecutionId)));
        return (total, list);
    }

    /// <inheritdoc />
    public Task AddExecutionAndSnapshotAsync(
        ICoreUnitOfWork uow,
        ExecutionRow execution,
        ExecutionGraphSnapshotRow snapshot,
        CancellationToken ct)
    {
        uow.GetDb().Executions.Add(execution);
        uow.GetDb().ExecutionGraphSnapshots.Add(snapshot);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<ExecutionGraphSnapshotRow?> GetSnapshotByExecutionIdAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct) =>
        uow.GetDb().ExecutionGraphSnapshots.AsNoTracking()
            .FirstOrDefaultAsync(x => x.ExecutionId == executionId, ct);

    /// <inheritdoc />
    public Task<string?> TryGetExecutionStatusByExecutionIdAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct) =>
        uow.GetDb().Executions.AsNoTracking()
            .Where(x => x.ExecutionId == executionId)
            .Select(x => (string?)x.Status)
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    /// <remarks>
    /// <para>「終端でない行だけ」の条件を UPDATE 自体に含める。読んでから書く判定にすると、READ COMMITTED では、
    /// 判定の後にコミットした終端を遅れた <c>Running</c> が上書きする。PostgreSQL は行ロックを待った後に条件を最新の行で評価し直すので、
    /// 条件つきの UPDATE なら、並行しても終端を戻さない。</para>
    /// <para>テナント query filter は無視する（Worker など、テナントが未解決でも ID 指定で更新できるようにする）。</para>
    /// </remarks>
    public async Task<bool> TryMarkRunningAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var updatedRows = await uow.GetDb().Executions
            .IgnoreQueryFilters()
            .Where(x => x.ExecutionId == executionId
                && !TerminalProjectionStatuses.Contains(x.Status))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(x => x.Status, ExecutionProjectionStatuses.Running)
                    .SetProperty(x => x.UpdatedAt, now),
                ct)
            .ConfigureAwait(false);
        return updatedRows > 0;
    }

    /// <inheritdoc />
    public async Task WriteTerminalStatusAndGraphAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        string status,
        string graphJson,
        CancellationToken ct)
    {
        await WriteTerminalStatusAsync(uow, executionId, status, ct).ConfigureAwait(false);
        var snapshot = await uow.GetDb().ExecutionGraphSnapshots
            .FirstOrDefaultAsync(x => x.ExecutionId == executionId, ct)
            .ConfigureAwait(false);
        if (snapshot is null || string.Equals(snapshot.GraphJson, graphJson, StringComparison.Ordinal))
            return;

        snapshot.GraphJson = graphJson;
        snapshot.UpdatedAt = DateTime.UtcNow;
    }

    /// <inheritdoc />
    /// <remarks>テナント query filter は無視する（Worker が ID 指定で使う。テナントの確認は呼び出し側が済ませている）。
    /// <c>updated_at</c> は同じ値で書き直すだけにして、ロックのためだけに一覧の並び（<c>updated_at</c> 降順）を変えない。</remarks>
    public async Task<bool> TryLockActiveUncancelledAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
    {
        var updatedRows = await uow.GetDb().Executions
            .IgnoreQueryFilters()
            .Where(x => x.ExecutionId == executionId
                && !x.CancelRequested
                && !TerminalProjectionStatuses.Contains(x.Status))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UpdatedAt, x => x.UpdatedAt), ct)
            .ConfigureAwait(false);
        return updatedRows > 0;
    }

    /// <inheritdoc />
    /// <remarks>テナント query filter を無視することと、<c>updated_at</c> を同じ値で書き直すことは
    /// <see cref="TryLockActiveUncancelledAsync"/> と同じ。</remarks>
    public async Task<bool> TryLockActiveAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
    {
        var updatedRows = await uow.GetDb().Executions
            .IgnoreQueryFilters()
            .Where(x => x.ExecutionId == executionId
                && !TerminalProjectionStatuses.Contains(x.Status))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UpdatedAt, x => x.UpdatedAt), ct)
            .ConfigureAwait(false);
        return updatedRows > 0;
    }

    /// <inheritdoc />
    public Task WriteTerminalStatusAsync(ICoreUnitOfWork uow, Guid executionId, string status, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var isCancelled = string.Equals(status, ExecutionProjectionStatuses.Cancelled, StringComparison.Ordinal);
        return uow.GetDb().Executions
            .IgnoreQueryFilters()
            .Where(x => x.ExecutionId == executionId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(x => x.Status, status)
                    .SetProperty(x => x.UpdatedAt, now)
                    .SetProperty(x => x.CancelRequested, x => x.CancelRequested || isCancelled),
                ct);
    }

    /// <inheritdoc />
    public async Task<string?> LockAndGetStatusAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
    {
        var db = uow.GetDb();
        var locked = await db.Executions
            .IgnoreQueryFilters()
            .Where(x => x.ExecutionId == executionId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UpdatedAt, x => x.UpdatedAt), ct)
            .ConfigureAwait(false);
        if (locked == 0)
            return null;

        return await db.Executions.AsNoTracking()
            .IgnoreQueryFilters()
            .Where(x => x.ExecutionId == executionId)
            .Select(x => x.Status)
            .SingleAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>テナント query filter を無視して ID 指定で更新する（<see cref="TryMarkRunningAsync"/> と同じ）。
    /// テナントの境界は、受け付けの入口がテナントを条件に実行を読んで確かめる。</remarks>
    public Task MarkCancelRequestedAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        return uow.GetDb().Executions
            .IgnoreQueryFilters()
            .Where(x => x.ExecutionId == executionId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(x => x.CancelRequested, true)
                    .SetProperty(x => x.UpdatedAt, now),
                ct);
    }

    /// <inheritdoc />
    public async Task MarkRestartLostAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
    {
        var row = await uow.GetDb().Executions
            .FirstOrDefaultAsync(item => item.ExecutionId == executionId, ct)
            .ConfigureAwait(false);
        if (row is null)
            return;

        row.RestartLost = true;
        row.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>実行の一覧の並び順を付ける。同じ値のときは最後に実行 ID で順を決め、ページをまたいで重複・欠落させない。</summary>
    /// <remarks>許可する値の検証は API の <c>ExecutionListQuery</c> が行う。ここに届く値は <c>null</c> か許可する値だけ。</remarks>
    private static IOrderedQueryable<ExecutionWithDisplay> ApplyExecutionsSort(
        IQueryable<ExecutionWithDisplay> query,
        string? sortBy,
        string? sortOrder)
    {
        var isAsc = ListSortOrders.IsAscending(sortOrder);

        return sortBy switch
        {
            null or ExecutionListSortKeys.UpdatedAt => isAsc
                ? query.OrderBy(x => x.Execution.UpdatedAt)
                    .ThenBy(x => x.Execution.StartedAt)
                    .ThenBy(x => x.Execution.ExecutionId)
                : query.OrderByDescending(x => x.Execution.UpdatedAt)
                    .ThenByDescending(x => x.Execution.StartedAt)
                    .ThenByDescending(x => x.Execution.ExecutionId),
            ExecutionListSortKeys.DisplayId => isAsc
                ? query.OrderBy(x => x.DisplayId)
                    .ThenBy(x => x.Execution.StartedAt)
                    .ThenBy(x => x.Execution.ExecutionId)
                : query.OrderByDescending(x => x.DisplayId)
                    .ThenByDescending(x => x.Execution.StartedAt)
                    .ThenByDescending(x => x.Execution.ExecutionId),
            ExecutionListSortKeys.StartedAt => isAsc
                ? query.OrderBy(x => x.Execution.StartedAt).ThenBy(x => x.Execution.ExecutionId)
                : query.OrderByDescending(x => x.Execution.StartedAt).ThenByDescending(x => x.Execution.ExecutionId),
            _ => throw new ArgumentOutOfRangeException(nameof(sortBy), sortBy, "Unsupported execution sort key.")
        };
    }
}
