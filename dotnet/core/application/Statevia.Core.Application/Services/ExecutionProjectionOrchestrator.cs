using Microsoft.Extensions.Logging;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Application.Services;

/// <summary>
/// 実行投影の更新窓口（Engine か保存済みの Checkpoint → executions / operational / queue）。
/// </summary>
/// <remarks>
/// <para><see cref="IExecutionService.UpdateProjectionAsync"/> と operational sync・queue Drain/Enqueue を集約する。</para>
/// <para>checkpoint 寿命の破棄判定自体は呼び出し側（Facade）に残し、投影 tx 内でフックとして受け取る。</para>
/// </remarks>
/// <param name="engine">実行エンジン。</param>
/// <param name="executions">executions / snapshot 永続化。</param>
/// <param name="executionCursors">cursor 投影。</param>
/// <param name="executionWaits">wait 投影。</param>
/// <param name="idGenerator">ID 生成。</param>
/// <param name="executor">トランザクション実行。</param>
/// <param name="logger">構造化ログ。</param>
/// <param name="ownership">Worker 所有トラッカー（投影後 Unload 判定）。</param>
/// <param name="terminalRecorder">Engine が終端に着いていたときの終端の記録。</param>
/// <param name="checkpointProjector">Engine に載っていない実行のグラフを、保存済みの Checkpoint から作る投影。</param>
/// <param name="projectionUpdateQueue">投影更新キュー。未注入時は no-op。</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
internal sealed class ExecutionProjectionOrchestrator(
    IExecutionEngine engine,
    IExecutionRepository executions,
    IExecutionCursorRepository executionCursors,
    IExecutionWaitRepository executionWaits,
    IIdGenerator idGenerator,
    ICoreTransactionExecutor executor,
    ILogger<ExecutionProjectionOrchestrator> logger,
    ExecutionOwnershipTracker ownership,
    ExecutionTerminalRecorder terminalRecorder,
    ExecutionCheckpointProjector checkpointProjector,
    IExecutionProjectionUpdateQueue? projectionUpdateQueue = null)
{
    private readonly IExecutionProjectionUpdateQueue _projectionUpdateQueue =
        projectionUpdateQueue ?? NoopExecutionProjectionUpdateQueue.Instance;

    /// <summary>投影キューを drain する。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>drain が終わると完了するタスク。</returns>
    public Task DrainAsync(Guid executionId, CancellationToken ct) =>
        _projectionUpdateQueue.DrainAsync(executionId, ct);

    /// <summary>投影キューへ enqueue する。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>enqueue が終わると完了するタスク。</returns>
    public Task EnqueueAsync(Guid executionId, CancellationToken ct) =>
        _projectionUpdateQueue.EnqueueAsync(executionId, ct);

    /// <summary>Checkpoint を保存して Engine を降ろした後に、保存した Checkpoint からの投影をキューへ積む。</summary>
    /// <remarks>
    /// 取り消されて積めなくても例外にせず、ログに残す。保存と Unload は済んでいるので、ここで例外にすると、
    /// Worker が終わった処理を中断とみなす。積めなかった分は、30 秒ごとの追いつきが拾う。
    /// </remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>積むか、積むのをやめると完了するタスク。</returns>
    public async Task EnqueueAfterSaveAsync(Guid executionId, CancellationToken ct)
    {
        try
        {
            await _projectionUpdateQueue.EnqueueAsync(executionId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.ProjectionEnqueueAfterSaveCanceled(executionId);
        }
    }

    /// <summary>これから Engine から作るグラフの出どころを返す。グラフを作る前に控えて、書くときに渡す。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <returns>グラフの出どころ。このプロセスが所有を持たなければ null。</returns>
    public ExecutionGraphSource? GetGraphSourceOrNull(Guid executionId) => ownership.GetGraphSourceOrNull(executionId);

    /// <summary>
    /// Engine スナップショットから status を写像する。
    /// </summary>
    /// <param name="snapshot">Engine スナップショット。</param>
    /// <returns>投影 status 文字列。</returns>
    public static string MapStatus(ExecutionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.IsCompleted) return ExecutionProjectionStatuses.Completed;
        if (snapshot.IsCancelled) return ExecutionProjectionStatuses.Cancelled;
        if (snapshot.IsFailed) return ExecutionProjectionStatuses.Failed;
        return ExecutionProjectionStatuses.Running;
    }

    /// <summary>
    /// Engine から投影用の status / graph を組み立てる。欠落時は例外。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <returns>投影タプル。</returns>
    public (string Status, string GraphJson) BuildProjectionFromEngine(Guid executionId)
    {
        var engineId = executionId.ToString();
        var snapshot = engine.GetSnapshot(engineId);
        if (snapshot is null)
        {
            throw new InvalidOperationException(
                $"Cannot project execution '{executionId}': engine snapshot is missing.");
        }

        var graphJson = engine.ExportExecutionGraph(engineId);
        var status = MapStatus(snapshot);
        return (status, graphJson);
    }

    /// <summary>
    /// キュー更新向け。スナップショット欠落時は null を返しスキップする。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <returns>投影タプル。欠落時は各要素 null。</returns>
    public (string? Status, string? GraphJson) BuildProjectionFromEngineForQueue(Guid executionId)
    {
        var engineId = executionId.ToString();
        var snapshot = engine.GetSnapshot(engineId);
        if (snapshot is null)
        {
            logger.SkipProjectionQueueUpdateDebug(executionId);
            return (null, null);
        }

        var graphJson = engine.ExportExecutionGraph(engineId);
        var status = MapStatus(snapshot);
        return (status, graphJson);
    }

    /// <summary>
    /// cursor / wait の operational 投影を同期する。
    /// </summary>
    /// <param name="uow">同一 tx の UoW。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="status">投影 status。</param>
    /// <param name="graphJson">グラフ JSON。</param>
    /// <param name="nodeIdToClear">クリア対象 Wait nodeId。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>同期が終わると完了するタスク。</returns>
    public Task SyncOperationalProjectionAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        Guid tenantId,
        string status,
        string graphJson,
        string? nodeIdToClear,
        CancellationToken ct)
    {
        var snapshot = engine.GetSnapshot(executionId.ToString());
        var request = new ExecutionOperationalProjectionSyncRequest(
            executionId,
            tenantId,
            status,
            snapshot,
            graphJson,
            nodeIdToClear);
        return ExecutionOperationalProjectionSync.SyncAsync(
            uow,
            executionCursors,
            executionWaits,
            request,
            idGenerator,
            ct);
    }

    /// <summary>
    /// 実行の status とグラフを書き、書けたときだけ待機などの operational 投影を同期する。
    /// </summary>
    /// <remarks>
    /// 既に終端の実行へ遅れた <c>Running</c> を書こうとしたときは、何も書かずに <see langword="false"/> を返す。
    /// 呼び出し側は Checkpoint の保存・削除もしない。終わった実行に待機や Checkpoint を残さないため。
    /// 新しい持ち主か、より新しい保存のグラフが既にあるときは、グラフを書かずにログに残し、待機も古いグラフからは同期しない（戻り値は <see langword="true"/>。状態は書く）。
    /// 終端の status を書くときは <see langword="false"/> にならない。終端を固定で書く経路（合流の失敗、展開の上限）はリポジトリを直接呼ぶ。
    /// </remarks>
    /// <param name="uow">同一 tx の UoW。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="status">投影 status。</param>
    /// <param name="graphJson">グラフ JSON。</param>
    /// <param name="source">グラフの出どころ（<see cref="GetGraphSourceOrNull"/>）。所有を持たない経路と、DB のグラフをそのまま書く終端の経路は null。</param>
    /// <param name="nodeIdToClear">クリア対象 Wait nodeId。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>書いたら <see langword="true"/>。既に終端で何も書かなかったら <see langword="false"/>。</returns>
    public async Task<bool> WriteProjectionAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        Guid tenantId,
        string status,
        string graphJson,
        ExecutionGraphSource? source,
        string? nodeIdToClear,
        CancellationToken ct)
    {
        switch (await executions
            .UpdateExecutionAndSnapshotAsync(uow, executionId, status, graphJson, source, ct)
            .ConfigureAwait(false))
        {
            case ExecutionProjectionWriteResult.AlreadyTerminal:
                return false;
            case ExecutionProjectionWriteResult.StatusOnly when source is not null:
                logger.SkippedStaleEngineGraph(executionId, source.OwnerGeneration, source.CheckpointSeq);
                // 待機も古いグラフからは作らない。新しい保存が書いた待機を消さないように、解決した待機だけを消す。
                if (!string.IsNullOrWhiteSpace(nodeIdToClear))
                    await executionWaits.DeleteByNodeIdAsync(uow, executionId, nodeIdToClear, ct).ConfigureAwait(false);
                return true;
        }

        await SyncOperationalProjectionAsync(uow, executionId, tenantId, status, graphJson, nodeIdToClear, ct)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// 動いている Engine の途中の進みを投影する。Engine に載っていなければ、保存済みの Checkpoint からグラフだけを作る。
    /// </summary>
    /// <remarks>
    /// Engine が終端に着いていれば何もしない。終端は、所有を持つ Worker のセッションが記録し（<see cref="ExecutionTerminalRecorder"/>）、
    /// Engine を降ろした後に、保存した終端の Checkpoint からの投影を積む。親への通知も終端の記録が行う。
    /// 所有を手放した後に残った Engine の進みも投影しない。ほかの Worker が引き継いでいれば、待機とグラフを古い内容で上書きするため。
    /// </remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="shouldDiscardRuntimeCheckpointAsync">checkpoint 破棄候補判定。</param>
    /// <param name="upsertRuntimeCheckpointAsync">runtime checkpoint upsert。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>投影の更新が終わると完了するタスク。</returns>
    public async Task UpdateProjectionAsync(
        Guid executionId,
        Func<Guid, string, string, CancellationToken, Task<bool>> shouldDiscardRuntimeCheckpointAsync,
        Func<ICoreUnitOfWork, string, Guid, CancellationToken, Task<bool>> upsertRuntimeCheckpointAsync,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(shouldDiscardRuntimeCheckpointAsync);
        ArgumentNullException.ThrowIfNull(upsertRuntimeCheckpointAsync);

        // 出どころを控える前に判定する。後だと、その間に取り直されたときに、古いグラフを条件なしで書く。
        var isLeftover = ownership.IsLeftoverEngine(executionId);
        var graphSource = GetGraphSourceOrNull(executionId);
        var (status, graphJson) = BuildProjectionFromEngineForQueue(executionId);
        if (isLeftover || status is null || graphJson is null)
        {
            await checkpointProjector.ProjectAsync(executionId, ct).ConfigureAwait(false);
            return;
        }

        if (ExecutionProjectionStatuses.IsTerminal(status))
            return;

        var shouldUnload = await executor.ExecuteReadCommittedAsync(
            (uow, innerCt) => WriteProgressAndCheckpointAsync(
                uow,
                executionId,
                status,
                graphJson,
                graphSource,
                shouldDiscardRuntimeCheckpointAsync,
                upsertRuntimeCheckpointAsync,
                innerCt),
            ct).ConfigureAwait(false);
        if (shouldUnload)
        {
            engine.Unload(executionId.ToString());
            logger.CheckpointUnloadedAfterProjectionSync(executionId);
        }
    }

    /// <summary>
    /// 途中の進み（実行の状態とグラフ）を書く。Engine が先に終端へ着いていれば、代わりに終端を記録する。
    /// </summary>
    /// <remarks>
    /// <para>開始・再開・recovery・合流の記録が使う。<paramref name="status"/> が終端なら、<see cref="ExecutionTerminalRecorder.RecordIfActiveAsync"/> で
    /// 実行の状態と終端の Checkpoint を同じトランザクションに書き、グラフは書かない。古い Checkpoint を残したまま終端にすると、
    /// 追いつきが最後のグラフを古い内容で上書きするため。既に終端なら何も書かない。</para>
    /// <para>確かめる世代は、呼び出し元が処理の前に控えた <paramref name="source"/> のもの。途中で所有を手放しても、確かめずに終端を書かない。
    /// 所有を持たずに始めた経路（<paramref name="source"/> が null）は、<see cref="WriteProjectionAsync"/> と同じくグラフごと書く。</para>
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="status">書く投影 status。</param>
    /// <param name="graphJson">書く実行グラフ JSON。</param>
    /// <param name="source">グラフの出どころ（<see cref="GetGraphSourceOrNull"/>）。所有を持たずに始めた経路は null。</param>
    /// <param name="nodeIdToClear">消す待機のノード ID（無ければ null）。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>途中の進みを書いたとき <see langword="true"/>。終端を記録したか、既に終端だったとき <see langword="false"/>。
    /// <see langword="false"/> なら、呼び出し元は待機と Checkpoint に触れない。</returns>
    /// <exception cref="ExecutionOwnershipLostException">終端を書く前の確かめで、所有を失っていたとき。</exception>
    public async Task<bool> WriteProgressOrTerminalAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        Guid tenantId,
        string status,
        string graphJson,
        ExecutionGraphSource? source,
        string? nodeIdToClear,
        CancellationToken ct)
    {
        if (source is not null && ExecutionProjectionStatuses.IsTerminal(status))
        {
            await terminalRecorder.RecordIfActiveAsync(uow, executionId, source.OwnerGeneration, ct).ConfigureAwait(false);
            return false;
        }

        return await WriteProjectionAsync(uow, executionId, tenantId, status, graphJson, source, nodeIdToClear, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 投影の更新のトランザクションで、途中の進みを書き、保持する理由があれば Checkpoint を保存する。
    /// </summary>
    /// <returns>投影の後に Engine を降ろしてよいとき <see langword="true"/>。</returns>
    private async Task<bool> WriteProgressAndCheckpointAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        string status,
        string graphJson,
        ExecutionGraphSource? graphSource,
        Func<Guid, string, string, CancellationToken, Task<bool>> shouldDiscardRuntimeCheckpointAsync,
        Func<ICoreUnitOfWork, string, Guid, CancellationToken, Task<bool>> upsertRuntimeCheckpointAsync,
        CancellationToken ct)
    {
        var execution = await executions.GetByExecutionIdAsync(uow, executionId, ct).ConfigureAwait(false);
        if (execution is null)
            return false;

        // 既に終端なら、遅れた Running は何も書かない。Engine の後始末は Worker のセッションに任せる。
        if (!await WriteProjectionAsync(
                    uow,
                    executionId,
                    execution.TenantId,
                    status,
                    graphJson,
                    graphSource,
                    nodeIdToClear: null,
                    ct)
                .ConfigureAwait(false))
        {
            return false;
        }

        // 保持する理由（durable な待機・物理 Join 待ち）が無ければ保存しない。所有の行（lease / fencing）は残す。
        if (await shouldDiscardRuntimeCheckpointAsync(executionId, status, graphJson, ct).ConfigureAwait(false))
            return false;

        var upserted = await upsertRuntimeCheckpointAsync(uow, executionId.ToString(), executionId, ct)
            .ConfigureAwait(false);
        // 所有セッション中の Unload 境界は Worker（Await / EndOwnedSession）。投影からは落とさない。
        return upserted && !ownership.TryGet(executionId, out _, out _);
    }

    private sealed class NoopExecutionProjectionUpdateQueue : IExecutionProjectionUpdateQueue
    {
        internal static readonly NoopExecutionProjectionUpdateQueue Instance = new();

        public Task EnqueueAsync(Guid executionId, CancellationToken ct) => Task.CompletedTask;

        public Task DrainAsync(Guid executionId, CancellationToken ct) => Task.CompletedTask;
    }
}
