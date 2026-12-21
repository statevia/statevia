using Statevia.Core.Application.Infrastructure;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Engine;
using System.Text.Json;

namespace Statevia.Core.Application.Services;

/// <summary>
/// Engine が終端に着いた実行の終端の記録（実行の状態・待機の削除・終端の Checkpoint・親への通知）を、1 つのトランザクションで書く。
/// </summary>
/// <remarks>
/// <para>Engine の終端は、所有を持つ Worker のセッションが記録する（例外は所有を持たない同期の経路の <see cref="RecordUnownedAsync"/>）。世代は、呼び出し元がセッションの中で控えた値を渡す。
/// グラフ（<c>execution_graph_snapshots</c>）は書かない。保存した終端の Checkpoint から、投影が書いて Checkpoint の行を消す。
/// 投影が失敗しても、実行の終端と親への通知は失われない。</para>
/// <para>「終端の実行に残る Checkpoint の行は、終端の Checkpoint だけ」を保つ。古い断面が残ると、追いつきが最後のグラフを古い内容で上書きする。
/// Engine を通さずに終端にする経路（開始前の Cancel、開始できなかった実行、中断、合流の失敗、展開の上限）は、
/// 終端にした同じトランザクションで Checkpoint の行を消す。</para>
/// </remarks>
/// <param name="engine">実行エンジン。</param>
/// <param name="executions">実行の状態の書き込み。</param>
/// <param name="executionCursors">実行カーソルの削除。</param>
/// <param name="executionWaits">待機の削除。</param>
/// <param name="checkpointStore">終端の Checkpoint の保存と所有の解除。</param>
/// <param name="terminalWriteGuard">終端を書く前の確かめ。</param>
/// <param name="forkChildCoordinator">分岐の子の終端を親へ知らせる調整役（任意）。</param>
internal sealed class ExecutionTerminalRecorder(
    IExecutionEngine engine,
    IExecutionRepository executions,
    IExecutionCursorRepository executionCursors,
    IExecutionWaitRepository executionWaits,
    IExecutionCheckpointStore checkpointStore,
    ExecutionTerminalWriteGuard terminalWriteGuard,
    IForkChildExecutionCoordinator? forkChildCoordinator = null)
{
    /// <summary>
    /// 終端の前の確かめをし、まだ終端でなければ終端を記録する。所有は手放さない。
    /// </summary>
    /// <remarks>開始・再開・recovery・合流の記録のトランザクションで、Engine が先に終端へ着いていたときに使う。所有は、セッションの終わりの <see cref="CompleteAsync"/> が手放す。</remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ownerGeneration">控えた所有の世代。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>記録が終わると完了するタスク。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有を失っていたとき。何も書かない。</exception>
    public async Task RecordIfActiveAsync(ICoreUnitOfWork uow, Guid executionId, long ownerGeneration, CancellationToken ct)
    {
        var check = await terminalWriteGuard.CheckAsync(uow, executionId, ownerGeneration, ct).ConfigureAwait(false);
        if (check.Decision is ExecutionTerminalWriteDecision.WriteTerminal)
            await RecordAsync(uow, executionId, ownerGeneration, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 終端を記録する。呼び出し元が、同じトランザクションで終端の前の確かめ（<see cref="ExecutionTerminalWriteGuard"/>）を済ませ、書いてよいと分かっていること。
    /// </summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ownerGeneration">確かめた所有の世代。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>書いた終端の投影 status。</returns>
    /// <exception cref="ExecutionOwnershipLostException">Engine から外れていたとき。</exception>
    /// <exception cref="InvalidOperationException">Engine が終端でないとき。</exception>
    public async Task<string> RecordAsync(ICoreUnitOfWork uow, Guid executionId, long ownerGeneration, CancellationToken ct)
    {
        var (status, checkpoint) = ExportTerminal(executionId);
        await RecordStatusAsync(uow, executionId, status, ct).ConfigureAwait(false);
        await SaveCheckpointAsync(uow, executionId, ownerGeneration, checkpoint, ct).ConfigureAwait(false);
        await NotifyParentAsync(uow, executionId, status, checkpoint, ct).ConfigureAwait(false);
        return status;
    }

    /// <summary>
    /// 所有を持たない同期の経路で、Engine の終端を記録する。グラフも書き、Checkpoint の行を消す。
    /// </summary>
    /// <remarks>
    /// 所有が無いと、終端の Checkpoint を世代の条件付きで保存できない。グラフを追いつかせる元が無いので、同じトランザクションで書く。
    /// 終端を書いてよいかは見ない。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>書いた終端の投影 status。</returns>
    /// <exception cref="ExecutionOwnershipLostException">Engine から外れていたとき。</exception>
    /// <exception cref="InvalidOperationException">Engine が終端でないとき。</exception>
    public async Task<string> RecordUnownedAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
    {
        var (status, checkpoint) = ExportTerminal(executionId);
        var graphJson = engine.ExportExecutionGraph(executionId.ToString());
        await RecordWithGraphAsync(uow, executionId, status, graphJson, ct).ConfigureAwait(false);
        await checkpointStore.DeleteAsync(uow, executionId, ct).ConfigureAwait(false);
        await NotifyParentAsync(uow, executionId, status, checkpoint, ct).ConfigureAwait(false);
        return status;
    }

    /// <summary>
    /// 実行の状態を終端にし、グラフを書き、待機を消す。Engine に載っていない実行の終端で使う。
    /// </summary>
    /// <remarks>Checkpoint の削除と親への通知は、呼び出し元が同じトランザクションで行う。終端を書いてよいかも、呼び出し元が先に確かめる。</remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="status">書く終端の投影 status。</param>
    /// <param name="graphJson">最後の実行グラフ JSON。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>書き込みが終わると完了するタスク。</returns>
    public async Task RecordWithGraphAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        string status,
        string graphJson,
        CancellationToken ct)
    {
        await executions.WriteTerminalStatusAndGraphAsync(uow, executionId, status, graphJson, ct).ConfigureAwait(false);
        await ClearWaitsAsync(uow, executionId, ct).ConfigureAwait(false);
    }

    /// <summary>実行の状態を終端にし、待機を消す。グラフは書かない。</summary>
    /// <remarks>Checkpoint の削除と親への通知は、呼び出し元が同じトランザクションで行う。終端を書いてよいかも、呼び出し元が先に確かめる。</remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="status">書く終端の投影 status。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>書き込みが終わると完了するタスク。</returns>
    public async Task RecordStatusAsync(ICoreUnitOfWork uow, Guid executionId, string status, CancellationToken ct)
    {
        await executions.WriteTerminalStatusAsync(uow, executionId, status, ct).ConfigureAwait(false);
        await ClearWaitsAsync(uow, executionId, ct).ConfigureAwait(false);
    }

    private async Task ClearWaitsAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
    {
        await executionCursors.DeleteAsync(uow, executionId, ct).ConfigureAwait(false);
        await executionWaits.ReplaceWaitsAsync(uow, executionId, [], ct).ConfigureAwait(false);
    }

    /// <summary>分岐の子なら、終端と枝が書いた値を親へ知らせる。</summary>
    private async Task NotifyParentAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        string status,
        ExecutionRuntimeCheckpoint checkpoint,
        CancellationToken ct)
    {
        if (forkChildCoordinator is null)
            return;

        var (outputJson, statesJson, varsJson) = SerializeBranchContext(checkpoint);
        await forkChildCoordinator
            .NotifyChildTerminalAsync(uow, executionId, status, outputJson, statesJson, varsJson, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 終端に着いた Engine を降ろす前の仕上げ。まだ記録していなければ記録し、終端の Checkpoint を最後の断面にして、所有を手放す。
    /// </summary>
    /// <remarks>
    /// <para>Cancel の記録の後に、動いていた Action のノードが完了することがある。記録済みでも Checkpoint を取り直すのは、その完了を最後のグラフに入れるため。</para>
    /// <para>DB の終端が Engine の終端と違うときは、Checkpoint を取り直さない。先に書かれた終端のグラフを、違う結果のグラフで上書きしないため。
    /// 保存の連番が 0 の行も取り直さない。終端の後始末が済んだ後に別の所有の獲得が作り直した行で、自分が記録したものではない。</para>
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ownerGeneration">控えた所有の世代。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>仕上げが終わると完了するタスク。実行の行が無いか、後始末まで済んでいれば何も書かない。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有を失っていたとき。何も書かない。</exception>
    public async Task CompleteAsync(ICoreUnitOfWork uow, Guid executionId, long ownerGeneration, CancellationToken ct)
    {
        var check = await terminalWriteGuard.TryCheckAsync(uow, executionId, ownerGeneration, ct).ConfigureAwait(false);
        if (check is not { } found || found.Decision is ExecutionTerminalWriteDecision.AlreadyTerminalReleased)
            return;

        switch (found.Decision)
        {
            case ExecutionTerminalWriteDecision.WriteTerminal:
                await RecordAsync(uow, executionId, ownerGeneration, ct).ConfigureAwait(false);
                break;
            case ExecutionTerminalWriteDecision.AlreadyTerminalOwned:
                var (status, checkpoint) = ExportTerminal(executionId);
                if (string.Equals(status, found.Status, StringComparison.Ordinal)
                    && await HoldsRecordedCheckpointAsync(uow, executionId, ct).ConfigureAwait(false))
                {
                    await SaveCheckpointAsync(uow, executionId, ownerGeneration, checkpoint, ct).ConfigureAwait(false);
                }

                break;
            default:
                throw new InvalidOperationException($"Unsupported terminal write decision: {found.Decision}");
        }

        await checkpointStore.TryClearOwnershipAsync(uow, executionId, ownerGeneration, ct).ConfigureAwait(false);
    }

    /// <summary>残っている行が、終端の記録が保存したものか（保存の連番が 1 以上か）。</summary>
    private async Task<bool> HoldsRecordedCheckpointAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct) =>
        await checkpointStore.GetByExecutionIdAsync(uow, executionId, ct).ConfigureAwait(false) is { CheckpointSeq: > 0 };

    /// <summary>Engine の終端の断面を取り、書く状態もその断面から決める。</summary>
    private (string Status, ExecutionRuntimeCheckpoint Checkpoint) ExportTerminal(Guid executionId)
    {
        if (engine.ExportCheckpoint(executionId.ToString()) is not { } checkpoint)
        {
            throw new ExecutionOwnershipLostException(
                $"The engine no longer holds execution '{executionId:D}' while its terminal state is recorded.");
        }

        return checkpoint.IsTerminal
            ? (checkpoint.ToProjectionStatus(), checkpoint)
            : throw new InvalidOperationException($"Execution '{executionId:D}' is not terminal in the engine.");
    }

    /// <summary>終端の Checkpoint を世代の条件付きで保存する。保存の連番が進むので、投影が追いつくまで遅れとして見える。</summary>
    private async Task SaveCheckpointAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long ownerGeneration,
        ExecutionRuntimeCheckpoint checkpoint,
        CancellationToken ct)
    {
        var saved = await checkpointStore
            .TryUpsertRuntimeWithGenerationAsync(
                uow,
                new ExecutionCheckpointRuntimeUpsert(
                    executionId,
                    ownerGeneration,
                    JsonSerializer.Serialize(checkpoint, JsonSerializerProfiles.CamelCase),
                    checkpoint.SchemaVersion,
                    DateTime.UtcNow),
                ct)
            .ConfigureAwait(false);
        if (!saved)
            throw ExecutionOwnershipLostException.ForGeneration(executionId, ownerGeneration);
    }

    /// <summary>分岐の子の終端の output と、子が書いた states / vars を JSON 文字列にする。</summary>
    /// <remarks>
    /// Fork 到達時に親から引き継いだだけの値は含めない。含めると Join で他の枝が書いた値を古い値で上書きし得る。
    /// vars は <c>[{ "path": [...], "value": ... }]</c> の配列にする。
    /// </remarks>
    private static (string? OutputJson, string? StatesJson, string? VarsJson) SerializeBranchContext(
        ExecutionRuntimeCheckpoint checkpoint)
    {
        var output = checkpoint.Context.WorkflowOutput;
        var outputJson = output is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) }
            ? output.Value.GetRawText()
            : null;
        var writes = WorkflowExecutionContext.ExportBranchWrites(checkpoint.Context);
        var statesJson = writes.States is { Count: > 0 }
            ? JsonSerializer.Serialize(writes.States, JsonSerializerProfiles.CamelCase)
            : null;
        var varsJson = writes.VarWrites is { Count: > 0 }
            ? JsonSerializer.Serialize(writes.VarWrites, JsonSerializerProfiles.CamelCase)
            : null;
        return (outputJson, statesJson, varsJson);
    }
}
