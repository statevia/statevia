using Microsoft.Extensions.Logging;
using Statevia.Core.Engine.Abstractions;
using System.Text.Json;

namespace Statevia.Core.Application.Services;

/// <summary>
/// 親 Physical Join の完了/失敗と子完了 Resume による Join 再評価。
/// </summary>
/// <remarks>
/// <para><see cref="ExecutionService"/> Facade / <see cref="ExecutionWaitEventService"/> から利用する。</para>
/// <para>展開・子 Wait 配送・EvaluateJoin 自体は既存の <see cref="IForkChildExecutionCoordinator"/> を利用する。</para>
/// </remarks>
/// <param name="engine">実行エンジン。</param>
/// <param name="executions">executions / snapshot 永続化。</param>
/// <param name="checkpointStore">runtime checkpoint。</param>
/// <param name="executor">トランザクション実行。</param>
/// <param name="engineSession">Engine Load / hydrate。</param>
/// <param name="projection">投影オーケストレータ。</param>
/// <param name="progressRecorder">合流を適用した後の、親の実行の記録。</param>
/// <param name="terminalRecorder">合流の失敗で親を終端にする記録。</param>
/// <param name="checkpointProjector">Checkpoint の行を消す前の、グラフへの反映。</param>
/// <param name="logger">構造化ログ。</param>
/// <param name="terminalWriteGuard">親を終端にする前の確かめ。</param>
/// <param name="ownership">Worker 所有トラッカー（親の所有の世代を控える）。</param>
/// <param name="forkChildCoordinator">Join 評価・展開協調（任意）。</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
internal sealed class ExecutionForkJoinCoordinator(
    IExecutionEngine engine,
    IExecutionRepository executions,
    IExecutionCheckpointStore checkpointStore,
    ICoreTransactionExecutor executor,
    ExecutionEngineSession engineSession,
    ExecutionProjectionOrchestrator projection,
    ExecutionProgressRecorder progressRecorder,
    ExecutionTerminalRecorder terminalRecorder,
    ExecutionCheckpointProjector checkpointProjector,
    ILogger<ExecutionForkJoinCoordinator> logger,
    ExecutionTerminalWriteGuard terminalWriteGuard,
    ExecutionOwnershipTracker ownership,
    IForkChildExecutionCoordinator? forkChildCoordinator = null)
{
    /// <summary>
    /// 同じ親の <c>child.completed</c> を、このプロセスの中で 1 つずつ処理させるゲート。
    /// </summary>
    /// <remarks>
    /// 引き継いだ Worker の複数のスロットが、同じ親の <c>child.completed</c> を同時に処理すると、
    /// 両方が親を Checkpoint から載せようとして後の 1 件が失敗し、両方が合流を進めようとする。
    /// 後の 1 件は、先の 1 件が合流を済ませてから Engine のグラフで合流済みと判断して何もせず終える。
    /// coordinator は scope ごとに作られるので、ゲートはプロセスで 1 つにする。
    /// </remarks>
    private static readonly PerExecutionGate ChildCompletedJoinGate = new();

    /// <summary>
    /// 物理子終端の予約 Resume を受け、親の Join を再評価する。Join 待ち中の親は Unload する。
    /// </summary>
    /// <remarks>
    /// <para>子が全部終わっていれば、親を Checkpoint から Engine に載せ、Engine の実行グラフで当該 Fork 訪問の合流が済んだかを判定する。
    /// 合流のステップは保存されるので、その後に Worker が止まっても、引き継いだ Worker は合流済みと分かり、保存した続きから進める。
    /// 合流を保存する前に止まっていれば、合流を進める。</para>
    /// <para>同じ親の呼び出しは、このプロセスの中で 1 つずつ動く（<see cref="ChildCompletedJoinGate"/>）。ゲートを待つ間に先の 1 件が
    /// 親を終端まで進めることがあるので、ゲートに入った後に親の行を読み直し、終端なら何もしない。</para>
    /// </remarks>
    /// <param name="parentExecutionId">親 execution。</param>
    /// <param name="execution">親の投影行。</param>
    /// <param name="forkNodeId">Resume payload の nodeId（Fork 到達インスタンス）。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>処理が終わると完了するタスク。</returns>
    public async Task HandleChildCompletedResumeAsync(
        Guid parentExecutionId,
        ExecutionRow execution,
        string forkNodeId,
        CancellationToken ct)
    {
        if (forkChildCoordinator is null)
            return;

        if (ExecutionProjectionStatuses.IsTerminal(execution.Status))
            return;

        // 載せ直しで所有を手放すことがあるので、グラフの出どころと所有は、Engine を載せる前に控える。
        var graphSource = projection.GetGraphSourceOrNull(parentExecutionId);
        using var gate = await ChildCompletedJoinGate.EnterAsync(parentExecutionId, ct).ConfigureAwait(false);
        var current = await executor.ExecuteReadOnlyAsync(
                (uow, innerCt) => executions.GetByIdAsync(uow, execution.TenantId, parentExecutionId, innerCt),
                ct)
            .ConfigureAwait(false);
        if (current is null || ExecutionProjectionStatuses.IsTerminal(current.Status))
            return;

        await HandleChildCompletedResumeUnderGateAsync(parentExecutionId, current, forkNodeId, graphSource, forkChildCoordinator, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="ChildCompletedJoinGate"/> に入った後の <see cref="HandleChildCompletedResumeAsync"/> の中身。
    /// </summary>
    /// <remarks>任意の依存である Fork 子協調を、null でないと確かめた後に引数で受け取る。</remarks>
    /// <param name="parentExecutionId">親 execution。</param>
    /// <param name="execution">ゲートに入った後に読み直した親の投影行。</param>
    /// <param name="forkNodeId">Resume payload の nodeId（Fork 到達インスタンス）。</param>
    /// <param name="graphSource">処理の入口で控えた所有の世代と保存の連番。所有を失っていれば null。</param>
    /// <param name="forkChildCoordinator">Join 評価・展開協調。</param>
    /// <param name="ct">キャンセル。</param>
    private async Task HandleChildCompletedResumeUnderGateAsync(
        Guid parentExecutionId,
        ExecutionRow execution,
        string forkNodeId,
        ExecutionGraphSource? graphSource,
        IForkChildExecutionCoordinator forkChildCoordinator,
        CancellationToken ct)
    {
        var evaluation = await forkChildCoordinator
            .EvaluateJoinAsync(parentExecutionId, forkNodeId, ct)
            .ConfigureAwait(false);

        switch (evaluation.Kind)
        {
            case ForkJoinEvaluationKind.Waiting:
                return;

            case ForkJoinEvaluationKind.Failed:
                await FailParentFromJoinAsync(
                        forkChildCoordinator,
                        parentExecutionId,
                        forkNodeId,
                        evaluation.FailureStatus ?? ExecutionProjectionStatuses.Failed,
                        execution.TenantId,
                        graphSource?.OwnerGeneration,
                        ct)
                    .ConfigureAwait(false);
                return;

            case ForkJoinEvaluationKind.Satisfied:
                // 合流済みかは、投影ではなく Checkpoint から載せた Engine のグラフで判定する（child.completed 再送の冪等）。
                // 投影は Checkpoint の保存より遅れることがあるので、投影で判定すると合流を二度進めうる。
                ownership.MarkJoining(parentExecutionId, forkNodeId);
                await engineSession.EnsureEngineRuntimeLoadedForMutationAsync(parentExecutionId, execution, ct)
                    .ConfigureAwait(false);
                // 受け付け済みの Cancel や、再発行できない Action の結果不明で、終端として載ったら、合流を進めない。終端は、所有を持つ Worker のセッションが記録する。
                if (engine.GetSnapshot(parentExecutionId.ToString()) is { IsCancelled: true } or { IsFailed: true })
                    return;

                if (IsPhysicalJoinAlreadyCompleted(
                        engine.ExportExecutionGraph(parentExecutionId.ToString()),
                        forkNodeId,
                        evaluation.JoinState))
                {
                    logger.ForkJoinAlreadyCompleted(parentExecutionId, forkNodeId, evaluation.JoinState, execution.TenantId);
                    return;
                }

                await CompleteParentPhysicalJoinAsync(
                        parentExecutionId,
                        execution,
                        forkNodeId,
                        evaluation,
                        graphSource,
                        ct)
                    .ConfigureAwait(false);
                return;

            default:
                throw new InvalidOperationException($"Unknown fork join evaluation kind '{evaluation.Kind}'.");
        }
    }

    /// <summary>合流を適用した Engine が既に降りていたとき、合流のステップが保存されているか。</summary>
    /// <remarks>どのステップも保存するので、適用の前より先の連番が保存されていれば、合流も保存されている。</remarks>
    /// <param name="parentExecutionId">親の実行 ID。</param>
    /// <param name="seqBeforeJoin">合流を適用する前の断面の連番。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>保存されているか、終端の後始末まで済んでいれば <see langword="true"/>。</returns>
    private async Task<bool> IsPhysicalJoinSavedAsync(Guid parentExecutionId, long seqBeforeJoin, CancellationToken ct) =>
        await executor.ExecuteReadOnlyAsync(
                async (uow, innerCt) =>
                    await checkpointStore.GetByExecutionIdAsync(uow, parentExecutionId, innerCt).ConfigureAwait(false) is { } document
                        ? document.CheckpointSeq > seqBeforeJoin
                        : await executions.GetByExecutionIdAsync(uow, parentExecutionId, innerCt).ConfigureAwait(false)
                            is { } execution && ExecutionProjectionStatuses.IsTerminal(execution.Status),
                ct)
            .ConfigureAwait(false);

    /// <summary>
    /// 親グラフ上で、当該 Fork 訪問に対応する Join が既に SUCCEEDED か。
    /// </summary>
    /// <remarks>単体テストから到達するため internal。</remarks>
    /// <param name="parentGraphJson">親の実行グラフ JSON。</param>
    /// <param name="forkNodeId">Fork に到達したノードの ID。</param>
    /// <param name="joinState">Fork に対応する Join の State 名。</param>
    /// <returns>対応する Join ノードがあり、SUCCEEDED なら <see langword="true"/>。Join ノードが無ければ <see langword="false"/>。</returns>
    internal static bool IsPhysicalJoinAlreadyCompleted(
        string parentGraphJson,
        string forkNodeId,
        string joinState)
    {
        var joinNodeId = PhysicalForkGraphComposer.ResolveJoinNodeId(
            parentGraphJson,
            forkNodeId,
            joinState);
        if (string.IsNullOrWhiteSpace(joinNodeId))
            return false;

        try
        {
            using var document = JsonDocument.Parse(parentGraphJson);
            if (!document.RootElement.TryGetProperty(ExecutionGraphJsonProperties.Nodes, out var nodes)
                || nodes.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            // joinNodeId は Fork 訪問ごとに一意。一致ノードが無ければ未完了扱い。
            var node = nodes.EnumerateArray().FirstOrDefault(candidate =>
                candidate.TryGetProperty(ExecutionGraphJsonProperties.NodeId, out var idEl)
                && string.Equals(idEl.GetString(), joinNodeId, StringComparison.Ordinal));
            if (node.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            // 投影 JSON は UI 用 status ではなく fact / completedAt を持つ。
            // 当該 Fork 訪問に紐づく Join が既に Joined なら冪等スキップ（循環の別訪問は別 Join nodeId）。
            var fact = node.TryGetProperty(ExecutionGraphJsonProperties.Fact, out var factEl)
                ? factEl.GetString()
                : null;
            if (string.Equals(fact, "Joined", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fact, "Completed", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (node.TryGetProperty(ExecutionGraphJsonProperties.CompletedAt, out var completedAtEl)
                && completedAtEl.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(completedAtEl.GetString()))
            {
                return true;
            }

            var status = node.TryGetProperty(ExecutionGraphJsonProperties.Status, out var statusEl)
                ? statusEl.GetString()
                : null;
            return string.Equals(status, "SUCCEEDED", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Join 失敗／キャンセルで親を終端にし、未終端（Running）の兄弟の子実行を取り消す。</summary>
    /// <remarks>
    /// <para>兄弟の取り消しは親 Cancel と同じカスケード（Cancel work item の enqueue）を使う。取り消された兄弟の終端通知で
    /// 親の Join が再評価されても、親は既に終端なので <see cref="HandleChildCompletedResumeAsync"/> の入口で何もしない。</para>
    /// <para>取り消しを親の更新より先に行う。親の更新が失敗しても再試行で再評価され、取り残しが起きない
    /// （Cancel の enqueue は重複しても害がない）。</para>
    /// <para>親自身も外側の Fork の子なら（ネストした Fork）、親を終端にする同じトランザクションで外側の枝を終端にし、外側の親へ知らせる。
    /// この終端は Engine の投影を通らないので、知らせないと外側の枝が Running のまま残り、外側の合流が待ち続ける。
    /// 終端は失敗か取り消しなので、output・states・vars は渡さない。分岐の子でなければ通知は何もしない。</para>
    /// <para>親を終端にする前に、親の行をロックして終端の前の確かめをする（<see cref="ExecutionTerminalWriteGuard.TryLockForTerminalWriteAsync"/>）。
    /// 既に終端なら状態も通知も変えない。所有を失っていれば例外になり、何も書かない。
    /// 親の待機も終端に合わせて消す。</para>
    /// <para>グラフは、読んだものを書き戻さない（読んだ後に進んだグラフを戻さないため）。まだ反映していない Checkpoint があるときだけ、それを反映する。</para>
    /// </remarks>
    /// <param name="childCoordinator">兄弟の取り消しと、外側の親への通知に使う Fork 子協調。</param>
    /// <param name="parentExecutionId">親 execution。</param>
    /// <param name="forkNodeId">Fork ノード ID。</param>
    /// <param name="failureStatus">親へ載せる失敗 status。</param>
    /// <param name="tenantId">親実行のテナント UUID（ログ用。既に手元にある値）。</param>
    /// <param name="entryGeneration">処理の入口で控えた所有の世代。null なら所有を持っていない。</param>
    /// <param name="ct">キャンセル。</param>
    /// <exception cref="ExecutionOwnershipLostException">所有を持っていないか、失っていたとき。</exception>
    private async Task FailParentFromJoinAsync(
        IForkChildExecutionCoordinator childCoordinator,
        Guid parentExecutionId,
        string forkNodeId,
        string failureStatus,
        Guid tenantId,
        long? entryGeneration,
        CancellationToken ct)
    {
        var ownerGeneration = entryGeneration ?? throw ExecutionOwnershipLostException.NotHeld(parentExecutionId);
        logger.ForkJoinFailedPropagated(parentExecutionId, forkNodeId, failureStatus, tenantId);

        await childCoordinator
            .CascadeCancelToRunningChildrenAsync(parentExecutionId, ct)
            .ConfigureAwait(false);

        // Checkpoint を消すと、追いつきがグラフを直せない。反映していない保存があれば、消す前に反映する。
        await checkpointProjector.ProjectBeforeDiscardAsync(parentExecutionId, ct).ConfigureAwait(false);
        await executor.ExecuteReadCommittedAsync(
                async (uow, innerCt) =>
                {
                    if (!await terminalWriteGuard
                            .TryLockForTerminalWriteAsync(uow, parentExecutionId, ownerGeneration, innerCt)
                            .ConfigureAwait(false))
                    {
                        return;
                    }

                    await terminalRecorder.RecordStatusAsync(uow, parentExecutionId, failureStatus, innerCt).ConfigureAwait(false);
                    await checkpointStore.DeleteAsync(uow, parentExecutionId, innerCt).ConfigureAwait(false);

                    await childCoordinator
                        .NotifyChildTerminalAsync(
                            uow,
                            parentExecutionId,
                            failureStatus,
                            outputJson: null,
                            statesJson: null,
                            varsJson: null,
                            innerCt)
                        .ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);

        engine.AbortAndUnload(parentExecutionId.ToString());
    }

    /// <summary>Join 充足時に親 Engine で物理 Join を完了し、実行の記録を書いて投影を積む。</summary>
    private async Task CompleteParentPhysicalJoinAsync(
        Guid parentExecutionId,
        ExecutionRow execution,
        string forkNodeId,
        ForkJoinEvaluation evaluation,
        ExecutionGraphSource? graphSource,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evaluation.CandidateInputs);
        logger.ForkJoinSatisfied(parentExecutionId, forkNodeId, evaluation.JoinState, execution.TenantId);

        await engineSession.EnsureEngineRuntimeLoadedForMutationAsync(parentExecutionId, execution, ct).ConfigureAwait(false);

        var engineId = parentExecutionId.ToString();
        IReadOnlyList<PhysicalJoinContextFragment>? fragments = null;
        if (evaluation.ContextMerges is { Count: > 0 })
        {
            fragments = evaluation.ContextMerges
                .Select(m => new PhysicalJoinContextFragment(m.States, m.VarWrites))
                .ToList();
        }

        ownership.EnsureSessionStillOwned(parentExecutionId, graphSource);
        var seqBeforeJoin = engine.ExportCheckpoint(engineId)?.CheckpointSeq
            ?? throw new InvalidOperationException(
                $"Physical join for execution '{parentExecutionId:D}' cannot start: the engine is not loaded; will retry.");
        engine.CompletePhysicalJoin(
            engineId,
            evaluation.JoinState,
            evaluation.CandidateInputs,
            fragments);
        // Join は Schedule 非同期のため、ActiveStates==0 ですぐ戻ると decide Wait 前の断面を永続してしまう。
        await WaitForPhysicalJoinSettlementAsync(
            engineId,
            forkNodeId,
            evaluation.JoinState,
            ct).ConfigureAwait(false);

        ExecutionProgressResult result;
        using (await ExecutionCheckpointService.EnterSaveGateAsync(parentExecutionId, ct).ConfigureAwait(false))
        {
            // 合流の間に親の終端がコミットされたら、何も書かない。待機に着いていれば休止として保存する。
            result = await executor.ExecuteReadCommittedAsync(
                    (uow, innerCt) => progressRecorder.RecordFromEngineAsync(
                        uow,
                        parentExecutionId,
                        graphSource,
                        innerCt),
                    ct)
                .ConfigureAwait(false);
        }

        // 合流の直後に待機か終端へ進むと、先に保存して降ろされていることがある。合流のステップが保存済みなら完了とみなす。
        // 保存される前に降ろされていたら、やり直す。
        if (result is ExecutionProgressResult.NotLoaded)
        {
            if (!await IsPhysicalJoinSavedAsync(parentExecutionId, seqBeforeJoin, ct).ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    $"Physical join for execution '{parentExecutionId:D}' unloaded before Join advanced; will retry.");
            }

            // グラフは、待機の保存が積む Checkpoint からの投影が追いつかせる。
            logger.ForkJoinProjectionSkippedAfterUnload(
                parentExecutionId,
                forkNodeId,
                evaluation.JoinState,
                execution.TenantId);
            return;
        }

        await projection.EnqueueAsync(parentExecutionId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 物理 Join 完了後、Join ノード完了・decide Wait 登録・Unload・終端のいずれかまで待つ。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="IExecutionEngine.CompletePhysicalJoin"/> は Join を非同期 Schedule するだけなので、
    /// 直後は <c>ActiveStates</c> が空のままである。ここで
    /// <see cref="ExecutionWaitEventService.WaitForEngineQuiescedAfterWaitAsync"/> を使うと Join 前断面を投影してしまう。
    /// </para>
    /// <para>
    /// Join 直後に長い Action が続く場合でも、Join ノード完了で抜けて投影する。
    /// durable Wait 登録・Unload・終端も同様に出口とする。
    /// </para>
    /// </remarks>
    /// <param name="engineExecutionId">Engine 辞書キー。</param>
    /// <param name="forkNodeId">充足した物理 Fork の graph nodeId。</param>
    /// <param name="joinState">対応する Join 状態名。</param>
    /// <param name="ct">キャンセル。</param>
    private async Task WaitForPhysicalJoinSettlementAsync(
        string engineExecutionId,
        string forkNodeId,
        string joinState,
        CancellationToken ct)
    {
        const int maxAttempts = 200;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = engine.GetSnapshot(engineExecutionId);
            if (snapshot is null)
                return;

            if (snapshot.IsTerminal)
                return;

            var graphJson = engine.ExportExecutionGraph(engineExecutionId);
            if (IsPhysicalJoinAlreadyCompleted(graphJson, forkNodeId, joinState))
                return;

            var checkpoint = engine.ExportCheckpoint(engineExecutionId);
            if (checkpoint is { PendingWaits.Count: > 0 })
                return;

            await Task.Delay(10, ct).ConfigureAwait(false);
        }

        logger.WaitResumeQuiesceTimedOut(engineExecutionId);
    }
}
