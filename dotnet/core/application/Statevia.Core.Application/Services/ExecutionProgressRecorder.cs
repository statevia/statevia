using Microsoft.Extensions.Logging;
using Statevia.Core.Application.Infrastructure;
using Statevia.Core.Engine.Abstractions;
using System.Text.Json;

namespace Statevia.Core.Application.Services;

/// <summary>終端でない実行の記録（実行の状態・待機・Checkpoint）を、参加中のトランザクションに書く。</summary>
/// <remarks>
/// <para>操作は 2 つ。「休止」（<see cref="SavePauseAsync"/>）は、待機か分岐の合流待ちの断面を保存する。
/// 「進行中の更新」（<see cref="RecordProgressAsync"/>）は、開始・再開・recovery・合流を Engine に適用した後の記録で、休止する断面なら休止として保存する。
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
/// <param name="terminalRecorder">Engine が先に終端へ着いていたときの終端の記録。</param>
/// <param name="logger">構造化ログ。</param>
/// <param name="forkChildCoordinator">分岐の合流待ちの判定（任意）。</param>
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
    ExecutionTerminalRecorder terminalRecorder,
    ILogger<ExecutionProgressRecorder> logger,
    IForkChildExecutionCoordinator? forkChildCoordinator = null)
{
    /// <summary>再開の起点として保存する断面か。待機があるか、分岐の子の終わりを待っているとき。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="checkpoint">Engine から取った断面。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>保存するなら <see langword="true"/>。</returns>
    public async Task<bool> IsPausePointAsync(Guid executionId, ExecutionRuntimeCheckpoint checkpoint, CancellationToken ct) =>
        checkpoint.PendingWaits.Count > 0
        || (forkChildCoordinator is not null
            && await forkChildCoordinator.HasPendingPhysicalJoinBranchesAsync(executionId, ct).ConfigureAwait(false));

    /// <summary>休止: 実行の状態・待機・Checkpoint を書く。所有は手放さない。</summary>
    /// <remarks>待機は断面のものに置き換える。断面に無い待機は解決済みなので消える。</remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="progress">記録する断面。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>保存したか、書かなかった理由。</returns>
    /// <exception cref="ExecutionOwnershipLostException">控えた世代が DB と違うとき。世代が分からず、所有を獲得した Worker がいた実行のときも。</exception>
    public async Task<ExecutionProgressResult> SavePauseAsync(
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

        await SaveWaitsAndCheckpointAsync(uow, progress, stored, ct).ConfigureAwait(false);
        return ExecutionProgressResult.Paused;
    }

    /// <summary>休止のうち、実行の行を同じトランザクションで足したばかりの開始で使う。待機と Checkpoint だけを書く。</summary>
    /// <remarks>実行の状態は、呼び出し元が行と一緒に書いている。新しい実行なので、終端・古い断面・ほかの持ち主は確かめない。</remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="progress">記録する断面。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>保存が終わると完了するタスク。</returns>
    public Task SaveNewExecutionPauseAsync(ICoreUnitOfWork uow, ExecutionProgress progress, CancellationToken ct) =>
        SaveWaitsAndCheckpointAsync(uow, progress, stored: null, ct);

    /// <summary>進行中の更新を、今の Engine の断面から書く。</summary>
    /// <remarks>
    /// 断面を取ってからコミットするまでに、ほかの保存に追い越されないように、呼び出し元は
    /// <see cref="ExecutionCheckpointService.EnterSaveGateAsync"/> に入ってから呼ぶ。
    /// 休止しない断面なのに、入口の所有を手放していたら例外にする（この後の終端を記録できないため）。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="source">処理の入口で控えた所有。所有を持たない経路は null。</param>
    /// <param name="resolvedWaitNodeId">再開で解けた待機のノード ID。無ければ null。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>何を書いたか。Engine に載っていなければ、何も書かずに <see cref="ExecutionProgressResult.NotLoaded"/>。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有を失っていたとき。再開した待機が、Engine でまだ終わっていないとき（保存済みの断面からやり直させる）。</exception>
    public async Task<ExecutionProgressResult> RecordFromEngineAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        ExecutionGraphSource? source,
        string? resolvedWaitNodeId,
        CancellationToken ct)
    {
        var ownerGeneration = source?.OwnerGeneration ?? ownership.GetEngineGenerationOrNull(executionId);
        if (engine.ExportCheckpoint(executionId.ToString()) is not { } checkpoint)
            return ExecutionProgressResult.NotLoaded;

        // 再開した待機がまだ終わっていない（Engine の実行の枠が空かないときなど）。適用済みと記録して降ろすと、再開が失われる。
        if (resolvedWaitNodeId is not null && !checkpoint.IsTerminal && HasPendingWait(checkpoint, resolvedWaitNodeId))
            throw ResumeNotSaved(executionId, resolvedWaitNodeId);

        var isPausePoint = !checkpoint.IsTerminal
            && await IsPausePointAsync(executionId, checkpoint, ct).ConfigureAwait(false);
        var result = await RecordProgressAsync(
                uow,
                new ExecutionProgress(executionId, resolvedWaitNodeId ?? string.Empty, checkpoint, ownerGeneration),
                isPausePoint,
                resolvedWaitNodeId,
                ct)
            .ConfigureAwait(false);
        if (result is ExecutionProgressResult.Running)
            ownership.EnsureSessionStillOwned(executionId, source);

        return result;
    }

    /// <summary>再開を適用した Engine が既に降りていたとき、その先の断面が保存されているかを確かめる。</summary>
    /// <remarks>
    /// 待機に着いた側が保存して降ろしたのなら、その保存を正とし、状態は書き直さない。
    /// 保存済みの Checkpoint がまだ同じ待機を持っていれば、再開した結果はどこにも残っていない。
    /// そのまま適用済みと記録すると再開が失われるので、例外にして、保存済みの断面からやり直させる。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="waitNodeId">再開した待機のノード ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>確認が終わると完了するタスク。</returns>
    /// <exception cref="ExecutionOwnershipLostException">再開の結果が保存されていないとき。</exception>
    public async Task EnsureResumeSavedAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        string waitNodeId,
        CancellationToken ct)
    {
        var document = await checkpointStore.GetByExecutionIdAsync(uow, executionId, ct).ConfigureAwait(false);
        if (document is not null
            && ExecutionEngineSession.TryParseRuntimeCheckpoint(document.CheckpointJson, out var stored, out _)
            && HasPendingWait(stored, waitNodeId))
        {
            throw ResumeNotSaved(executionId, waitNodeId);
        }
    }

    private static bool HasPendingWait(ExecutionRuntimeCheckpoint checkpoint, string waitNodeId) =>
        checkpoint.PendingWaits.Any(wait => string.Equals(wait.NodeId, waitNodeId, StringComparison.OrdinalIgnoreCase));

    private ExecutionOwnershipLostException ResumeNotSaved(Guid executionId, string waitNodeId)
    {
        logger.AppliedResumeNotSaved(executionId, waitNodeId);
        return new ExecutionOwnershipLostException(
            $"The resume of execution '{executionId:D}' is not reflected in a saved state yet; it must be applied again.");
    }

    /// <summary>進行中の更新: Engine に適用した後の状態を書き、解けた待機を消す。</summary>
    /// <remarks>
    /// Engine が先に終端へ着いていれば、代わりに終端を記録する。既に終端なら何も書かない。
    /// 休止する断面なら <see cref="SavePauseAsync"/> で保存する。そうでなければ、所有を確かめるだけで Checkpoint は前の断面のまま残す
    /// （途中で止まったら、最後に保存した断面からやり直す）。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="progress">記録する断面。</param>
    /// <param name="isPausePoint">休止する断面か（<see cref="IsPausePointAsync"/>）。</param>
    /// <param name="resolvedWaitNodeId">再開で解けた待機のノード ID。無ければ null。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>何を書いたか。</returns>
    /// <exception cref="ExecutionOwnershipLostException">控えた世代が DB と違うとき。</exception>
    public async Task<ExecutionProgressResult> RecordProgressAsync(
        ICoreUnitOfWork uow,
        ExecutionProgress progress,
        bool isPausePoint,
        string? resolvedWaitNodeId,
        CancellationToken ct)
    {
        if (progress.Checkpoint.IsTerminal)
        {
            await RecordTerminalAsync(uow, progress, ct).ConfigureAwait(false);
            return ExecutionProgressResult.AlreadyTerminal;
        }

        if (isPausePoint)
            return await SavePauseAsync(uow, progress, ct).ConfigureAwait(false);

        if (!await executions.TryMarkRunningAsync(uow, progress.ExecutionId, ct).ConfigureAwait(false))
            return ExecutionProgressResult.AlreadyTerminal;

        if (resolvedWaitNodeId is not null)
        {
            await executionWaits.DeleteByNodeIdAsync(uow, progress.ExecutionId, resolvedWaitNodeId, ct)
                .ConfigureAwait(false);
        }

        await EnsureOwnershipHeldAsync(uow, progress, ct).ConfigureAwait(false);
        return ExecutionProgressResult.Running;
    }

    /// <summary>控えた世代の所有を、参加中のトランザクションでロックして確かめる。世代の無い経路では何もしない。</summary>
    private async Task EnsureOwnershipHeldAsync(ICoreUnitOfWork uow, ExecutionProgress progress, CancellationToken ct)
    {
        if (progress.OwnerGeneration is { } generation
            && await checkpointStore.TryLockOwnershipAsync(uow, progress.ExecutionId, generation, ct).ConfigureAwait(false)
                is not ExecutionOwnershipLockResult.Held)
        {
            throw ExecutionOwnershipLostException.ForGeneration(progress.ExecutionId, generation);
        }
    }

    /// <summary>適用の途中で終端に着いた Engine の終端を記録する。所有を持たない経路は、グラフごと書く。</summary>
    private async Task RecordTerminalAsync(ICoreUnitOfWork uow, ExecutionProgress progress, CancellationToken ct)
    {
        if (progress.OwnerGeneration is { } generation)
        {
            await terminalRecorder.RecordIfActiveAsync(uow, progress.ExecutionId, generation, ct).ConfigureAwait(false);
            return;
        }

        if (await executions.TryLockActiveAsync(uow, progress.ExecutionId, ct).ConfigureAwait(false))
            await terminalRecorder.RecordUnownedAsync(uow, progress.ExecutionId, ct).ConfigureAwait(false);
    }

    /// <summary>保存済みの断面より進んでいない断面か。古い断面で、新しい待機を消さない。</summary>
    private bool IsStale(ExecutionProgress progress, ExecutionCheckpointDocument? storedDocument)
    {
        if (storedDocument is null
            || !ExecutionEngineSession.TryParseRuntimeCheckpoint(storedDocument.CheckpointJson, out var stored, out _)
            || !ExecutionCheckpointService.IsRuntimeCheckpointLessAdvanced(progress.Checkpoint, stored))
        {
            return false;
        }

        logger.SkipStaleCheckpointPersist(
            progress.ExecutionId,
            progress.NodeId,
            stored.PendingWaits.Count,
            progress.Checkpoint.PendingWaits.Count,
            stored.Graph.Nodes.Count,
            progress.Checkpoint.Graph.Nodes.Count);
        return true;
    }

    private async Task SaveWaitsAndCheckpointAsync(
        ICoreUnitOfWork uow,
        ExecutionProgress progress,
        ExecutionCheckpointDocument? stored,
        CancellationToken ct)
    {
        await executionWaits
            .ReplaceWaitsAsync(
                uow,
                progress.ExecutionId,
                CheckpointWaitRows.Create(progress.ExecutionId, progress.Checkpoint, DateTime.UtcNow),
                ct)
            .ConfigureAwait(false);
        await SaveCheckpointAsync(uow, progress, stored, ct).ConfigureAwait(false);
    }

    private async Task SaveCheckpointAsync(
        ICoreUnitOfWork uow,
        ExecutionProgress progress,
        ExecutionCheckpointDocument? stored,
        CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(progress.Checkpoint, JsonSerializerProfiles.CamelCase);
        var updatedAt = DateTime.UtcNow;
        if (progress.OwnerGeneration is { } generation)
        {
            var saved = await checkpointStore
                .TryUpsertRuntimeWithGenerationAsync(
                    uow,
                    new ExecutionCheckpointRuntimeUpsert(
                        progress.ExecutionId,
                        generation,
                        json,
                        progress.Checkpoint.SchemaVersion,
                        updatedAt),
                    ct)
                .ConfigureAwait(false);
            if (!saved)
                throw ExecutionOwnershipLostException.ForGeneration(progress.ExecutionId, generation);

            return;
        }

        // どの世代の Engine か分からない断面で、所有を持つ Worker が書いた記録を上書きしない。持ち主が手放した後でも同じ。
        if (stored is { OwnerGeneration: > 0 })
            throw ExecutionOwnershipLostException.ForGeneration(progress.ExecutionId, stored.OwnerGeneration);

        await checkpointStore
            .UpsertAsync(
                uow,
                new ExecutionCheckpointDocument
                {
                    ExecutionId = progress.ExecutionId,
                    CheckpointJson = json,
                    SchemaVersion = progress.Checkpoint.SchemaVersion,
                    UpdatedAt = updatedAt
                },
                ct)
            .ConfigureAwait(false);
    }
}

/// <summary>記録する Engine の断面。</summary>
/// <param name="ExecutionId">実行 ID。</param>
/// <param name="NodeId">記録のきっかけになったノード ID（ログ用）。無ければ空。</param>
/// <param name="Checkpoint">Engine から取った断面。</param>
/// <param name="OwnerGeneration">Engine を動かした所有の世代。断面を取る前に控える。所有を持たない経路は null。</param>
internal sealed record ExecutionProgress(
    Guid ExecutionId,
    string NodeId,
    ExecutionRuntimeCheckpoint Checkpoint,
    long? OwnerGeneration);

/// <summary>終端でない実行の記録の結果。</summary>
internal enum ExecutionProgressResult
{
    /// <summary>実行が終端なので、待機と Checkpoint を書かなかった。Engine が先に終端へ着いていて、終端を記録したときも含む。</summary>
    AlreadyTerminal = 0,

    /// <summary>より進んだ断面が保存済みなので、待機と Checkpoint を書かなかった。</summary>
    Stale = 1,

    /// <summary>進行中の状態を書いた。Checkpoint は前の断面のまま。</summary>
    Running = 2,

    /// <summary>待機と Checkpoint を保存した。</summary>
    Paused = 3,

    /// <summary>Engine に載っていないので、何も書かなかった。</summary>
    NotLoaded = 4
}
