using Microsoft.Extensions.Logging;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Application.Services;

/// <summary>
/// 投影（実行グラフ）の更新窓口。Engine か保存済みの Checkpoint からグラフを書き、投影の更新をキューへ積む。
/// </summary>
/// <remarks>
/// グラフだけを書く。実行の状態・待機・Checkpoint・所有は変えず、Engine も降ろさない。
/// </remarks>
/// <param name="engine">グラフを読む実行エンジン。</param>
/// <param name="graphs">グラフの書き込み。</param>
/// <param name="executor">トランザクション実行。</param>
/// <param name="logger">構造化ログ。</param>
/// <param name="ownership">Worker 所有トラッカー（グラフの出どころと、残った Engine の判定）。</param>
/// <param name="checkpointProjector">Engine に載っていない実行のグラフを、保存済みの Checkpoint から作る投影。</param>
/// <param name="projectionUpdateQueue">投影更新キュー。未注入時は no-op。</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
internal sealed class ExecutionProjectionOrchestrator(
    IExecutionEngine engine,
    IExecutionGraphProjectionRepository graphs,
    ICoreTransactionExecutor executor,
    ILogger<ExecutionProjectionOrchestrator> logger,
    ExecutionOwnershipTracker ownership,
    ExecutionCheckpointProjector checkpointProjector,
    IExecutionProjectionUpdateQueue? projectionUpdateQueue = null)
{
    private readonly IExecutionProjectionUpdateQueue _projectionUpdateQueue =
        projectionUpdateQueue ?? NoopExecutionProjectionUpdateQueue.Instance;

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
    /// 動いている Engine の途中の進みを、グラフに反映する。Engine に載っていなければ、保存済みの Checkpoint から反映する。
    /// </summary>
    /// <remarks>
    /// <para>書くのはグラフだけ。実行の状態・待機・Checkpoint・所有は、実行の記録（<see cref="ExecutionProgressRecorder"/> と <see cref="ExecutionTerminalRecorder"/>）が書く。
    /// Engine も降ろさない。失敗しても、遅れても、実行の進みには影響しない。</para>
    /// <para>Engine が終端に着いていれば何もしない。終端の記録の後に、保存した終端の Checkpoint からの投影が積まれる。
    /// 所有を手放した後に残った Engine の進みも反映しない。ほかの Worker が引き継いでいれば、グラフを古い内容で上書きするため。</para>
    /// </remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>投影の更新が終わると完了するタスク。</returns>
    public async Task UpdateProjectionAsync(Guid executionId, CancellationToken ct)
    {
        // 出どころを控える前に判定する。後だと、その間に取り直されたときに、古いグラフを条件なしで書く。
        var isLeftover = ownership.IsLeftoverEngine(executionId);
        var source = GetGraphSourceOrNull(executionId);
        var engineId = executionId.ToString();
        var snapshot = engine.GetSnapshot(engineId);
        if (isLeftover || snapshot is null)
        {
            if (snapshot is null)
                logger.SkipProjectionQueueUpdateDebug(executionId);

            await checkpointProjector.ProjectAsync(executionId, ct).ConfigureAwait(false);
            return;
        }

        if (snapshot.IsTerminal)
            return;

        var graphJson = engine.ExportExecutionGraph(engineId);
        await executor.ExecuteReadCommittedAsync(
            (uow, innerCt) => WriteEngineGraphAsync(uow, executionId, graphJson, source, innerCt),
            ct).ConfigureAwait(false);
    }

    /// <summary>Engine から作った途中のグラフを書く。より新しいグラフが既にあれば、書かずにログに残す。</summary>
    /// <remarks>投影の更新のほかは、開始の最初のグラフだけが使う（開始の work item を取り直したときに、開始済みかを見分けるため）。</remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="graphJson">Engine から作った実行グラフ JSON。</param>
    /// <param name="source">グラフを作る前に控えた出どころ（<see cref="GetGraphSourceOrNull"/>）。所有を持たない経路は null。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>書き込みが終わると完了するタスク。</returns>
    public async Task WriteEngineGraphAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        string graphJson,
        ExecutionGraphSource? source,
        CancellationToken ct)
    {
        var result = await graphs.TryWriteGraphFromEngineAsync(uow, executionId, graphJson, source, ct).ConfigureAwait(false);
        if (result is ExecutionGraphWriteResult.Superseded && source is not null)
            logger.SkippedStaleEngineGraph(executionId, source.OwnerGeneration, source.CheckpointSeq);
    }

    private sealed class NoopExecutionProjectionUpdateQueue : IExecutionProjectionUpdateQueue
    {
        internal static readonly NoopExecutionProjectionUpdateQueue Instance = new();

        public Task EnqueueAsync(Guid executionId, CancellationToken ct) => Task.CompletedTask;
    }
}
