using Microsoft.Extensions.Logging;
using Statevia.Core.Engine.ExecutionGraphs;

namespace Statevia.Core.Application.Services;

/// <summary>
/// Engine に載っていない実行のグラフを、保存済みの Checkpoint から作って反映する投影。
/// </summary>
/// <remarks>
/// <para>待機の保存の後の投影と、遅れた実行の追いつきが使う。グラフだけを書き、実行の状態・待機・所有は変えない。
/// 終端の実行なら、最後のグラフを書いた同じトランザクションで、要らなくなった Checkpoint の行を消す。</para>
/// <para>持ち主がいる実行は扱わない。その Worker の Engine のほうが、保存済みの Checkpoint より新しいため。
/// lease が切れていても同じ。止まった Worker の分は、所有の回復が持ち主を外してから対象になる。止まっていなければ、同じ世代のまま lease を延ばして続ける。
/// 読んだ後に別の Worker が獲得しても、その Worker がグラフを書いていれば世代の条件で書かない。</para>
/// </remarks>
/// <param name="checkpointStore">runtime checkpoint。</param>
/// <param name="graphs">グラフの書き込み。</param>
/// <param name="executor">トランザクション実行。</param>
/// <param name="logger">構造化ログ。</param>
internal sealed class ExecutionCheckpointProjector(
    IExecutionCheckpointStore checkpointStore,
    IExecutionGraphProjectionRepository graphs,
    ICoreTransactionExecutor executor,
    ILogger<ExecutionCheckpointProjector> logger)
{
    /// <summary>保存済みの Checkpoint のグラフを反映する。Checkpoint が無いか、まだ中身を保存していなければ何もしない。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>反映が終わると完了するタスク。</returns>
    /// <exception cref="InvalidOperationException">保存済みの Checkpoint を読めないとき。</exception>
    public Task ProjectAsync(Guid executionId, CancellationToken ct) =>
        executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                var document = await checkpointStore.GetByExecutionIdAsync(uow, executionId, innerCt).ConfigureAwait(false);
                if (document is null || document.CheckpointSeq == 0 || document.OwnerWorkerId is not null)
                    return;

                var graphJson = BuildGraphJson(document);
                var source = new ExecutionGraphSource(document.OwnerGeneration, document.CheckpointSeq);
                if (!await graphs.TryWriteGraphFromCheckpointAsync(uow, executionId, graphJson, source, innerCt).ConfigureAwait(false))
                    return;

                await checkpointStore.TryDeleteProjectedTerminalAsync(uow, executionId, source, innerCt).ConfigureAwait(false);
                logger.ProjectedGraphFromCheckpoint(executionId, document.CheckpointSeq);
            },
            ct);

    /// <summary>Checkpoint のグラフを、Engine が書き出すのと同じ形の JSON にする。</summary>
    /// <remarks>辺の種類などの書き方がずれないように、Engine のグラフへ復元してから、同じ書き出しを使う。</remarks>
    private static string BuildGraphJson(ExecutionCheckpointDocument document)
    {
        if (!ExecutionEngineSession.TryParseRuntimeCheckpoint(document.CheckpointJson, out var checkpoint, out var parseError))
        {
            throw new InvalidOperationException(
                $"Stored runtime checkpoint for execution '{document.ExecutionId:D}' is empty or invalid and cannot be projected.",
                parseError);
        }

        var graph = new ExecutionGraph();
        graph.ImportFromCheckpoint(checkpoint.Graph);
        return graph.ExportJson();
    }
}
