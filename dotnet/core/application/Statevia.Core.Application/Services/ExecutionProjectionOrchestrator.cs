using Microsoft.Extensions.Logging;

namespace Statevia.Core.Application.Services;

/// <summary>
/// 投影（実行グラフ）の更新窓口。保存済みの Checkpoint からグラフを書き、投影の更新をキューへ積む。
/// </summary>
/// <remarks>
/// グラフだけを書く。実行の状態・待機・Checkpoint・所有は変えず、Engine も降ろさない。
/// </remarks>
/// <param name="logger">構造化ログ。</param>
/// <param name="checkpointProjector">実行のグラフを、保存済みの Checkpoint から作る投影。</param>
/// <param name="projectionUpdateQueue">投影更新キュー。未注入時は no-op。</param>
internal sealed class ExecutionProjectionOrchestrator(
    ILogger<ExecutionProjectionOrchestrator> logger,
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

    /// <summary>保存済みの Checkpoint から、グラフを更新する。</summary>
    /// <remarks>失敗しても、遅れても、実行の進みには影響しない。取りこぼした分は、30 秒ごとの追いつきが拾う。</remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>投影の更新が終わると完了するタスク。</returns>
    public Task UpdateProjectionAsync(Guid executionId, CancellationToken ct) =>
        checkpointProjector.ProjectAsync(executionId, ct);

    private sealed class NoopExecutionProjectionUpdateQueue : IExecutionProjectionUpdateQueue
    {
        internal static readonly NoopExecutionProjectionUpdateQueue Instance = new();

        public Task EnqueueAsync(Guid executionId, CancellationToken ct) => Task.CompletedTask;
    }
}
