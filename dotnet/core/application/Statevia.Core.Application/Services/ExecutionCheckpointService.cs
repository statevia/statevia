using Microsoft.Extensions.Logging;
using Statevia.Core.Application.Infrastructure;
using Statevia.Core.Engine.Abstractions;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Statevia.Core.Application.Services;

/// <summary>
/// 実行 runtime checkpoint の永続化と Unload / KeepLoaded、世代フェンス。
/// </summary>
/// <remarks>
/// <para><see cref="ExecutionService"/> Facade から委譲される。HTTP / Worker 契約は変更しない。</para>
/// <para>同一実行の Persist+Unload は <c>PersistUnloadGates</c> で直列化し、古い Fork Unload の上書きを防ぐ。</para>
/// <para>寿命表に基づく破棄判定もここに集約し、投影 / Wait Resume からフックとして利用する。</para>
/// </remarks>
/// <param name="engine">実行エンジン。</param>
/// <param name="checkpointStore">runtime checkpoint 永続化。</param>
/// <param name="ownership">Worker 所有トラッカー。</param>
/// <param name="executor">トランザクション実行。</param>
/// <param name="executions">executions / snapshot 永続化。</param>
/// <param name="projection">投影オーケストレータ。</param>
/// <param name="logger">構造化ログ。</param>
/// <param name="forkChildCoordinator">物理 Join 保留判定（任意）。</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
internal sealed class ExecutionCheckpointService(
    IExecutionEngine engine,
    IExecutionCheckpointStore checkpointStore,
    ExecutionOwnershipTracker ownership,
    ICoreTransactionExecutor executor,
    IExecutionRepository executions,
    ExecutionProjectionOrchestrator projection,
    ILogger<ExecutionCheckpointService> logger,
    IForkChildExecutionCoordinator? forkChildCoordinator = null)
{
    /// <summary>
    /// 同一実行の <see cref="PersistCheckpointAndUnloadCoreAsync"/> を直列化し、
    /// 古い Fork Unload が新しい Wait 断面を上書きしないようにする。
    /// </summary>
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> PersistUnloadGates = new();

    /// <summary>
    /// ステップ完了時に checkpoint を保存する（Unload しない）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// durable Wait も物理 Join も無いときは書かない。
    /// 短寿命の同一 claim 終端では seed lease 行以上の runtime JSON 往復を作らない。
    /// </para>
    /// <para>Worker 所有中は世代付き upsert（fencing 失敗時はログのみ）。所有外は通常 upsert。</para>
    /// <para>Engine ID が GUID でない、または export が null のときは no-op。</para>
    /// </remarks>
    /// <param name="engineExecutionId">Engine 辞書キー。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>保存が終わると完了するタスク。</returns>
    public async Task PersistCheckpointKeepLoadedAsync(string engineExecutionId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineExecutionId);
        if (!Guid.TryParse(engineExecutionId, out var executionId))
        {
            logger.SkipKeepLoadedCheckpointInvalidExecutionId(engineExecutionId);
            return;
        }

        var checkpoint = engine.ExportCheckpoint(engineExecutionId);
        if (checkpoint is null)
            return;

        if (checkpoint.PendingWaits.Count == 0)
        {
            var pendingJoin = forkChildCoordinator is not null
                && await forkChildCoordinator
                    .HasPendingPhysicalJoinBranchesAsync(executionId, ct)
                    .ConfigureAwait(false);
            if (!pendingJoin)
                return;
        }

        var json = JsonSerializer.Serialize(checkpoint, JsonSerializerProfiles.CamelCase);
        var updatedAt = DateTime.UtcNow;

        await executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                // 断面を取った後に終端が記録されていたら、終端の Checkpoint を途中の断面で上書きしない。
                if (!await executions.TryLockActiveAsync(uow, executionId, innerCt).ConfigureAwait(false))
                    return;

                if (ownership.TryGet(executionId, out _, out var generation))
                {
                    var ok = await checkpointStore.TryUpsertRuntimeWithGenerationAsync(
                            uow,
                            new ExecutionCheckpointRuntimeUpsert(
                                executionId,
                                generation,
                                json,
                                checkpoint.SchemaVersion,
                                updatedAt),
                            innerCt)
                        .ConfigureAwait(false);
                    if (!ok)
                    {
                        logger.KeepLoadedCheckpointRejectedByFencing(executionId);
                    }

                    return;
                }

                await checkpointStore.UpsertAsync(
                        uow,
                        new ExecutionCheckpointDocument
                        {
                            ExecutionId = executionId,
                            CheckpointJson = json,
                            SchemaVersion = checkpoint.SchemaVersion,
                            UpdatedAt = updatedAt
                        },
                        innerCt)
                    .ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 寿命表に従い checkpoint <b>内容</b>の破棄候補か。
    /// </summary>
    /// <remarks>
    /// 保持理由は <see cref="RuntimeCheckpointRetainReasons"/> のみ
    ///（PendingWaits / PendingPhysicalJoin）。
    /// Worker 所有 lease は同列にしない。書いた状態が終端なら、所有中でも
    /// <see cref="DiscardOrRefreshRuntimeCheckpointAsync"/> が Delete する。
    /// </remarks>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="status">書き込む投影 status。</param>
    /// <param name="graphJson">書き込む実行グラフ JSON。durable な待機が残っているかを見る。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>status が Running 以外なら <see langword="true"/>。Running なら、保持理由（durable な待機・未完了の物理 Join）が無いときだけ <see langword="true"/>。</returns>
    public async Task<bool> ShouldDiscardRuntimeCheckpointAsync(
        Guid executionId,
        string status,
        string graphJson,
        CancellationToken ct)
    {
        var retainReasons = await EvaluateRuntimeCheckpointRetainReasonsAsync(
                executionId,
                graphJson,
                ct)
            .ConfigureAwait(false);
        return RuntimeCheckpointLifetimePolicy.IsContentDiscardCandidate(status, retainReasons);
    }

    /// <summary>
    /// 寿命表の内容保持理由を評価する（OwnedLease は含めない）。
    /// </summary>
    private async Task<RuntimeCheckpointRetainReasons> EvaluateRuntimeCheckpointRetainReasonsAsync(
        Guid executionId,
        string graphJson,
        CancellationToken ct)
    {
        var reasons = RuntimeCheckpointRetainReasons.None;

        if (ExecutionOperationalProjectionSync.HasDurableWaits(graphJson))
            reasons |= RuntimeCheckpointRetainReasons.PendingWaits;

        if (forkChildCoordinator is not null
            && await forkChildCoordinator
                .HasPendingPhysicalJoinBranchesAsync(executionId, ct)
                .ConfigureAwait(false))
        {
            reasons |= RuntimeCheckpointRetainReasons.PendingPhysicalJoin;
        }

        return reasons;
    }

    /// <summary>
    /// 内容破棄候補の checkpoint を削除する。同じトランザクションで書いた実行の状態が終端なら、Worker 所有中でも Delete する。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 削除するかは、Engine の今の状態ではなく、そのトランザクションで書いた状態で決める。
    /// Running を書いた後に Cancel で Engine が終端になっても、所有を持つ実行の行は消さない。
    /// Checkpoint の行は所有の情報も持つので、Running のまま消えると、所有を失ったのと見分けられなくなる。
    /// </para>
    /// <para>
    /// 書いた状態が終端なら、所有中でも行を残さない（短寿命 L1 の Completed 後残りと refresh UPDATE を止める）。
    /// Running かつ所有中は lease seed 行を残し、runtime JSON は refresh しない。所有が無ければ削除する。
    /// 書いた状態が終端のときだけ <see langword="true"/> を返し、投影同期後の Unload を許可する。
    /// </para>
    /// </remarks>
    /// <returns>
    /// 投影同期後に Engine を Unload してよいとき <see langword="true"/>
    ///（終端で checkpoint 削除後）。Running 中の所有維持や非所有 Delete のみは
    /// <see langword="false"/>。
    /// </returns>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="writtenStatus">同じトランザクションで <c>executions</c> に書いた投影 status。</param>
    /// <param name="source">処理の入口で控えた所有。所有を持って始めた処理は、途中で手放していても Running の Checkpoint を消さない。所有を持たずに始めた経路は null。</param>
    /// <param name="ct">キャンセル トークン。</param>
    public async Task<bool> DiscardOrRefreshRuntimeCheckpointAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        string writtenStatus,
        ExecutionGraphSource? source,
        CancellationToken ct)
    {
        if (ExecutionProjectionStatuses.IsTerminal(writtenStatus))
        {
            await checkpointStore.DeleteAsync(uow, executionId, ct).ConfigureAwait(false);
            return true;
        }

        if (source is not null || ownership.TryGet(executionId, out _, out _))
        {
            return false;
        }

        await checkpointStore.DeleteAsync(uow, executionId, ct).ConfigureAwait(false);
        return false;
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
        var gate = PersistUnloadGates.GetOrAdd(executionId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await PersistCheckpointAndUnloadUnderGateAsync(engineExecutionId, executionId, nodeId, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
            TryRemoveIdlePersistUnloadGate(executionId, gate);
        }
    }

    /// <summary>
    /// 待ちが無い Persist+Unload ゲートを辞書から除去し Dispose する。
    /// </summary>
    /// <remarks>
    /// <see cref="ConcurrentDictionary{TKey,TValue}.TryRemove(KeyValuePair{TKey,TValue})"/> で
    /// 値一致時のみ除去し、除去後に待ちがある場合は再登録して Dispose しない。
    /// </remarks>
    private static void TryRemoveIdlePersistUnloadGate(Guid executionId, SemaphoreSlim gate)
    {
        if (!PersistUnloadGates.TryRemove(new KeyValuePair<Guid, SemaphoreSlim>(executionId, gate)))
            return;

        // Release 後に他スレッドが同一ゲートを待ち始めた場合は戻して生きたままにする。
        if (gate.CurrentCount != 1)
        {
            _ = PersistUnloadGates.TryAdd(executionId, gate);
            return;
        }

        gate.Dispose();
    }

    /// <summary>ゲート取得後の Persist + Unload 本体。</summary>
    private async Task PersistCheckpointAndUnloadUnderGateAsync(
        string engineExecutionId,
        Guid executionId,
        string nodeId,
        CancellationToken ct)
    {
        // 断面を取る前に控える（取った後だと、控えた値より古いグラフになり得る）。
        var graphSource = projection.GetGraphSourceOrNull(executionId);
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
        // 保存に使う断面も同じ 1 回の読み取りから作り、確かめた後に着いた終端を、待機の Checkpoint と一緒に書かない。
        var snapshot = engine.GetSnapshot(engineExecutionId);
        if (snapshot is { IsTerminal: true } || checkpoint.IsTerminal)
            return;

        // Unload 前に投影へ反映する（Unload 後は GetSnapshot が null になり投影キューが空振りする）。
        // snapshot 欠落時は Unknown/`{}` を書かず checkpoint のみ残す（マルチ Worker 競合で UI を壊さない）。
        string? status = null;
        string? graphJson = null;
        if (snapshot is not null)
        {
            status = ExecutionProjectionOrchestrator.MapStatus(snapshot);
            graphJson = engine.ExportExecutionGraph(engineExecutionId);
        }

        var json = JsonSerializer.Serialize(checkpoint, JsonSerializerProfiles.CamelCase);
        var updatedAt = DateTime.UtcNow;
        var (fenceLost, skippedStalePersist, alreadyTerminal) = await PersistCheckpointDocumentUnderTransactionAsync(
                new CheckpointDocumentPersistRequest(
                    executionId,
                    nodeId,
                    checkpoint,
                    json,
                    updatedAt,
                    status,
                    graphJson,
                    graphSource),
                ct)
            .ConfigureAwait(false);

        if (skippedStalePersist)
            return;

        if (alreadyTerminal)
        {
            // Engine も終端なら、終端の Checkpoint の仕上げと Unload を Worker のセッションに任せる。
            // Engine だけが動いているなら、終わった実行を進めないように降ろす。所有は Worker が処理の終わりに手放す。
            if (engine.GetSnapshot(engineExecutionId) is not { IsTerminal: true })
            {
                engine.Unload(engineExecutionId);
                logger.UnloadAfterWaitAlreadyTerminal(executionId, nodeId);
            }

            return;
        }

        // 開始時の断面が空でも、書き込み中に Join と次 Wait が進む。
        // Unload 直前にもう一度見て、進んでいればエンジンを残す。
        // 欠落した Wait は後から足さない。世代不一致のときは他 Worker が正本なので破棄する。
        if (!fenceLost && ShouldSkipForkExpansionUnloadAfterWrite(engineExecutionId, executionId, nodeId))
            return;

        // fencing 喪失時もローカル所有と Engine は必ず破棄する（docs/concepts/durability.md）。
        // DB の owner 列は触らない: TryUpsert 失敗は世代不一致＝他 Worker が正本のまま残すため。
        // メモリだけ Clear するのは「このプロセスが所有を主張しなくなる」ための意図的な非対称である。
        // 保存の間に同じ Worker の別の work item が所有を取り直していたら、所有も Engine もその処理のものなので触らない。
        if (graphSource is not null && !ownership.TryClear(executionId, graphSource.OwnerGeneration))
        {
            logger.SkipUnloadOwnershipReacquired(executionId, nodeId);
            return;
        }

        engine.Unload(engineExecutionId);

        if (fenceLost)
        {
            logger.UnloadAfterWaitFencingLost(nodeId, executionId);
            return;
        }

        logger.CheckpointUnloadedAfterWait(executionId, nodeId);

        // 保存した Checkpoint のグラフを反映する。保存の前に作った古いグラフが後からコミットしても、これで保存した断面に戻る。
        await projection.EnqueueAfterSaveAsync(executionId, ct).ConfigureAwait(false);
    }

    /// <summary>Persist ゲート内の checkpoint 文書 Upsert 入力。</summary>
    private readonly record struct CheckpointDocumentPersistRequest(
        Guid ExecutionId,
        string NodeId,
        ExecutionRuntimeCheckpoint Checkpoint,
        string CheckpointJson,
        DateTime UpdatedAt,
        string? Status,
        string? GraphJson,
        ExecutionGraphSource? GraphSource);

    /// <summary>
    /// 保存済みの checkpoint より進んでいない断面なら、保存を飛ばすことをログに残して <see langword="true"/> を返す。
    /// </summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="request">保存しようとしている断面。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>保存済みより遅れていれば <see langword="true"/>。</returns>
    private async Task<bool> IsStalePersistAsync(
        ICoreUnitOfWork uow,
        CheckpointDocumentPersistRequest request,
        CancellationToken ct)
    {
        var existingCheckpoint = await checkpointStore
            .GetByExecutionIdAsync(uow, request.ExecutionId, ct)
            .ConfigureAwait(false);
        if (existingCheckpoint is null
            || !ExecutionEngineSession.TryParseRuntimeCheckpoint(existingCheckpoint.CheckpointJson, out var stored, out _)
            || !IsRuntimeCheckpointLessAdvanced(request.Checkpoint, stored))
        {
            return false;
        }

        logger.SkipStaleCheckpointPersist(
            request.ExecutionId,
            request.NodeId,
            stored.PendingWaits.Count,
            request.Checkpoint.PendingWaits.Count,
            stored.Graph.Nodes.Count,
            request.Checkpoint.Graph.Nodes.Count);
        return true;
    }

    /// <summary>
    /// 断面に Engine の状態があれば、実行の状態とグラフを書く。
    /// </summary>
    /// <remarks>終端でないことは、呼び出し元がトランザクションの最初に実行の行をロックして確かめている。</remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="request">保存しようとしている断面。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>書き終えると完了するタスク。</returns>
    private async Task WriteCapturedProgressAsync(
        ICoreUnitOfWork uow,
        CheckpointDocumentPersistRequest request,
        CancellationToken ct)
    {
        if (request.Status is null || request.GraphJson is null)
            return;

        var execution = await executions.GetByExecutionIdAsync(uow, request.ExecutionId, ct).ConfigureAwait(false);
        if (execution is null)
            return;

        await projection.WriteProjectionAsync(
                uow,
                request.ExecutionId,
                execution.TenantId,
                request.Status,
                request.GraphJson,
                request.GraphSource,
                nodeIdToClear: null,
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Persist ゲート内トランザクション: 投影更新・checkpoint Upsert・所有クリア。
    /// </summary>
    /// <remarks>
    /// 所有を持っているときは、実行の状態・グラフ・Operational Projection を書いた後に、世代付きの Checkpoint の保存をする。
    /// 0 行（所有を失った）なら <see cref="ExecutionOwnershipLostException"/> でトランザクション全体をロールバックし、fencing 喪失として返す。
    /// 所有を失った Worker が、新しい持ち主の進めた実行の記録を古い断面で上書きしないため。
    /// 所有の行のロックを書き込みの後に取るのは、投影の更新（<c>executions</c> → 所有の行）とロックの順序をそろえ、デッドロックを避けるためである。
    /// </remarks>
    /// <returns>fencing 喪失、stale skip、実行が既に終端だったことの有無。後の 2 つでは何も書かない。</returns>
    private async Task<(bool FenceLost, bool SkippedStalePersist, bool AlreadyTerminal)> PersistCheckpointDocumentUnderTransactionAsync(
        CheckpointDocumentPersistRequest request,
        CancellationToken ct)
    {
        var skippedStalePersist = false;
        var alreadyTerminal = false;
        bool fenceLost;
        try
        {
            fenceLost = await executor.ExecuteReadCommittedAsync(
                async (uow, innerCt) =>
                {
                    alreadyTerminal = !await executions.TryLockActiveAsync(uow, request.ExecutionId, innerCt).ConfigureAwait(false);
                    if (alreadyTerminal)
                        return false;

                    skippedStalePersist = await IsStalePersistAsync(uow, request, innerCt).ConfigureAwait(false);
                    if (skippedStalePersist)
                        return false;

                    var owned = ownership.TryGet(request.ExecutionId, out _, out var generation);
                    await WriteCapturedProgressAsync(uow, request, innerCt).ConfigureAwait(false);

                    if (owned)
                    {
                        var upserted = await checkpointStore.TryUpsertRuntimeWithGenerationAsync(
                                uow,
                                new ExecutionCheckpointRuntimeUpsert(
                                    request.ExecutionId,
                                    generation,
                                    request.CheckpointJson,
                                    request.Checkpoint.SchemaVersion,
                                    request.UpdatedAt),
                                innerCt)
                            .ConfigureAwait(false);
                        // false = 世代不一致。上の書き込みごとロールバックし、DB 所有は勝者側に残す。呼び出し側でローカル Clear/Unload する。
                        if (!upserted)
                        {
                            throw ExecutionOwnershipLostException.ForGeneration(request.ExecutionId, generation);
                        }

                        await checkpointStore.TryClearOwnershipAsync(uow, request.ExecutionId, generation, innerCt)
                            .ConfigureAwait(false);
                        return false;
                    }

                    await checkpointStore.UpsertAsync(
                        uow,
                        new ExecutionCheckpointDocument
                        {
                            ExecutionId = request.ExecutionId,
                            CheckpointJson = request.CheckpointJson,
                            SchemaVersion = request.Checkpoint.SchemaVersion,
                            UpdatedAt = request.UpdatedAt
                        },
                        innerCt).ConfigureAwait(false);

                    var existing = await checkpointStore.GetByExecutionIdAsync(uow, request.ExecutionId, innerCt)
                        .ConfigureAwait(false);
                    if (existing?.OwnerWorkerId is not null)
                    {
                        await checkpointStore.TryClearOwnershipAsync(
                                uow,
                                request.ExecutionId,
                                existing.OwnerGeneration,
                                innerCt)
                            .ConfigureAwait(false);
                    }

                    return false;
                },
                ct).ConfigureAwait(false);
        }
        catch (ExecutionOwnershipLostException)
        {
            fenceLost = true;
        }

        return (fenceLost, skippedStalePersist, alreadyTerminal);
    }

    /// <summary>
    /// DB 書き込み後の断面が Fork 展開より進んでいれば Unload しない。
    /// </summary>
    /// <remarks>
    /// 開始時の Export では空でも、トランザクション中に Join と次 Wait が進む。
    /// そのエンジンを破棄しない。既に Wait が無い Join 済み実行を decide まで進める修復はしない。
    /// Export が null のときも Unload しない（既に破棄済み）。
    /// </remarks>
    /// <param name="engineExecutionId">Engine 辞書キー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="nodeId">Persist 要求元の Fork ノード ID。</param>
    /// <returns>Unload をスキップするとき true。</returns>
    private bool ShouldSkipForkExpansionUnloadAfterWrite(
        string engineExecutionId,
        Guid executionId,
        string nodeId)
    {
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
    /// 親を checkpoint から復元すると、物理 Fork の元ノードは出辺が無いため完了フロンティアとして再処理され、
    /// Fork 展開の通知がもう一度出る。この遅れた Persist が Join → 後続 State の途中で Running の断面を書いて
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
