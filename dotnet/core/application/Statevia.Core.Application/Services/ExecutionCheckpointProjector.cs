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
public sealed class ExecutionCheckpointProjector(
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

    /// <summary>終端にして Checkpoint を消す前に、保存済みの Checkpoint のグラフを反映する。持ち主がいても反映する。</summary>
    /// <remarks>
    /// Engine の終端を通らない終端（合流の失敗、Fork の展開の上限）で使う。消した後では、追いつきがグラフを直せない。
    /// この保存が反映済みか、新しい所有の世代のグラフがあれば書かない。Engine から作った途中のグラフは連番を進めないので、
    /// 保存の後に Engine の進みが投影されていても、保存した時点のグラフに戻ることがある。
    /// 終端の記録とは別のトランザクションで、先に書く。反映に失敗したら、ログ（<c>30039</c>）に残して終える。
    /// グラフは表示用なので、書けないことで実行の終端を止めない。
    /// </remarks>
    /// <param name="executionId">終端にする前の実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>反映が終わると完了するタスク。</returns>
    public async Task ProjectBeforeDiscardAsync(Guid executionId, CancellationToken ct)
    {
        try
        {
            await executor.ExecuteReadCommittedAsync(
                async (uow, innerCt) =>
                {
                    var document = await checkpointStore.GetByExecutionIdAsync(uow, executionId, innerCt).ConfigureAwait(false);
                    if (document is null or { CheckpointSeq: 0 })
                        return;

                    await graphs
                        .TryWriteGraphFromCheckpointAsync(
                            uow,
                            executionId,
                            BuildGraphJson(document),
                            new ExecutionGraphSource(document.OwnerGeneration, document.CheckpointSeq),
                            innerCt)
                        .ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // 表示用のグラフの失敗で、実行の終端を止めない。
        catch (Exception exception) when (exception is not OperationCanceledException)
#pragma warning restore CA1031
        {
            logger.ProjectBeforeDiscardFailed(exception, executionId);
        }
    }

    /// <summary>Checkpoint のグラフを JSON にする。読めなければ <see langword="null"/>。</summary>
    /// <remarks>復元できない実行を終えるときに、最後に分かっているグラフを得るために使う。読めないこと自体は、実行を終える側が記録する。</remarks>
    /// <param name="document">保存済みの Checkpoint。</param>
    /// <returns>実行グラフ JSON。読めないか、グラフとして組み立てられなければ <see langword="null"/>。</returns>
    internal static string? TryBuildGraphJson(ExecutionCheckpointDocument document)
    {
        try
        {
            return BuildGraphJson(document);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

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
