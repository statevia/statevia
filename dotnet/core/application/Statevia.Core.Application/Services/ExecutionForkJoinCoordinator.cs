using Microsoft.Extensions.Logging;
using Statevia.Core.Application.Infrastructure;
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
/// <param name="lifecycle">checkpoint upsert。</param>
/// <param name="engineSession">Engine Load / hydrate。</param>
/// <param name="projection">投影オーケストレータ。</param>
/// <param name="checkpoints">checkpoint 寿命・破棄。</param>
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
    ExecutionLifecycleCommandService lifecycle,
    ExecutionEngineSession engineSession,
    ExecutionProjectionOrchestrator projection,
    ExecutionCheckpointService checkpoints,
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
    /// 合流の後の Action の途中で Worker が止まっても、Checkpoint は合流の前の断面のまま残るので、引き継いだ Worker は合流からやり直す
    /// （合流の後の Action はもう一度動く）。合流の後に待機まで進んでいれば、Engine のグラフで合流済みとなり何もしない。</para>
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

        if (ExecutionLifecycleCommandService.IsTerminalExecutionProjectionStatus(execution.Status))
            return;

        using var gate = await ChildCompletedJoinGate.EnterAsync(parentExecutionId, ct).ConfigureAwait(false);
        var current = await executor.ExecuteReadOnlyAsync(
                (uow, innerCt) => executions.GetByIdAsync(uow, execution.TenantId, parentExecutionId, innerCt),
                ct)
            .ConfigureAwait(false);
        if (current is null || ExecutionLifecycleCommandService.IsTerminalExecutionProjectionStatus(current.Status))
            return;

        await HandleChildCompletedResumeUnderGateAsync(parentExecutionId, current, forkNodeId, forkChildCoordinator, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="ChildCompletedJoinGate"/> に入った後の <see cref="HandleChildCompletedResumeAsync"/> の中身。
    /// </summary>
    /// <remarks>任意の依存である Fork 子協調を、null でないと確かめた後に引数で受け取る。</remarks>
    /// <param name="parentExecutionId">親 execution。</param>
    /// <param name="execution">ゲートに入った後に読み直した親の投影行。</param>
    /// <param name="forkNodeId">Resume payload の nodeId（Fork 到達インスタンス）。</param>
    /// <param name="forkChildCoordinator">Join 評価・展開協調。</param>
    /// <param name="ct">キャンセル。</param>
    private async Task HandleChildCompletedResumeUnderGateAsync(
        Guid parentExecutionId,
        ExecutionRow execution,
        string forkNodeId,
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
                        ct)
                    .ConfigureAwait(false);
                return;

            case ForkJoinEvaluationKind.Satisfied:
                // 合流済みかは、投影ではなく Checkpoint から載せた Engine のグラフで判定する（child.completed 再送の冪等）。
                // 投影は合流の後の Action が終わる前に合流済みになるが、Checkpoint は合流の前の断面のまま残る。
                // 投影で判定すると、合流の後に止まった Worker を引き継いだときに何もせず終え、実行が取り残される。
                await engineSession.EnsureEngineRuntimeLoadedForMutationAsync(parentExecutionId, execution, ct)
                    .ConfigureAwait(false);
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
                        ct)
                    .ConfigureAwait(false);
                return;

            default:
                throw new InvalidOperationException($"Unknown fork join evaluation kind '{evaluation.Kind}'.");
        }
    }

    /// <summary>
    /// Unload 後でも、Join が進んで Wait / 終端断面が checkpoint に残っているか。
    /// </summary>
    private async Task<bool> HasPhysicalJoinProgressAfterUnloadAsync(
        Guid parentExecutionId,
        CancellationToken ct)
    {
        var document = await executor.ExecuteReadOnlyAsync(
                (uow, innerCt) => checkpointStore.GetByExecutionIdAsync(uow, parentExecutionId, innerCt),
                ct)
            .ConfigureAwait(false);
        if (document is null
            || !ExecutionEngineSession.TryParseRuntimeCheckpoint(document.CheckpointJson, out var checkpoint, out _))
        {
            return false;
        }

        if (checkpoint.IsTerminal)
            return true;

        if (checkpoint.PendingWaits.Count > 0)
            return true;

        return checkpoint.ActiveStates.Count > 0;
    }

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

    /// <summary>Join 失敗／キャンセルを親投影へ伝播し、未終端（Running）の兄弟の子実行を取り消す。</summary>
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
    /// 状態は <see cref="ExecutionProjectionOrchestrator.WriteProjectionAsync"/> で書き、親の待機と実行カーソルも終端に合わせて消す。</para>
    /// </remarks>
    /// <param name="childCoordinator">兄弟の取り消しと、外側の親への通知に使う Fork 子協調。</param>
    /// <param name="parentExecutionId">親 execution。</param>
    /// <param name="forkNodeId">Fork ノード ID。</param>
    /// <param name="failureStatus">親へ載せる失敗 status。</param>
    /// <param name="tenantId">親実行のテナント UUID（ログ用。既に手元にある値）。</param>
    /// <param name="ct">キャンセル。</param>
    private async Task FailParentFromJoinAsync(
        IForkChildExecutionCoordinator childCoordinator,
        Guid parentExecutionId,
        string forkNodeId,
        string failureStatus,
        Guid tenantId,
        CancellationToken ct)
    {
        logger.ForkJoinFailedPropagated(parentExecutionId, forkNodeId, failureStatus, tenantId);

        await childCoordinator
            .CascadeCancelToRunningChildrenAsync(parentExecutionId, ct)
            .ConfigureAwait(false);

        var snapshot = await executor.ExecuteReadOnlyAsync(
                (uow, innerCt) => executions.GetSnapshotByExecutionIdAsync(uow, parentExecutionId, innerCt),
                ct)
            .ConfigureAwait(false);
        var graphJson = snapshot?.GraphJson ?? """{"nodes":[],"edges":[]}""";
        long? ownerGeneration = ownership.TryGet(parentExecutionId, out _, out var generation)
            ? generation
            : null;

        await executor.ExecuteReadCommittedAsync(
                async (uow, innerCt) =>
                {
                    if (!await terminalWriteGuard
                            .TryLockForTerminalWriteAsync(uow, parentExecutionId, ownerGeneration, innerCt)
                            .ConfigureAwait(false))
                    {
                        return;
                    }

                    await projection.WriteProjectionAsync(
                            uow,
                            parentExecutionId,
                            tenantId,
                            failureStatus,
                            graphJson,
                            nodeIdToClear: null,
                            innerCt)
                        .ConfigureAwait(false);

                    await checkpoints.DiscardOrRefreshRuntimeCheckpointAsync(
                            uow,
                            parentExecutionId,
                            failureStatus,
                            innerCt)
                        .ConfigureAwait(false);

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

        engine.Unload(parentExecutionId.ToString());
    }

    /// <summary>Join 充足時に親 Engine で物理 Join を完了し投影を更新する。</summary>
    private async Task CompleteParentPhysicalJoinAsync(
        Guid parentExecutionId,
        ExecutionRow execution,
        string forkNodeId,
        ForkJoinEvaluation evaluation,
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

        // Join 直後に Wait へ進むと SuspendHandler が PersistCheckpointAndUnload する。
        // Unload 後は GetSnapshot が null になり得る。checkpoint に Wait / 終端が進んでいれば冪等完了。
        // Join が startedJoins 等で無動作のまま Unload された場合は再試行する。
        var (status, graphJson) = projection.BuildProjectionFromEngineForQueue(parentExecutionId);
        if (status is null || graphJson is null)
        {
            if (!await HasPhysicalJoinProgressAfterUnloadAsync(parentExecutionId, ct).ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    $"Physical join for execution '{parentExecutionId:D}' unloaded before Join advanced; will retry.");
            }

            // SuspendHandler が checkpoint だけ進めて snapshot が遅れている場合の補正。
            await TrySyncGraphSnapshotFromRuntimeCheckpointAsync(parentExecutionId, execution, ct)
                .ConfigureAwait(false);

            logger.ForkJoinProjectionSkippedAfterUnload(
                parentExecutionId,
                forkNodeId,
                evaluation.JoinState,
                execution.TenantId);
            return;
        }

        await executor.ExecuteReadCommittedAsync(
                async (uow, innerCt) =>
                {
                    // Settlement 待機後〜tx 開始前に Wait Persist が進んでいることがあるので直前に再取得。
                    var (freshStatus, freshGraph) = projection.BuildProjectionFromEngineForQueue(parentExecutionId);
                    var writeStatus = freshStatus ?? status;
                    var writeGraph = freshGraph ?? graphJson;

                    // 合流の間に親の終端がコミットされたら、何も書かない。
                    if (!await projection.WriteProjectionAsync(
                                uow,
                                parentExecutionId,
                                execution.TenantId,
                                writeStatus,
                                writeGraph,
                                nodeIdToClear: null,
                                innerCt)
                            .ConfigureAwait(false))
                    {
                        return;
                    }

                    await lifecycle.EnsureOwnershipHeldAsync(uow, parentExecutionId, innerCt).ConfigureAwait(false);

                    if (await checkpoints.ShouldDiscardRuntimeCheckpointAsync(
                                parentExecutionId,
                                writeStatus,
                                writeGraph,
                                innerCt)
                            .ConfigureAwait(false))
                    {
                        await checkpoints.DiscardOrRefreshRuntimeCheckpointAsync(
                                uow,
                                parentExecutionId,
                                writeStatus,
                                innerCt)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await lifecycle.UpsertRuntimeCheckpointAsync(uow, engineId, parentExecutionId, innerCt)
                            .ConfigureAwait(false);
                    }
                },
                ct)
            .ConfigureAwait(false);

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

    /// <summary>
    /// Unload 後に runtime checkpoint が Wait 断面まで進んでいるとき、graph snapshot を追いつかせる。
    /// </summary>
    private async Task TrySyncGraphSnapshotFromRuntimeCheckpointAsync(
        Guid executionId,
        ExecutionRow execution,
        CancellationToken ct)
    {
        await executor.ExecuteReadCommittedAsync(
                async (uow, innerCt) =>
                {
                    var runtime = await checkpointStore
                        .GetByExecutionIdAsync(uow, executionId, innerCt)
                        .ConfigureAwait(false);
                    if (runtime is null
                        || !ExecutionEngineSession.TryParseRuntimeCheckpoint(runtime.CheckpointJson, out var checkpoint, out _)
                        || checkpoint.PendingWaits.Count == 0)
                    {
                        return;
                    }

                    var graphJson = engine.ExportExecutionGraph(executionId.ToString());
                    if (graphJson is "{}" || string.IsNullOrWhiteSpace(graphJson))
                    {
                        // Engine Unload 済みなら checkpoint 内グラフを投影 JSON へ写す。
                        graphJson = JsonSerializer.Serialize(
                            new
                            {
                                nodes = checkpoint.Graph.Nodes,
                                edges = checkpoint.Graph.Edges
                            },
                            JsonSerializerProfiles.CamelCase);
                    }

                    var existingSnapshot = await executions
                        .GetSnapshotByExecutionIdAsync(uow, executionId, innerCt)
                        .ConfigureAwait(false);
                    if (existingSnapshot?.GraphJson is not null
                        && !IsGraphSnapshotBehindCheckpoint(existingSnapshot.GraphJson, checkpoint))
                    {
                        return;
                    }

                    var status = execution.Status;
                    if (string.IsNullOrWhiteSpace(status))
                        status = "Running";

                    if (!await projection.WriteProjectionAsync(
                                uow,
                                executionId,
                                execution.TenantId,
                                status,
                                graphJson,
                                nodeIdToClear: null,
                                innerCt)
                            .ConfigureAwait(false))
                    {
                        return;
                    }

                    logger.SyncedGraphSnapshotFromRuntimeCheckpoint(
                        executionId,
                        checkpoint.PendingWaits.Count,
                        checkpoint.Graph.Nodes.Count);
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>永続 graph snapshot が runtime checkpoint より遅れているか。</summary>
    private static bool IsGraphSnapshotBehindCheckpoint(
        string snapshotGraphJson,
        ExecutionRuntimeCheckpoint checkpoint)
    {
        if (!TryCountGraphNodes(snapshotGraphJson, out var snapshotNodeCount))
            return true;

        if (snapshotNodeCount < checkpoint.Graph.Nodes.Count)
            return true;

        return checkpoint.PendingWaits.Count > 0
            && !ExecutionOperationalProjectionSync.HasDurableWaits(snapshotGraphJson);
    }

    /// <summary>グラフ JSON のノード数を数える。</summary>
    private static bool TryCountGraphNodes(string graphJson, out int count)
    {
        count = 0;
        if (string.IsNullOrWhiteSpace(graphJson))
            return false;

        try
        {
            using var document = JsonDocument.Parse(graphJson);
            if (!document.RootElement.TryGetProperty(ExecutionGraphJsonProperties.Nodes, out var nodes)
                || nodes.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            count = nodes.GetArrayLength();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

}
