using Microsoft.Extensions.Logging;
using Statevia.Core.Application.Infrastructure;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Engine;
using System.Text.Json;

namespace Statevia.Core.Application.Services;

/// <summary>
/// Engine が終端に着いた実行の終端の記録（実行の状態・待機の削除・終端の Checkpoint・親への通知）を、1 つのトランザクションで書く。
/// </summary>
/// <remarks>
/// <para>Engine の終端は、終端のステップの保存（<see cref="RecordStepAsync"/>）が記録し、所有を持つ Worker のセッションが仕上げる。世代は、呼び出し元がセッションの中で控えた値を渡す。
/// グラフ（<c>execution_graph_snapshots</c>）は書かない。保存した終端の Checkpoint から、投影が書いて Checkpoint の行を消す。
/// 投影が失敗しても、実行の終端と親への通知は失われない。</para>
/// <para>「終端の実行に残る Checkpoint の行は、終端の Checkpoint だけ」を保つ。古い断面が残ると、追いつきが最後のグラフを古い内容で上書きする。
/// Engine を通さずに終端にする経路（開始前の Cancel、続けられない実行、合流の失敗、展開の上限）は、
/// 終端にした同じトランザクションで Checkpoint の行を消す。</para>
/// </remarks>
/// <param name="engine">実行エンジン。</param>
/// <param name="executions">実行の状態の書き込み。</param>
/// <param name="executionWaits">待機の削除。</param>
/// <param name="checkpointStore">終端の Checkpoint の保存と所有の解除。</param>
/// <param name="terminalWriteGuard">終端を書く前の確かめ。</param>
/// <param name="resumeRecorder">適用中の再開の記録。</param>
/// <param name="logger">構造化ログ。</param>
/// <param name="forkChildCoordinator">分岐の子の終端を親へ知らせる調整役（任意）。</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
internal sealed class ExecutionTerminalRecorder(
    IExecutionEngine engine,
    IExecutionRepository executions,
    IExecutionWaitRepository executionWaits,
    IExecutionCheckpointStore checkpointStore,
    ExecutionTerminalWriteGuard terminalWriteGuard,
    ExecutionResumeRecorder resumeRecorder,
    ILogger<ExecutionTerminalRecorder> logger,
    IForkChildExecutionCoordinator? forkChildCoordinator = null)
{
    /// <summary>
    /// 終端の前の確かめをし、まだ終端でなければ終端を記録する。所有は手放さない。
    /// </summary>
    /// <remarks>開始・再開・recovery・合流の記録のトランザクションで、Engine が先に終端へ着いていたときに使う。所有は、セッションの終わりの <see cref="CompleteAsync"/> が手放す。</remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ownerGeneration">控えた所有の世代。</param>
    /// <param name="checkpoint">Engine の終端の断面。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>記録が終わると完了するタスク。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有を失っていたとき。何も書かない。</exception>
    public async Task RecordIfActiveAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long ownerGeneration,
        ExecutionRuntimeCheckpoint checkpoint,
        CancellationToken ct)
    {
        var check = await terminalWriteGuard.CheckAsync(uow, executionId, ownerGeneration, ct).ConfigureAwait(false);
        if (check.Decision is ExecutionTerminalWriteDecision.WriteTerminal)
            await RecordCheckpointAsync(uow, executionId, ownerGeneration, checkpoint, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 終端のステップを、渡された断面で記録する。まだ終端でなければ終端を書き、既に自分が書いていれば、終端の Checkpoint を新しい断面にする。所有は手放さない。
    /// </summary>
    /// <remarks>
    /// <para>Cancel の記録の後に、動いていた Action のノードが完了することがある。記録済みでも Checkpoint を新しくするのは、その完了を最後のグラフに入れるため。</para>
    /// <para>DB の終端が断面の終端と違うときは、Checkpoint を書かない。先に書かれた終端のグラフを、違う結果のグラフで上書きしないため。
    /// 保存の連番が 0 の Checkpoint も書かない。終端の後始末が済んだ後に別の所有の獲得が作り直したもので、自分が記録したものではない。</para>
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ownerGeneration">控えた所有の世代。</param>
    /// <param name="checkpoint">終端の断面。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>まだ所有を持っていれば <see langword="true"/>。実行が無いか、後始末まで済んでいれば <see langword="false"/>（何も書かない）。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有を失っていたとき。何も書かない。</exception>
    public async Task<bool> RecordStepAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long ownerGeneration,
        ExecutionRuntimeCheckpoint checkpoint,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        var check = await terminalWriteGuard.TryCheckAsync(uow, executionId, ownerGeneration, ct).ConfigureAwait(false);
        switch (check)
        {
            case null or { Decision: ExecutionTerminalWriteDecision.AlreadyTerminalReleased }:
                return false;
            case { Decision: ExecutionTerminalWriteDecision.WriteTerminal }:
                await RecordCheckpointAsync(uow, executionId, ownerGeneration, checkpoint, ct).ConfigureAwait(false);
                return true;
            case { Decision: ExecutionTerminalWriteDecision.AlreadyTerminalOwned } found:
                if (string.Equals(checkpoint.ToProjectionStatus(), found.Status, StringComparison.Ordinal)
                    && await HoldsRecordedCheckpointAsync(uow, executionId, ct).ConfigureAwait(false))
                {
                    await SaveCheckpointAsync(uow, executionId, ownerGeneration, checkpoint, ct).ConfigureAwait(false);
                }

                return true;
            default:
                throw new InvalidOperationException($"Unsupported terminal write decision: {check.Value.Decision}");
        }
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
    public async Task<string> RecordAsync(ICoreUnitOfWork uow, Guid executionId, long ownerGeneration, CancellationToken ct) =>
        await RecordCheckpointAsync(uow, executionId, ownerGeneration, ExportTerminal(executionId), ct).ConfigureAwait(false);

    private async Task<string> RecordCheckpointAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long ownerGeneration,
        ExecutionRuntimeCheckpoint checkpoint,
        CancellationToken ct)
    {
        var status = checkpoint.ToProjectionStatus();
        await RecordStatusAsync(uow, executionId, status, ct).ConfigureAwait(false);
        await SaveCheckpointAsync(uow, executionId, ownerGeneration, checkpoint, ct).ConfigureAwait(false);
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
    /// 終端に着いた Engine を降ろす前の仕上げ。Engine の今の断面で終端の記録（<see cref="RecordStepAsync"/>）を確かめ直し、所有を手放す。
    /// </summary>
    /// <remarks>終端のステップは、保存先が既に記録している。ここで書くのは、ステップの外の例外で終端になり、保存先へ渡されなかったときだけ。</remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ownerGeneration">控えた所有の世代。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>仕上げが終わると完了するタスク。実行の行が無いか、後始末まで済んでいれば何も書かない。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有を失っていたとき。何も書かない。</exception>
    public async Task CompleteAsync(ICoreUnitOfWork uow, Guid executionId, long ownerGeneration, CancellationToken ct)
    {
        if (!await RecordStepAsync(uow, executionId, ownerGeneration, ExportTerminal(executionId), ct).ConfigureAwait(false))
            return;

        await checkpointStore.TryClearOwnershipAsync(uow, executionId, ownerGeneration, ct).ConfigureAwait(false);
    }

    /// <summary>残っている行が、終端の記録が保存したものか（保存の連番が 1 以上か）。</summary>
    private async Task<bool> HoldsRecordedCheckpointAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct) =>
        await checkpointStore.GetByExecutionIdAsync(uow, executionId, ct).ConfigureAwait(false) is { CheckpointSeq: > 0 };

    /// <summary>Engine の終端の断面を取る。</summary>
    private ExecutionRuntimeCheckpoint ExportTerminal(Guid executionId)
    {
        if (engine.ExportCheckpoint(executionId.ToString()) is not { } checkpoint)
        {
            throw new ExecutionOwnershipLostException(
                $"The engine no longer holds execution '{executionId:D}' while its terminal state is recorded.");
        }

        return checkpoint.IsTerminal
            ? checkpoint
            : throw new InvalidOperationException($"Execution '{executionId:D}' is not terminal in the engine.");
    }

    /// <summary>終端の Checkpoint を世代の条件付きで保存する。同じ断面が保存済みなら書かない。適用中の再開があれば、その記録も書く。</summary>
    private async Task SaveCheckpointAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long ownerGeneration,
        ExecutionRuntimeCheckpoint checkpoint,
        CancellationToken ct)
    {
        var upsert = new ExecutionCheckpointRuntimeUpsert(
            executionId,
            ownerGeneration,
            checkpoint.CheckpointSeq,
            JsonSerializer.Serialize(checkpoint, JsonSerializerProfiles.CamelCase),
            checkpoint.SchemaVersion,
            DateTime.UtcNow);
        var saved = await checkpointStore
            .TryUpsertRuntimeWithGenerationAsync(uow, upsert, ct)
            .ConfigureAwait(false);
        if (saved is ExecutionCheckpointSaveResult.OwnershipLost)
            throw ExecutionOwnershipLostException.ForGeneration(executionId, ownerGeneration);

        if (saved is ExecutionCheckpointSaveResult.Saved)
            logger.CheckpointWritten(upsert);

        await resumeRecorder.RecordIfClosedAsync(uow, executionId, checkpoint, ct).ConfigureAwait(false);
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
        var writes = WorkflowExecutionContext.ExportBranchWrites(checkpoint.Context, checkpoint.Graph);
        var statesJson = writes.States is { Count: > 0 }
            ? JsonSerializer.Serialize(writes.States, JsonSerializerProfiles.CamelCase)
            : null;
        var varsJson = writes.VarWrites is { Count: > 0 }
            ? JsonSerializer.Serialize(writes.VarWrites, JsonSerializerProfiles.CamelCase)
            : null;
        return (outputJson, statesJson, varsJson);
    }
}
