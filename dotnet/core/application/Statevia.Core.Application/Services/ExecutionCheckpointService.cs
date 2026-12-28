using Microsoft.Extensions.Logging;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Application.Services;

/// <summary>
/// 実行 runtime checkpoint の永続化と Unload / KeepLoaded、世代フェンス。
/// </summary>
/// <remarks>
/// <para><see cref="ExecutionService"/> Facade から委譲される。HTTP / Worker 契約は変更しない。</para>
/// <para>同一実行の Persist+Unload は <see cref="PerExecutionGate"/> で直列化し、古い Fork Unload の上書きを防ぐ。</para>
/// <para>記録（実行の状態・待機・Checkpoint）は <see cref="ExecutionProgressRecorder"/> に任せ、ここは所有の解除と Engine の Unload を受け持つ。グラフは書かず、保存の後に投影を積む。</para>
/// </remarks>
/// <param name="engine">実行エンジン。</param>
/// <param name="checkpointStore">runtime checkpoint 永続化。</param>
/// <param name="ownership">Worker 所有トラッカー。</param>
/// <param name="executor">トランザクション実行。</param>
/// <param name="projection">投影オーケストレータ。</param>
/// <param name="logger">構造化ログ。</param>
/// <param name="progressRecorder">実行の状態・待機・Checkpoint の記録。</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
internal sealed class ExecutionCheckpointService(
    IExecutionEngine engine,
    IExecutionCheckpointStore checkpointStore,
    ExecutionOwnershipTracker ownership,
    ICoreTransactionExecutor executor,
    ExecutionProjectionOrchestrator projection,
    ILogger<ExecutionCheckpointService> logger,
    ExecutionProgressRecorder progressRecorder)
{
    /// <summary>同じ実行の「保存して降ろす」処理と、所有の獲得を 1 つずつに並べるゲート。</summary>
    /// <remarks>
    /// 古い Fork 展開の断面で、新しい待機の断面を上書きしない。
    /// 保存の途中で同じ Worker が所有を取り直すと、世代が合わずに保存が捨てられ、やり直されないので、獲得もこのゲートの中で行う。
    /// </remarks>
    private static readonly PerExecutionGate SaveGate = new();

    /// <summary>保存して降ろす処理と重ならないように、所有の獲得の前に入る。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>破棄するとゲートから抜ける。</returns>
    public static Task<IDisposable> EnterSaveGateAsync(Guid executionId, CancellationToken ct) =>
        SaveGate.EnterAsync(executionId, ct);

    /// <summary>
    /// ステップ完了時に、待機と checkpoint を保存する（Unload しない）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 待機も物理 Join 待ちも無いときは書かない。
    /// 短寿命の同一 claim 終端では seed lease 行以上の runtime JSON 往復を作らない。
    /// </para>
    /// <para>所有中と、所有を手放した後に残った Engine は、その世代が DB と一致するときだけ保存する（一致しなければログのみ）。
    /// 世代が分からなければ、所有を獲得した Worker がまだいない実行だけ保存する。</para>
    /// <para>Engine ID が GUID でない、Engine に載っていない、または終端のときは何もしない。終端は Worker のセッションが記録する。</para>
    /// </remarks>
    /// <param name="stepCheckpoint">ステップの Checkpoint。休止する断面かの判定に使う（保存するのは、ゲートの中で取り直した断面）。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>保存が終わると完了するタスク。</returns>
    public async Task PersistCheckpointKeepLoadedAsync(ExecutionRuntimeCheckpoint stepCheckpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stepCheckpoint);
        var engineExecutionId = stepCheckpoint.ExecutionId;
        if (!Guid.TryParse(engineExecutionId, out var executionId))
        {
            logger.SkipKeepLoadedCheckpointInvalidExecutionId(engineExecutionId);
            return;
        }

        // 保存しない実行がほとんどなので、ゲートで待たせる前に、渡された断面で確かめる（Engine から取り直さない）。
        if (stepCheckpoint.IsTerminal
            || !await progressRecorder.IsPausePointAsync(executionId, stepCheckpoint, ct).ConfigureAwait(false))
        {
            return;
        }

        using var gate = await SaveGate.EnterAsync(executionId, ct).ConfigureAwait(false);
        var engineGeneration = ownership.GetEngineGenerationOrNull(executionId);
        if (engine.ExportCheckpoint(engineExecutionId) is not { IsTerminal: false } checkpoint)
            return;

        // 待つ間に Engine が先へ進んでいたら、進んだ断面で確かめ直す。休止しない断面は、次の休止まで保存しない。
        if (checkpoint.CheckpointSeq != stepCheckpoint.CheckpointSeq
            && !await progressRecorder.IsPausePointAsync(executionId, checkpoint, ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await executor.ExecuteReadCommittedAsync(
                (uow, innerCt) => progressRecorder.SavePauseAsync(
                    uow,
                    new ExecutionProgress(executionId, string.Empty, checkpoint, engineGeneration),
                    innerCt),
                ct).ConfigureAwait(false);
        }
        catch (ExecutionOwnershipLostException)
        {
            logger.KeepLoadedCheckpointRejectedByFencing(executionId);
        }
    }

    /// <summary>
    /// Wait 登録直後: チェックポイントを保存して Unload する。
    /// </summary>
    /// <remarks>
    /// Engine 辞書キーは <see cref="Guid.ToString()"/>（Start 時と同じ形式）を使う。
    /// Export できない場合は Warning を出し、Unload しない（インメモリ再開を維持する）。
    /// </remarks>
    /// <param name="executionId">Execution ID。Engine の辞書キーにも使う。</param>
    /// <returns>保存と Unload が終わると完了するタスク。</returns>
    /// <param name="nodeId">Wait ノード ID（ログ用）。</param>
    /// <param name="ct">キャンセル トークン。</param>
    public Task PersistCheckpointAndUnloadAsync(Guid executionId, string nodeId, CancellationToken ct) =>
        PersistCheckpointAndUnloadCoreAsync(executionId.ToString(), executionId, nodeId, ct);

    /// <summary>
    /// Engine 実行 ID 文字列を正としてチェックポイントを保存し Unload する。
    /// </summary>
    /// <param name="engineExecutionId">Engine に渡した実行 ID（辞書キー）。</param>
    /// <param name="nodeId">Wait ノード ID（ログ用）。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>保存と Unload が終わると完了するタスク。</returns>
    public Task PersistCheckpointAndUnloadByEngineIdAsync(
        string engineExecutionId,
        string nodeId,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineExecutionId);
        if (!Guid.TryParse(engineExecutionId, out var executionId))
        {
            logger.SkipCheckpointPersistInvalidExecutionId(engineExecutionId);
            return Task.CompletedTask;
        }

        return PersistCheckpointAndUnloadCoreAsync(engineExecutionId, executionId, nodeId, ct);
    }

    /// <summary>チェックポイント upsert ののち Engine から Unload する共通実装。</summary>
    private async Task PersistCheckpointAndUnloadCoreAsync(
        string engineExecutionId,
        Guid executionId,
        string nodeId,
        CancellationToken ct)
    {
        using var gate = await SaveGate.EnterAsync(executionId, ct).ConfigureAwait(false);
        await PersistCheckpointAndUnloadUnderGateAsync(engineExecutionId, executionId, nodeId, ct)
            .ConfigureAwait(false);
    }

    /// <summary>ゲート取得後の Persist + Unload 本体。</summary>
    private async Task PersistCheckpointAndUnloadUnderGateAsync(
        string engineExecutionId,
        Guid executionId,
        string nodeId,
        CancellationToken ct)
    {
        // Fork 展開の処理が遅れ、先に合流が始まることがある。子はもうそろっているので、待機として保存せず、所有も手放さない。
        if (ownership.IsJoining(executionId, nodeId))
        {
            logger.SkipForkExpansionPersistWhileJoining(executionId, nodeId);
            return;
        }

        // 断面を取る前に控える（取った後だと、控えた値より古いグラフになり得る）。
        var engineGeneration = ownership.GetEngineGenerationOrNull(executionId);
        var checkpoint = engine.ExportCheckpoint(engineExecutionId);
        if (checkpoint is null)
        {
            logger.ExportCheckpointNullSkipUnload(engineExecutionId, nodeId);
            return;
        }

        // ForkExpansion は fire-and-forget のため ExpandFork 完了が Join→decide より遅れることがある。
        // その遅延 Persist が空断面で Unload すると Wait 登録前／登録直後の decide を潰す（初回 Wait 到達不能）。
        if (IsForkExpansionUnloadObsolete(checkpoint, nodeId))
        {
            logger.SkipForkExpansionUnloadAlreadyProgressed(
                executionId,
                nodeId,
                checkpoint.ActiveStates.Count,
                checkpoint.PendingWaits.Count);
            return;
        }

        // 待機の登録の後に Cancel などで Engine が終端に着いていれば、待機として保存しない。
        // 終端の記録と Unload は、所有を持つ Worker のセッションが行う。
        if (checkpoint.IsTerminal || engine.GetSnapshot(engineExecutionId) is { IsTerminal: true })
            return;

        var (result, fenceLost, keepsEngine) = await SavePauseAndReleaseOwnershipAsync(
                new ExecutionProgress(executionId, nodeId, checkpoint, engineGeneration),
                ct)
            .ConfigureAwait(false);

        if (result is ExecutionProgressResult.Stale)
            return;

        if (result is ExecutionProgressResult.AlreadyTerminal)
        {
            // Engine も終端なら、終端の Checkpoint の仕上げと Unload を Worker のセッションに任せる。
            // Engine だけが動いているなら、終わった実行を進めないように降ろす。所有は Worker が処理の終わりに手放す。
            if (engine.GetSnapshot(engineExecutionId) is not { IsTerminal: true })
            {
                engine.AbortAndUnload(engineExecutionId);
                logger.UnloadAfterWaitAlreadyTerminal(executionId, nodeId);
            }

            return;
        }

        // 保存の間に Engine が先へ進んでいれば、所有も Engine も残す。世代不一致のときは他 Worker が正本なので破棄する。
        if (!fenceLost && keepsEngine)
            return;

        // fencing 喪失時もローカル所有と Engine は必ず破棄する（docs/concepts/durability.md）。
        // DB の owner 列は触らない: TryUpsert 失敗は世代不一致＝他 Worker が正本のまま残すため。
        // メモリだけ Clear するのは「このプロセスが所有を主張しなくなる」ための意図的な非対称である。
        // 保存の間に同じ Worker の別の work item が所有を取り直していたら、所有も Engine もその処理のものなので触らない。
        if (engineGeneration is { } clearedGeneration && !ownership.TryClear(executionId, clearedGeneration))
        {
            logger.SkipUnloadOwnershipReacquired(executionId, nodeId);
            return;
        }

        engine.AbortAndUnload(engineExecutionId);

        if (fenceLost)
        {
            logger.UnloadAfterWaitFencingLost(nodeId, executionId);
            return;
        }

        logger.CheckpointUnloadedAfterWait(executionId, nodeId);

        // 保存した Checkpoint のグラフを反映する。保存の前に作った古いグラフが後からコミットしても、これで保存した断面に戻る。
        await projection.EnqueueAfterSaveAsync(executionId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 休止を記録し、Engine を残さないなら、同じトランザクションで所有を手放す。
    /// </summary>
    /// <remarks>
    /// 所有を失っていれば <see cref="ExecutionOwnershipLostException"/> でトランザクション全体が戻るので、fencing 喪失として返す。
    /// 所有を失った Worker が、新しい持ち主の進めた実行の記録を古い断面で上書きしないため。DB の所有は勝者側に残す。
    /// </remarks>
    /// <returns>記録の結果、fencing 喪失（このとき何も書かれていない）、Engine が先へ進んでいたので所有を手放さなかったか。</returns>
    private async Task<(ExecutionProgressResult Result, bool FenceLost, bool KeepsEngine)> SavePauseAndReleaseOwnershipAsync(
        ExecutionProgress progress,
        CancellationToken ct)
    {
        try
        {
            return await executor.ExecuteReadCommittedAsync(
                async (uow, innerCt) =>
                {
                    var result = await progressRecorder.SavePauseAsync(uow, progress, innerCt).ConfigureAwait(false);
                    if (result is not ExecutionProgressResult.Paused)
                        return (result, false, false);

                    // Engine を残すなら、持ち主も残す。動いているのに持ち主がいないと、ほかの Worker が引き継げてしまう。
                    var keepsEngine = ShouldKeepEngine(progress.ExecutionId, progress.NodeId);
                    if (!keepsEngine && progress.OwnerGeneration is { } generation)
                    {
                        await checkpointStore.TryClearOwnershipAsync(uow, progress.ExecutionId, generation, innerCt)
                            .ConfigureAwait(false);
                    }

                    return (result, false, keepsEngine);
                },
                ct).ConfigureAwait(false);
        }
        catch (ExecutionOwnershipLostException)
        {
            return (ExecutionProgressResult.Paused, true, false);
        }
    }

    /// <summary>
    /// 保存の間に Engine が Fork 展開より先へ進んだか、既に降ろされていて、Engine と所有を残すか。
    /// </summary>
    /// <remarks>
    /// 開始時の Export では空でも、トランザクション中に Join と次 Wait が進む。
    /// そのエンジンを破棄しない。既に Wait が無い Join 済み実行を decide まで進める修復はしない。
    /// Export が null のとき（既に破棄済み）も、所有と Engine に触らない。
    /// 所有を外す前に、同じトランザクションの中で判定する。
    /// </remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="nodeId">Persist 要求元の Fork ノード ID。</param>
    /// <returns>Engine と所有を残すとき true。</returns>
    private bool ShouldKeepEngine(Guid executionId, string nodeId)
    {
        var engineExecutionId = executionId.ToString();
        var latest = engine.ExportCheckpoint(engineExecutionId);
        if (latest is null)
        {
            logger.ExportCheckpointNullSkipUnload(engineExecutionId, nodeId);
            return true;
        }

        if (!IsForkExpansionUnloadObsolete(latest, nodeId))
            return false;

        logger.SkipForkExpansionUnloadAlreadyProgressed(
            executionId,
            nodeId,
            latest.ActiveStates.Count,
            latest.PendingWaits.Count);
        return true;
    }

    /// <summary>
    /// 永続済み断面より incoming が遅れているか（古い Fork Unload の上書き防止）。
    /// </summary>
    /// <remarks>
    /// <para>実行グラフのノードは追記だけで増えるので、ノード数を進み具合の第一の目安にする。
    /// incoming のほうがノードが多ければ、保存済みの断面より後に Export した断面であり、遅れていない。</para>
    /// <para>ノード数が同じときだけ、待機の有無で見分ける。保存済みに durable な待機があり、incoming に待機も実行中の State も無ければ、
    /// 待機の登録より前に Export した Fork 展開の断面とみなす。
    /// 循環で同じ Fork を 2 回訪れたときの 2 回目の Fork 展開は、1 回目の合流の後の待機を再開して進んだ断面なので、
    /// ノードが増えており、この判定に入らない（入ると保存が飛ばされ、2 回目の合流が起きない）。</para>
    /// <para>単体テストから到達するため internal。</para>
    /// </remarks>
    /// <param name="incoming">これから保存するチェックポイント。</param>
    /// <param name="stored">保存済みのチェックポイント。</param>
    /// <returns>incoming が終端でなく、ノード数が少ないか、ノード数が同じで stored にある durable な待機が incoming で消えて実行中の State も無ければ <see langword="true"/>。</returns>
    internal static bool IsRuntimeCheckpointLessAdvanced(
        ExecutionRuntimeCheckpoint incoming,
        ExecutionRuntimeCheckpoint stored)
    {
        if (incoming.IsTerminal)
            return false;

        if (incoming.Graph.Nodes.Count != stored.Graph.Nodes.Count)
            return incoming.Graph.Nodes.Count < stored.Graph.Nodes.Count;

        // stored に durable Wait があり、incoming が Fork 待ち相当（active/wait 空）なら古い。
        return stored.PendingWaits.Count > 0
            && incoming.PendingWaits.Count == 0
            && incoming.ActiveStates.Count == 0;
    }

    /// <summary>
    /// Fork 展開後の Persist が、当該 Fork より先の Join / Wait 進行後に遅延したか。
    /// </summary>
    /// <remarks>
    /// <para>
    /// Hosted では <c>NotifyForkExpansion</c> が非同期のため、子完了→Join→decide が
    /// <c>ExpandFork</c> 完了より先に進みうる。その場合の Unload は decide Wait を失わせる。
    /// </para>
    /// <para>
    /// 復元では Fork 展開の通知は出ないので、対象は最初の展開の処理が遅れたときだけである。この遅れた Persist が Join → 後続 State の途中で Running の断面を書いて
    /// Unload すると、後続の完了（Execution の Completed）が投影されずに失われる。
    /// </para>
    /// <para>
    /// Fork 展開の要求元は、ノード種別ではなく「<paramref name="nodeId"/> のノードが完了済みか」で見分ける。
    /// Fork の元 State は初期 State（種別 Start）や Wait でもよく、種別は Fork に限らない。
    /// Fork 展開の通知は元ノードの完了後にだけ出る。Wait Suspend や復旧の Persist は未完了の Wait ノードで呼ばれるので、常に false。
    /// </para>
    /// <para>
    /// Persist 開始時と、DB 書き込み後の Unload 直前の両方で評価する。
    /// 条件が true でも、欠落した次 Wait を断面へ足すことはしない。
    /// </para>
    /// <para>単体テストから到達するため internal。</para>
    /// </remarks>
    /// <param name="checkpoint">Export 直後の断面。</param>
    /// <param name="nodeId">Persist 要求元のノード ID（Fork 展開時は Fork の元ノード）。</param>
    /// <returns>Unload をスキップすべきなら true。</returns>
    internal static bool IsForkExpansionUnloadObsolete(
        ExecutionRuntimeCheckpoint checkpoint,
        string nodeId)
    {
        var forkNode = checkpoint.Graph.Nodes
            .FirstOrDefault(n =>
                string.Equals(n.NodeId, nodeId, StringComparison.Ordinal)
                && n.CompletedAt is not null);
        if (forkNode is null)
            return false;

        // Join 後の decide 実行中、または durable Wait 登録済みなら SuspendHandler に委ねる。
        if (checkpoint.ActiveStates.Count > 0 || checkpoint.PendingWaits.Count > 0)
            return true;

        // この Fork 到達以降に Join が完了していれば、子待ち Unload の窓は閉じている。
        return checkpoint.Graph.Nodes.Any(n =>
            string.Equals(n.NodeType, "Join", StringComparison.OrdinalIgnoreCase)
            && n.StartedAt >= forkNode.StartedAt
            && (string.Equals(n.Fact, "Joined", StringComparison.OrdinalIgnoreCase)
                || n.CompletedAt is not null));
    }

}
