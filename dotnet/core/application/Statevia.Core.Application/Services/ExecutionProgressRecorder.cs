using Microsoft.Extensions.Logging;
using Statevia.Core.Application.Infrastructure;
using Statevia.Core.Engine.Abstractions;
using System.Text.Json;

namespace Statevia.Core.Application.Services;

/// <summary>終端でない実行の記録（実行の状態・待機・Checkpoint）を、参加中のトランザクションに書く。</summary>
/// <remarks>
/// <para>どの断面も同じ中身（状態・待機・Checkpoint）で保存する。Engine のステップごとの保存は <see cref="SaveStepAsync"/>、
/// 開始・再開・recovery・合流を Engine に適用した後の記録は <see cref="RecordProgressAsync"/>、実行を降ろす前の保存は <see cref="SaveAsync"/>。
/// 終端の記録は <see cref="ExecutionTerminalRecorder"/> が受け持つ。</para>
/// <para>グラフは書かない。呼び出し元がコミットの後に投影を積む。グラフの書き込みに失敗しても、実行の記録は失われない。</para>
/// <para>書くのは、断面を取る前に控えた所有の世代が DB と一致するときだけ。一致しなければ <see cref="ExecutionOwnershipLostException"/> で、トランザクション全体を戻す。</para>
/// <para><c>Running</c> の間は Checkpoint の行を消さない。行は所有の情報も持つので、消えると、所有を失ったのと見分けられず、保存の連番も 0 に戻る。</para>
/// <para>ロックの順序は <c>executions</c> → 所有の行。</para>
/// </remarks>
/// <param name="engine">断面を取る実行エンジン。</param>
/// <param name="ownership">Worker 所有トラッカー。</param>
/// <param name="executions">実行の状態の書き込み。</param>
/// <param name="executionWaits">待機の書き込み。</param>
/// <param name="checkpointStore">Checkpoint の保存と所有の確かめ。</param>
/// <param name="resumeRecorder">適用中の再開の記録。</param>
/// <param name="terminalRecorder">Engine が先に終端へ着いていたときの終端の記録。</param>
/// <param name="logger">構造化ログ。</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
internal sealed class ExecutionProgressRecorder(
    IExecutionEngine engine,
    ExecutionOwnershipTracker ownership,
    IExecutionRepository executions,
    IExecutionWaitRepository executionWaits,
    IExecutionCheckpointStore checkpointStore,
    ExecutionResumeRecorder resumeRecorder,
    ExecutionTerminalRecorder terminalRecorder,
    ILogger<ExecutionProgressRecorder> logger)
{
    /// <summary>所有を持つ Engine の 1 ステップを保存する。待機が変わったときだけ、待機も書く。</summary>
    /// <remarks>
    /// <para>待機が変わらず、適用中の再開も無ければ 1 文で書き終わるので、トランザクションの無いユニットオブワークで呼んでよい。
    /// 待機を書くとき（<paramref name="writeWaits"/>）と、適用中の再開があるときは、片方だけが残らないように、トランザクションの中で呼ぶ。</para>
    /// <para>書けなかったときだけ、実行の状態・所有・保存済みの連番を読んで理由を分ける。</para>
    /// </remarks>
    /// <param name="uow">ユニットオブワーク。</param>
    /// <param name="tenantId">実行のテナント ID。</param>
    /// <param name="progress">保存する断面。</param>
    /// <param name="writeWaits">待機も書くか。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>保存したか、書かなかった理由。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有を失っていたとき。何も書かない。</exception>
    /// <exception cref="InvalidOperationException">書けない理由が分からないとき（テナントの食い違いなど）。保存できたことにはしない。</exception>
    public async Task<ExecutionProgressResult> SaveStepAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        ExecutionProgress progress,
        bool writeWaits,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var step = new ExecutionStepSave(tenantId, CreateUpsert(progress));
        if (!await checkpointStore.TrySaveStepAsync(uow, step, ct).ConfigureAwait(false))
            return await ExplainUnsavedStepAsync(uow, progress, ct).ConfigureAwait(false);

        logger.CheckpointWritten(step.Checkpoint);
        if (writeWaits)
            await ReplaceWaitsAsync(uow, progress, ct).ConfigureAwait(false);

        await resumeRecorder.RecordIfClosedAsync(uow, progress.ExecutionId, progress.Checkpoint, ct).ConfigureAwait(false);
        return ExecutionProgressResult.Saved;
    }

    private async Task<ExecutionProgressResult> ExplainUnsavedStepAsync(
        ICoreUnitOfWork uow,
        ExecutionProgress progress,
        CancellationToken ct)
    {
        var status = await executions.LockAndGetStatusAsync(uow, progress.ExecutionId, ct).ConfigureAwait(false);
        if (status is null || ExecutionProjectionStatuses.IsTerminal(status))
            return ExecutionProgressResult.AlreadyTerminal;

        await EnsureOwnershipHeldAsync(uow, progress, ct).ConfigureAwait(false);
        var stored = await checkpointStore.GetByExecutionIdAsync(uow, progress.ExecutionId, ct).ConfigureAwait(false);
        if (stored is null || stored.CheckpointSeq < progress.Checkpoint.CheckpointSeq)
        {
            throw new InvalidOperationException(
                $"The step {progress.Checkpoint.CheckpointSeq} of execution '{progress.ExecutionId:D}' (generation {progress.OwnerGeneration}) was not saved.");
        }

        return ExecutionProgressResult.Stale;
    }

    /// <summary>実行の状態・待機・Checkpoint を書く。所有は手放さない。</summary>
    /// <remarks>待機は断面のものに置き換える。断面に無い待機は解決済みなので消える。</remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="progress">記録する断面。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>保存したか、書かなかった理由。</returns>
    /// <exception cref="ExecutionOwnershipLostException">控えた世代が DB と違うとき。</exception>
    public async Task<ExecutionProgressResult> SaveAsync(
        ICoreUnitOfWork uow,
        ExecutionProgress progress,
        CancellationToken ct)
    {
        if (!await executions.TryMarkRunningAsync(uow, progress.ExecutionId, ct).ConfigureAwait(false))
            return ExecutionProgressResult.AlreadyTerminal;

        var stored = await checkpointStore.GetByExecutionIdAsync(uow, progress.ExecutionId, ct).ConfigureAwait(false);
        if (IsStale(progress, stored))
        {
            // 保存しないときも確かめる。ほかの Worker が先へ進めた断面なら、呼び出し元の監査や冪等の記録も残さない。
            await EnsureOwnershipHeldAsync(uow, progress, ct).ConfigureAwait(false);
            return ExecutionProgressResult.Stale;
        }

        await SaveWaitsAndCheckpointAsync(uow, progress, ct).ConfigureAwait(false);
        return ExecutionProgressResult.Saved;
    }

    /// <summary>進行中の更新を、今の Engine の断面から書く。</summary>
    /// <remarks>
    /// 断面を取ってからコミットするまでに、ほかの保存に追い越されないように、呼び出し元は
    /// <see cref="ExecutionCheckpointService.EnterSaveGateAsync"/> に入ってから呼ぶ。
    /// まだ動いている断面なのに、入口の所有を手放していたら例外にする（この後のステップを保存できないため）。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="sessionGeneration">処理の入口で控えた所有の世代。控えていなければ null（載っている Engine の世代を使う）。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>何を書いたか。Engine に載っていなければ、何も書かずに <see cref="ExecutionProgressResult.NotLoaded"/>。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有を失っていたとき。</exception>
    public async Task<ExecutionProgressResult> RecordFromEngineAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long? sessionGeneration,
        CancellationToken ct)
    {
        var ownerGeneration = sessionGeneration ?? ownership.GetEngineGenerationOrNull(executionId);
        if (engine.ExportCheckpoint(executionId.ToString()) is not { } checkpoint)
            return ExecutionProgressResult.NotLoaded;

        var result = await RecordProgressAsync(
                uow,
                new ExecutionProgress(
                    executionId,
                    string.Empty,
                    checkpoint,
                    ownerGeneration ?? ownership.RequireEngineGeneration(executionId)),
                ct)
            .ConfigureAwait(false);
        if (result is ExecutionProgressResult.Saved && checkpoint.Phase is ExecutionPhase.Running)
            ownership.EnsureSessionStillOwned(executionId, sessionGeneration);

        return result;
    }

    /// <summary>Engine に適用した後の断面を記録する。終端なら終端を、そうでなければ状態・待機・Checkpoint を書く。</summary>
    /// <remarks>既に終端なら何も書かない。</remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="progress">記録する断面。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>何を書いたか。</returns>
    /// <exception cref="ExecutionOwnershipLostException">控えた世代が DB と違うとき。</exception>
    public async Task<ExecutionProgressResult> RecordProgressAsync(
        ICoreUnitOfWork uow,
        ExecutionProgress progress,
        CancellationToken ct)
    {
        if (!progress.Checkpoint.IsTerminal)
            return await SaveAsync(uow, progress, ct).ConfigureAwait(false);

        // 適用の途中で終端に着いた Engine。
        await terminalRecorder
            .RecordIfActiveAsync(uow, progress.ExecutionId, progress.OwnerGeneration, progress.Checkpoint, ct)
            .ConfigureAwait(false);
        return ExecutionProgressResult.AlreadyTerminal;
    }

    /// <summary>控えた世代の所有を、参加中のトランザクションでロックして確かめる。</summary>
    private async Task EnsureOwnershipHeldAsync(ICoreUnitOfWork uow, ExecutionProgress progress, CancellationToken ct)
    {
        if (await checkpointStore.TryLockOwnershipAsync(uow, progress.ExecutionId, progress.OwnerGeneration, ct).ConfigureAwait(false)
            is not ExecutionOwnershipLockResult.Held)
        {
            throw ExecutionOwnershipLostException.ForGeneration(progress.ExecutionId, progress.OwnerGeneration);
        }
    }

    /// <summary>保存済みの断面より古い断面か。古い断面で、新しい待機を消さない。</summary>
    /// <remarks>連番が同じなら同じ断面なので、古いとはみなさない（保存済みの待機で、実行を降ろすところまで進める）。</remarks>
    private bool IsStale(ExecutionProgress progress, ExecutionCheckpointDocument? storedDocument)
    {
        if (storedDocument is null || storedDocument.CheckpointSeq <= progress.Checkpoint.CheckpointSeq)
            return false;

        logger.SkipStaleCheckpointPersist(
            progress.ExecutionId,
            progress.NodeId,
            storedDocument.CheckpointSeq,
            progress.Checkpoint.CheckpointSeq);
        return true;
    }

    private async Task SaveWaitsAndCheckpointAsync(
        ICoreUnitOfWork uow,
        ExecutionProgress progress,
        CancellationToken ct)
    {
        // ステップごとの保存は、最後に保存した待機と比べて書くかを決める。ここで先の断面の待機を書くので、控えを捨てる。
        ownership.SetSavedStep(progress.ExecutionId, progress.OwnerGeneration, savedStep: null);

        await ReplaceWaitsAsync(uow, progress, ct).ConfigureAwait(false);
        var upsert = CreateUpsert(progress);
        var saved = await checkpointStore
            .TryUpsertRuntimeWithGenerationAsync(uow, upsert, ct)
            .ConfigureAwait(false);
        if (saved is ExecutionCheckpointSaveResult.OwnershipLost)
            throw ExecutionOwnershipLostException.ForGeneration(progress.ExecutionId, progress.OwnerGeneration);

        if (saved is ExecutionCheckpointSaveResult.Saved)
            logger.CheckpointWritten(upsert);

        await resumeRecorder.RecordIfClosedAsync(uow, progress.ExecutionId, progress.Checkpoint, ct).ConfigureAwait(false);
    }

    private Task ReplaceWaitsAsync(ICoreUnitOfWork uow, ExecutionProgress progress, CancellationToken ct) =>
        executionWaits.ReplaceWaitsAsync(
            uow,
            progress.ExecutionId,
            CheckpointWaitRows.Create(progress.ExecutionId, progress.Checkpoint, DateTime.UtcNow),
            ct);

    private ExecutionCheckpointRuntimeUpsert CreateUpsert(ExecutionProgress progress) =>
        new(
            progress.ExecutionId,
            progress.OwnerGeneration,
            progress.Checkpoint.CheckpointSeq,
            JsonSerializer.Serialize(progress.Checkpoint, JsonSerializerProfiles.CamelCase),
            progress.Checkpoint.SchemaVersion,
            DateTime.UtcNow)
        {
            ResetsRestoreCount = ownership.HasProgressedSinceRestore(progress.ExecutionId, progress.Checkpoint)
        };

}

/// <summary>記録する Engine の断面。</summary>
/// <param name="ExecutionId">実行 ID。</param>
/// <param name="NodeId">記録のきっかけになったノード ID（ログ用）。無ければ空。</param>
/// <param name="Checkpoint">Engine から取った断面。</param>
/// <param name="OwnerGeneration">Engine を動かした所有の世代。断面を取る前に控える。</param>
internal sealed record ExecutionProgress(
    Guid ExecutionId,
    string NodeId,
    ExecutionRuntimeCheckpoint Checkpoint,
    long OwnerGeneration);

/// <summary>終端でない実行の記録の結果。</summary>
internal enum ExecutionProgressResult
{
    /// <summary>実行が終端なので、待機と Checkpoint を書かなかった。Engine が先に終端へ着いていて、終端を記録したときも含む。</summary>
    AlreadyTerminal = 0,

    /// <summary>より進んだ断面が保存済みなので、待機と Checkpoint を書かなかった。</summary>
    Stale = 1,

    /// <summary>実行の状態と Checkpoint（変わっていれば待機も）を保存した。</summary>
    Saved = 2,

    /// <summary>Engine に載っていないので、何も書かなかった。</summary>
    NotLoaded = 3
}
