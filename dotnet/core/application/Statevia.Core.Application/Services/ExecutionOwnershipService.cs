using Microsoft.Extensions.Logging;
using Statevia.Core.Engine.Abstractions;
using System.Text.Json;

namespace Statevia.Core.Application.Services;

/// <summary>
/// Worker 所有セッションとローカル Engine Load 待機。
/// </summary>
/// <remarks>
/// <para><see cref="ExecutionService"/> Facade から委譲される。lease 獲得・更新・解放と AwaitLocal を担う。</para>
/// <para>終端の記録は、所有を持つこのセッションだけが行う（<see cref="ExecutionTerminalRecorder"/>）。グラフは、記録の後に積む投影に任せる。</para>
/// </remarks>
/// <param name="engine">実行エンジン。</param>
/// <param name="checkpointStore">runtime checkpoint / ownership 永続化。</param>
/// <param name="ownership">プロセス内所有トラッカー。</param>
/// <param name="executor">トランザクション実行。</param>
/// <param name="projection">投影オーケストレータ。</param>
/// <param name="terminalRecorder">終端の記録と仕上げ。</param>
/// <param name="leftoverEngines">所有を手放した後に残った Engine の後始末。</param>
/// <param name="tenantContext">所有を獲得する work item のテナントの文脈。</param>
/// <param name="logger">構造化ログ。</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
internal sealed class ExecutionOwnershipService(
    IExecutionEngine engine,
    IExecutionCheckpointStore checkpointStore,
    ExecutionOwnershipTracker ownership,
    ICoreTransactionExecutor executor,
    ExecutionProjectionOrchestrator projection,
    ExecutionTerminalRecorder terminalRecorder,
    LeftoverEngineCleaner leftoverEngines,
    ITenantContextAccessor tenantContext,
    ILogger<ExecutionOwnershipService> logger)
{
    /// <summary>終端の断面を取る前に、動いている Action のノードが終わるのを待つ上限。</summary>
    /// <remarks>取り消しに応じる Action の後片付けには足り、応じない Action で Worker の処理枠（Cancel は既定で 1 つ）を長くふさがない長さ。Worker の後片付けの上限（10 秒）より短くする。</remarks>
    private static readonly TimeSpan RunningNodeSettleTimeout = TimeSpan.FromSeconds(3);

    /// <summary>無進捗の上限がステップの保存に重なったとき、保存の終わりを待つ上限。</summary>
    /// <remarks>保存のやり直しをすべて終えられる長さ。保存が応答しないままなら、過ぎた後に打ち切る。</remarks>
    private static readonly TimeSpan StepSaveWaitLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Worker セッションの所有を獲得しトラッカーへ登録する。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="workerId">Worker 識別子。</param>
    /// <param name="leaseDuration">lease 期間。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>獲得後の世代。失敗時は null。</returns>
    public async Task<long?> BeginOwnedSessionAsync(
        Guid executionId,
        string workerId,
        TimeSpan leaseDuration,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);

        // 残った Engine の保存の途中で世代を上げると、その保存が捨てられる。終わるのを待ってから獲得する。
        using var saveGate = await ExecutionCheckpointService.EnterSaveGateAsync(executionId, ct).ConfigureAwait(false);
        var leaseUntil = DateTime.UtcNow.Add(leaseDuration);
        var acquired = await executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                var seed = new ExecutionCheckpointDocument
                {
                    ExecutionId = executionId,
                    CheckpointJson = "{}",
                    SchemaVersion = ExecutionRuntimeCheckpoint.CurrentSchemaVersion,
                    UpdatedAt = DateTime.UtcNow
                };
                return await checkpointStore.TryAcquireOwnershipAsync(
                        uow,
                        executionId,
                        workerId,
                        leaseUntil,
                        seed,
                        innerCt)
                    .ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        if (acquired is null)
            return null;

        // 続きに使えない Engine は、新しい世代を登録する前に降ろす。後だと、古い断面が新しい世代の扱いで保存されうる。
        leftoverEngines.UnloadUnlessContinuous(executionId, acquired.OwnerGeneration);
        ownership.Set(executionId, workerId, acquired.OwnerGeneration, CaptureTenantOrNull());
        _ = ownership.TakeLeftoverEngineGeneration(executionId);
        return acquired.OwnerGeneration;
    }

    /// <summary>ステップごとの保存がテナントを引き直さないように、所有と一緒に控える文脈を作る。</summary>
    /// <remarks>Worker が所有を取るのは Active のテナントだけなので、ライフサイクルは Active とする。Engine の処理なので Principal は持たせない。</remarks>
    private TenantContextState? CaptureTenantOrNull() =>
        tenantContext is { TenantId: { } tenantId, TenantKey: { } tenantKey }
            ? new TenantContextState(tenantId, tenantKey, PrincipalId: null, TenantLifecycle.Active)
            : null;

    /// <summary>
    /// 所有 lease を延長する。トラッカー空（Unload 済み）なら成功扱いで no-op。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="leaseDuration">延長期間。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>延長成功またはトラッカー空のとき true。</returns>
    public async Task<bool> RenewOwnedSessionLeaseAsync(
        Guid executionId,
        TimeSpan leaseDuration,
        CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        // Fork 展開の保存で所有を手放した後でトラッカーが空なら延長不要（失敗扱いにすると heartbeat が誤キャンセルする）。
        if (!ownership.TryGet(executionId, out _, out var generation))
            return true;

        var leaseUntil = DateTime.UtcNow.Add(leaseDuration);
        return await executor.ExecuteReadCommittedAsync(
            (uow, innerCt) => checkpointStore.TryRenewOwnershipLeaseAsync(
                uow,
                executionId,
                generation,
                leaseUntil,
                innerCt),
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 所有を解放しトラッカーから除去する。Engine が終端に着いたまま残っていれば、終端の記録を仕上げてから降ろす。
    /// </summary>
    /// <remarks>Cancel の適用の後、開始や再開の途中で失敗した後などは、終端を待つ処理（<see cref="AwaitLocalExecutionLoadAsync"/>）を通らずにここへ来る。</remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>解放が終わると完了するタスク。</returns>
    public async Task EndOwnedSessionAsync(Guid executionId, CancellationToken ct)
    {
        if (!ownership.TryGet(executionId, out _, out var generation))
            return;

        if (engine.GetSnapshot(executionId.ToString()) is { IsTerminal: true })
        {
            await CompleteTerminalAsync(executionId, generation, ct).ConfigureAwait(false);
            return;
        }

        var released = false;
        try
        {
            released = await executor.ExecuteReadCommittedAsync(
                (uow, innerCt) => checkpointStore.TryClearOwnershipAsync(
                    uow,
                    executionId,
                    generation,
                    innerCt),
                ct).ConfigureAwait(false);
        }
        finally
        {
            ReleaseLocalSession(executionId, generation, released);
        }

        // 持ち主がいる間の投影は、終端の Checkpoint を消さない。手放した後に積み直して消し、取りこぼしたグラフもここで反映する。
        if (released && engine.GetSnapshot(executionId.ToString()) is null)
            await projection.EnqueueAfterSaveAsync(executionId, ct).ConfigureAwait(false);
    }

    /// <summary>このプロセスの所有の登録を消し、載ったままの Engine を残すか降ろすかを決める。</summary>
    /// <remarks>
    /// 自分の世代のまま DB の所有を手放せたら、Engine を残す。この Worker がすぐ取り直したときに続きに使える。
    /// 手放せなかったら、別の所有が入ったか、手放せたか分からないので降ろす。
    /// </remarks>
    private void ReleaseLocalSession(Guid executionId, long ownerGeneration, bool released)
    {
        var engineId = executionId.ToString();
        var loaded = engine.GetSnapshot(engineId) is not null;
        if (loaded && released)
        {
            ownership.ClearLeavingEngine(executionId, ownerGeneration, DateTime.UtcNow);
            return;
        }

        if (ownership.TryClear(executionId, ownerGeneration) && loaded)
            engine.AbortAndUnload(engineId);
    }

    /// <summary>
    /// 終端に着いた Engine の終端を記録して所有を手放し、Engine から降ろして、終端のグラフの投影を積む。
    /// </summary>
    /// <remarks>
    /// 記録に失敗したら所有も Engine も残して例外にする。呼び出し元の work item の失敗の処理が、やり直すか手放すかを決める。
    /// 投影を待たないので、投影が失敗しても実行は終端になる。
    /// </remarks>
    private async Task CompleteTerminalAsync(Guid executionId, long ownerGeneration, CancellationToken ct)
    {
        await WaitForRunningNodesAsync(executionId.ToString(), ct).ConfigureAwait(false);
        await executor.ExecuteReadCommittedAsync(
                (uow, innerCt) => terminalRecorder.CompleteAsync(uow, executionId, ownerGeneration, innerCt),
                ct)
            .ConfigureAwait(false);
        if (ownership.TryClear(executionId, ownerGeneration))
            engine.Unload(executionId.ToString());
        await projection.EnqueueAfterSaveAsync(executionId, ct).ConfigureAwait(false);
    }

    /// <summary>まだ終わっていない処理（動いている Action と、反映・保存の途中のステップ）を、<see cref="RunningNodeSettleTimeout"/> まで待つ。</summary>
    /// <remarks>
    /// Engine の Cancel は Action の終わりを待たない。Engine を降ろすと、後から終わったノードは記録できないので、降ろす前に待つ。
    /// 上限までに終わらなかったノードは結果が分からないので、閉じずに未完了のまま残す。
    /// </remarks>
    private async Task WaitForRunningNodesAsync(string engineExecutionId, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(RunningNodeSettleTimeout);
        try
        {
            await engine.WaitForIdleAsync(engineExecutionId, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.TerminalRecordedWithRunningNodes(engineExecutionId, (long)RunningNodeSettleTimeout.TotalMilliseconds);
        }
    }

    /// <summary>
    /// ローカル所有をベストエフォートで放棄し Engine を Unload する。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <returns>放棄と Unload が終わると完了するタスク。</returns>
    public Task AbandonLocalOwnedSessionAsync(Guid executionId)
    {
        ownership.Clear(executionId);
        _ = ownership.TakeLeftoverEngineGeneration(executionId);
        var engineId = executionId.ToString();
        try
        {
            engine.AbortAndUnload(engineId);
        }
#pragma warning disable CA1031 // ローカル放棄はベストエフォート。Unload 失敗で Worker を止めない。
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.UnloadDuringAbandon(exception, executionId);
        }

        return Task.CompletedTask;
    }

    /// <summary>いまの所有で、ステップを保存できずに Engine を打ち切ったか。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <returns>打ち切っていれば <see langword="true"/>。</returns>
    public bool HasStepSaveFailure(Guid executionId) => ownership.HasStepSaveFailure(executionId);

    /// <summary>
    /// ローカル Engine が終端か休止に着くのを待ち、終端なら記録して、Unload する。
    /// </summary>
    /// <remarks>
    /// <para>終わりは Engine の通知（<see cref="IExecutionEngine.WaitForSettledAsync"/>）で受ける。一定の間隔で確かめる待ちは入れない
    /// （短い実行まで間隔の分だけ処理枠をふさぐため）。待ち始めより先に終わっていれば、すぐ戻る。</para>
    /// <para>休止（発行済みが 0 で、待機か Join 待ちだけが残る）した実行を降ろすのは、ここだけ。ほかの枝の Action が動いている間は降ろさない。
    /// 休止に着いたステップは保存済みなので、保存し直さない。降ろす直前に再開が入ったら、待ちに戻る。</para>
    /// <para>分岐の子の終わりを待つ親も、休止として降ろす。残すと所有を握り続け、合流の処理が所有を取れない。</para>
    /// <para>所有はここでは手放さない。セッションの終わり（<see cref="EndOwnedSessionAsync"/>）が、降ろした後に手放す。</para>
    /// </remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="noProgressTimeout">
    /// 非 Wait Running が無い無進捗の上限。<see cref="Timeout.InfiniteTimeSpan"/> 以下なら watchdog しない。
    /// </param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>ローカルの実行が終わると完了するタスク。</returns>
    /// <exception cref="ExecutionOwnershipLostException">終端を記録するときに、所有を失っていたとき。</exception>
    public async Task AwaitLocalExecutionLoadAsync(
        Guid executionId,
        TimeSpan noProgressTimeout,
        CancellationToken ct)
    {
        var engineId = executionId.ToString();
        var idleWatch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var isSettled = await WaitForSettledOrStalledAsync(engineId, noProgressTimeout, ct).ConfigureAwait(false);
            if (engine.GetSnapshot(engineId) is not { } snapshot)
                return;

            if (snapshot.IsTerminal)
            {
                await FinishTerminalEngineAsync(executionId, ct).ConfigureAwait(false);
                return;
            }

            var result = engine.TryUnloadParked(engineId);
            if (result is ParkedUnloadResult.Unloaded)
            {
                logger.UnloadedParkedExecution(executionId);
                return;
            }

            if (await CanKeepWaitingAsync(engineId, isSettled, result, ct).ConfigureAwait(false))
                continue;

            // 保存が終わらないまま打ち切るときは、保存に失敗した実行として扱う。所有を手放して work item を終えると、
            // lease 切れとして見つからず、発行済みのノードを残したまま止まる。
            if (result is ParkedUnloadResult.Busy)
                ownership.MarkStepSaveFailed(executionId);

            await UnloadStalledEngineAsync(executionId, idleWatch.ElapsedMilliseconds, ct).ConfigureAwait(false);
            return;
        }
    }

    /// <summary>降ろせなかった実行が、まだ進むか。進むなら、打ち切らずに待ちへ戻る。</summary>
    /// <param name="engineExecutionId">Engine に渡した実行 ID。</param>
    /// <param name="isSettled">落ち着いたので待ちを終えたか。無進捗の上限を過ぎて終えたなら <see langword="false"/>。</param>
    /// <param name="result">降ろそうとした結果。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>待ちに戻ってよければ <see langword="true"/>。</returns>
    private async Task<bool> CanKeepWaitingAsync(
        string engineExecutionId,
        bool isSettled,
        ParkedUnloadResult result,
        CancellationToken ct)
    {
        // 落ち着いた直後に再開や Cancel が入ると、また進み始めているか、終端に着いている。
        if (isSettled)
            return result is ParkedUnloadResult.Busy || engine.GetSnapshot(engineExecutionId) is null or { IsTerminal: true };

        // 無進捗の上限が、ステップの保存（やり直しを含む）の途中に当たった。打ち切ると保存のやり直しも止まり、
        // 発行済みのままの Checkpoint だけが残るので、保存が終わるのを待ってから確かめ直す。
        return result is ParkedUnloadResult.Busy && await WaitForStepSaveAsync(engineExecutionId, ct).ConfigureAwait(false);
    }

    /// <summary>実行が進まなくなるのを待つ。動いている Action が無いまま無進捗の上限を過ぎたときも戻る。</summary>
    /// <remarks>Action が動いている間は、上限を過ぎても待ち続ける。</remarks>
    /// <param name="engineExecutionId">Engine に渡した実行 ID。</param>
    /// <param name="noProgressTimeout">無進捗の上限。0 以下か <see cref="Timeout.InfiniteTimeSpan"/> なら上限を設けない。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>進むものが無くなったら <see langword="true"/>、無進捗の上限を過ぎたら <see langword="false"/>。</returns>
    private async Task<bool> WaitForSettledOrStalledAsync(string engineExecutionId, TimeSpan noProgressTimeout, CancellationToken ct)
    {
        if (noProgressTimeout <= TimeSpan.Zero)
        {
            await engine.WaitForSettledAsync(engineExecutionId, ct).ConfigureAwait(false);
            return true;
        }

        while (true)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(noProgressTimeout);
            try
            {
                await engine.WaitForSettledAsync(engineExecutionId, limit.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (!HasRunningNonWaitNodes(engine.ExportExecutionGraph(engineExecutionId)))
                    return false;
            }
        }
    }

    /// <summary>途中のステップの保存が終わるか、<see cref="StepSaveWaitLimit"/> を過ぎるのを待つ。</summary>
    /// <returns>保存が終わったら <see langword="true"/>。</returns>
    private async Task<bool> WaitForStepSaveAsync(string engineExecutionId, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(StepSaveWaitLimit);
        try
        {
            await engine.WaitForIdleAsync(engineExecutionId, limit.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>無進捗の上限に達した Engine を降ろし、投影の更新を積む。ステップは保存済みなので、ここでは保存しない。</summary>
    private async Task UnloadStalledEngineAsync(Guid executionId, long idleMilliseconds, CancellationToken ct)
    {
        var engineId = executionId.ToString();
        engine.AbortAndUnload(engineId);
        logger.NoProgressWatchdogUnloaded(executionId, idleMilliseconds);
        await projection.EnqueueAfterSaveAsync(executionId, ct).ConfigureAwait(false);
    }

    /// <summary>終端に着いた Engine を仕上げて降ろす。所有を持っていれば終端を記録する。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>Engine を降ろすと完了するタスク。</returns>
    private async Task FinishTerminalEngineAsync(Guid executionId, CancellationToken ct)
    {
        if (ownership.GetGenerationOrNull(executionId) is { } generation)
        {
            await CompleteTerminalAsync(executionId, generation, ct).ConfigureAwait(false);
            return;
        }

        // Fork 展開の保存で所有を手放した直後に、残っていた Engine が終端に着いた。保存した Checkpoint を正とし、終端は書かない。
        engine.Unload(executionId.ToString());
        logger.UnloadedUnownedTerminalEngine(executionId);
    }

    /// <summary>Wait 以外で未完了の実行中ノードがあるか。</summary>
    /// <param name="graphJson">Engine export グラフ JSON。</param>
    /// <returns>実行中の非 Wait ノードがあれば true。</returns>
    internal static bool HasRunningNonWaitNodes(string graphJson)
    {
        try
        {
            using var document = JsonDocument.Parse(graphJson);
            if (!document.RootElement.TryGetProperty(ExecutionGraphJsonProperties.Nodes, out var nodes)
                || nodes.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            return nodes.EnumerateArray().Any(node =>
            {
                var nodeType = node.TryGetProperty(ExecutionGraphJsonProperties.NodeType, out var typeEl)
                    ? typeEl.GetString()
                    : null;
                if (ExecutionGraphJsonProperties.IsWaitNodeType(nodeType))
                    return false;

                if (node.TryGetProperty(ExecutionGraphJsonProperties.CompletedAt, out var completedAt)
                    && completedAt.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
                {
                    return false;
                }

                // startedAt があり未完了なら実行中とみなす。
                return node.TryGetProperty(ExecutionGraphJsonProperties.StartedAt, out var startedAt)
                    && startedAt.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined;
            });
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
