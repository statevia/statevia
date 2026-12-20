using Microsoft.Extensions.Logging;
using Statevia.Core.Engine.Abstractions;
using System.Text.Json;

namespace Statevia.Core.Application.Services;

/// <summary>
/// Worker 所有セッションとローカル Engine Load 待機。
/// </summary>
/// <remarks>
/// <para><see cref="ExecutionService"/> Facade から委譲される。lease 獲得・更新・解放と AwaitLocal を担う。</para>
/// <para>AwaitLocal の終端時投影は <see cref="ExecutionProjectionOrchestrator"/> と checkpoint 寿命フックを利用する。</para>
/// </remarks>
/// <param name="engine">実行エンジン。</param>
/// <param name="checkpointStore">runtime checkpoint / ownership 永続化。</param>
/// <param name="ownership">プロセス内所有トラッカー。</param>
/// <param name="executor">トランザクション実行。</param>
/// <param name="projection">投影オーケストレータ。</param>
/// <param name="checkpoints">checkpoint 寿命・Persist+Unload。</param>
/// <param name="lifecycle">checkpoint upsert。</param>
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
    ExecutionCheckpointService checkpoints,
    ExecutionLifecycleCommandService lifecycle,
    ILogger<ExecutionOwnershipService> logger)
{
    /// <summary>Worker が 1 Load を待つときのポーリング間隔。</summary>
    private static readonly TimeSpan LocalExecutionLoadPollInterval = TimeSpan.FromMilliseconds(250);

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

        ownership.Set(executionId, workerId, acquired.OwnerGeneration, acquired.CheckpointSeq);
        return acquired.OwnerGeneration;
    }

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
        // Wait Unload 済みでトラッカーが空なら延長不要（失敗扱いにすると heartbeat が誤キャンセルする）。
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
    /// 所有を解放しトラッカーから除去する。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>解放が終わると完了するタスク。</returns>
    public async Task EndOwnedSessionAsync(Guid executionId, CancellationToken ct)
    {
        if (!ownership.TryGet(executionId, out _, out var generation))
            return;

        try
        {
            await executor.ExecuteReadCommittedAsync(
                (uow, innerCt) => checkpointStore.TryClearOwnershipAsync(
                    uow,
                    executionId,
                    generation,
                    innerCt),
                ct).ConfigureAwait(false);
        }
        finally
        {
            ownership.Clear(executionId);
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
        var engineId = executionId.ToString();
        try
        {
            engine.Unload(engineId);
        }
#pragma warning disable CA1031 // ローカル放棄はベストエフォート。Unload 失敗で Worker を止めない。
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.UnloadDuringAbandon(exception, executionId);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// ローカル Engine が終端または durable Wait まで進むのを待ち、必要なら投影・Unload する。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="noProgressTimeout">
    /// 非 Wait Running が無い無進捗の上限。<see cref="Timeout.InfiniteTimeSpan"/> 以下なら watchdog しない。
    /// </param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>ローカルの実行が終わると完了するタスク。</returns>
    public async Task AwaitLocalExecutionLoadAsync(
        Guid executionId,
        TimeSpan noProgressTimeout,
        CancellationToken ct)
    {
        var engineId = executionId.ToString();
        var idleWatch = System.Diagnostics.Stopwatch.StartNew();
        var watchdogEnabled = noProgressTimeout > TimeSpan.Zero
            && noProgressTimeout != Timeout.InfiniteTimeSpan;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = engine.GetSnapshot(engineId);
            if (snapshot is null)
                return;

            if (snapshot.IsTerminal)
            {
                // 終端後に Unload すると投影キューが engine 不在でスキップし、
                // Start 直後の不完全 graph のまま Completed だけ残る。最終投影を先に確定する。
                await projection.DrainAsync(executionId, ct).ConfigureAwait(false);
                await projection.UpdateProjectionAsync(
                        executionId,
                        checkpoints.ShouldDiscardRuntimeCheckpointAsync,
                        checkpoints.DiscardOrRefreshRuntimeCheckpointAsync,
                        lifecycle.UpsertRuntimeCheckpointAsync,
                        ct)
                    .ConfigureAwait(false);
                engine.Unload(engineId);
                return;
            }

            var checkpoint = engine.ExportCheckpoint(engineId);
            var runningNonWait = HasRunningNonWaitNodes(engine.ExportExecutionGraph(engineId));
            // recovery hydrate 後など、PendingWaits があるのに Unload されていない場合がある。
            if (checkpoint is { PendingWaits.Count: > 0 } && !runningNonWait)
            {
                var waitNodeId = checkpoint.PendingWaits[0].NodeId;
                await checkpoints.PersistCheckpointAndUnloadByEngineIdAsync(engineId, waitNodeId, ct)
                    .ConfigureAwait(false);

                // 保存の間に Cancel などで Engine が終端になり、載ったままなら、ループの先頭の終端の分岐で最後の投影の更新と Unload まで行う。
                // 保存の側は、Engine が終端でないときだけ降ろす（ExecutionCheckpointService）。
                if (engine.GetSnapshot(engineId) is { IsTerminal: true })
                    continue;

                return;
            }

            if (runningNonWait)
            {
                idleWatch.Restart();
            }
            else if (IsNoProgressTimedOut(watchdogEnabled, idleWatch, noProgressTimeout))
            {
                await checkpoints.PersistCheckpointKeepLoadedAsync(engineId, ct).ConfigureAwait(false);
                engine.Unload(engineId);
                logger.NoProgressWatchdogUnloaded(executionId, idleWatch.ElapsedMilliseconds);
                await projection.EnqueueAfterSaveAsync(executionId, ct).ConfigureAwait(false);
                return;
            }

            await Task.Delay(LocalExecutionLoadPollInterval, ct).ConfigureAwait(false);
        }
    }

    /// <summary>無進捗の見張りが有効で、上限の時間を過ぎたか。</summary>
    /// <param name="watchdogEnabled">見張りが有効か。</param>
    /// <param name="idleWatch">最後に進んでからの時間。</param>
    /// <param name="noProgressTimeout">無進捗の上限。</param>
    /// <returns>見張りが有効で上限を過ぎていれば <see langword="true"/>。</returns>
    private static bool IsNoProgressTimedOut(
        bool watchdogEnabled,
        System.Diagnostics.Stopwatch idleWatch,
        TimeSpan noProgressTimeout) =>
        watchdogEnabled && idleWatch.Elapsed >= noProgressTimeout;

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
