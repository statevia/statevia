using Microsoft.Extensions.Logging;
using Statevia.Core.Application.Infrastructure;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Engine;
using System.Text.Json;

namespace Statevia.Core.Application.Services;

/// <summary>
/// 実行投影の更新窓口（Engine か保存済みの Checkpoint → executions / operational / queue）。
/// </summary>
/// <remarks>
/// <para><see cref="IExecutionService.UpdateProjectionAsync"/> と operational sync・queue Drain/Enqueue を集約する。</para>
/// <para>checkpoint 寿命の破棄判定自体は呼び出し側（Facade）に残し、投影 tx 内でフックとして受け取る。</para>
/// </remarks>
/// <param name="engine">実行エンジン。</param>
/// <param name="executions">executions / snapshot 永続化。</param>
/// <param name="executionCursors">cursor 投影。</param>
/// <param name="executionWaits">wait 投影。</param>
/// <param name="idGenerator">ID 生成。</param>
/// <param name="executor">トランザクション実行。</param>
/// <param name="logger">構造化ログ。</param>
/// <param name="ownership">Worker 所有トラッカー（投影後 Unload 判定）。</param>
/// <param name="terminalWriteGuard">終端を書く前の確かめ。</param>
/// <param name="checkpointProjector">Engine に載っていない実行のグラフを、保存済みの Checkpoint から作る投影。</param>
/// <param name="projectionUpdateQueue">投影更新キュー。未注入時は no-op。</param>
/// <param name="forkChildCoordinator">子終端通知（任意）。</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
internal sealed class ExecutionProjectionOrchestrator(
    IExecutionEngine engine,
    IExecutionRepository executions,
    IExecutionCursorRepository executionCursors,
    IExecutionWaitRepository executionWaits,
    IIdGenerator idGenerator,
    ICoreTransactionExecutor executor,
    ILogger<ExecutionProjectionOrchestrator> logger,
    ExecutionOwnershipTracker ownership,
    ExecutionTerminalWriteGuard terminalWriteGuard,
    ExecutionCheckpointProjector checkpointProjector,
    IExecutionProjectionUpdateQueue? projectionUpdateQueue = null,
    IForkChildExecutionCoordinator? forkChildCoordinator = null)
{
    private readonly IExecutionProjectionUpdateQueue _projectionUpdateQueue =
        projectionUpdateQueue ?? NoopExecutionProjectionUpdateQueue.Instance;

    /// <summary>投影キューを drain する。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>drain が終わると完了するタスク。</returns>
    public Task DrainAsync(Guid executionId, CancellationToken ct) =>
        _projectionUpdateQueue.DrainAsync(executionId, ct);

    /// <summary>投影キューへ enqueue する。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>enqueue が終わると完了するタスク。</returns>
    public Task EnqueueAsync(Guid executionId, CancellationToken ct) =>
        _projectionUpdateQueue.EnqueueAsync(executionId, ct);

    /// <summary>Checkpoint を保存して Engine を降ろした後に、保存した Checkpoint からの投影をキューへ積む。</summary>
    /// <remarks>
    /// 取り消されて積めなくても例外にせず、ログに残す。保存と Unload は済んでいるので、ここで例外にすると、
    /// Worker が終わった処理を中断とみなす。積めなかった分は、30 秒ごとの追いつきが拾う。
    /// </remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>積むか、積むのをやめると完了するタスク。</returns>
    public async Task EnqueueAfterSaveAsync(Guid executionId, CancellationToken ct)
    {
        try
        {
            await _projectionUpdateQueue.EnqueueAsync(executionId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.ProjectionEnqueueAfterSaveCanceled(executionId);
        }
    }

    /// <summary>これから Engine から作るグラフの出どころを返す。グラフを作る前に控えて、書くときに渡す。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <returns>グラフの出どころ。このプロセスが所有を持たなければ null。</returns>
    public ExecutionGraphSource? GetGraphSourceOrNull(Guid executionId) => ownership.GetGraphSourceOrNull(executionId);

    /// <summary>
    /// Engine スナップショットから status を写像する。
    /// </summary>
    /// <param name="snapshot">Engine スナップショット。</param>
    /// <returns>投影 status 文字列。</returns>
    public static string MapStatus(ExecutionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.IsCompleted) return ExecutionProjectionStatuses.Completed;
        if (snapshot.IsCancelled) return ExecutionProjectionStatuses.Cancelled;
        if (snapshot.IsFailed) return ExecutionProjectionStatuses.Failed;
        return ExecutionProjectionStatuses.Running;
    }

    /// <summary>
    /// Engine から投影用の status / graph を組み立てる。欠落時は例外。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <returns>投影タプル。</returns>
    public (string Status, string GraphJson) BuildProjectionFromEngine(Guid executionId)
    {
        var engineId = executionId.ToString();
        var snapshot = engine.GetSnapshot(engineId);
        if (snapshot is null)
        {
            throw new InvalidOperationException(
                $"Cannot project execution '{executionId}': engine snapshot is missing.");
        }

        var graphJson = engine.ExportExecutionGraph(engineId);
        var status = MapStatus(snapshot);
        return (status, graphJson);
    }

    /// <summary>
    /// キュー更新向け。スナップショット欠落時は null を返しスキップする。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <returns>投影タプル。欠落時は各要素 null。</returns>
    public (string? Status, string? GraphJson) BuildProjectionFromEngineForQueue(Guid executionId)
    {
        var engineId = executionId.ToString();
        var snapshot = engine.GetSnapshot(engineId);
        if (snapshot is null)
        {
            logger.SkipProjectionQueueUpdateDebug(executionId);
            return (null, null);
        }

        var graphJson = engine.ExportExecutionGraph(engineId);
        var status = MapStatus(snapshot);
        return (status, graphJson);
    }

    /// <summary>
    /// cursor / wait の operational 投影を同期する。
    /// </summary>
    /// <param name="uow">同一 tx の UoW。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="status">投影 status。</param>
    /// <param name="graphJson">グラフ JSON。</param>
    /// <param name="nodeIdToClear">クリア対象 Wait nodeId。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>同期が終わると完了するタスク。</returns>
    public Task SyncOperationalProjectionAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        Guid tenantId,
        string status,
        string graphJson,
        string? nodeIdToClear,
        CancellationToken ct)
    {
        var snapshot = engine.GetSnapshot(executionId.ToString());
        var request = new ExecutionOperationalProjectionSyncRequest(
            executionId,
            tenantId,
            status,
            snapshot,
            graphJson,
            nodeIdToClear);
        return ExecutionOperationalProjectionSync.SyncAsync(
            uow,
            executionCursors,
            executionWaits,
            request,
            idGenerator,
            ct);
    }

    /// <summary>
    /// 実行の status とグラフを書き、書けたときだけ待機などの operational 投影を同期する。
    /// </summary>
    /// <remarks>
    /// 既に終端の実行へ遅れた <c>Running</c> を書こうとしたときは、何も書かずに <see langword="false"/> を返す。
    /// 呼び出し側は Checkpoint の保存・削除もしない。終わった実行に待機や Checkpoint を残さないため。
    /// 新しい持ち主か、より新しい保存のグラフが既にあるときは、グラフを書かずにログに残し、待機も古いグラフからは同期しない（戻り値は <see langword="true"/>。状態は書く）。
    /// 終端の status を書くときは <see langword="false"/> にならない。終端を固定で書く経路（合流の失敗、展開の上限）はリポジトリを直接呼ぶ。
    /// </remarks>
    /// <param name="uow">同一 tx の UoW。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="status">投影 status。</param>
    /// <param name="graphJson">グラフ JSON。</param>
    /// <param name="source">グラフの出どころ（<see cref="GetGraphSourceOrNull"/>）。所有を持たない経路と、DB のグラフをそのまま書く終端の経路は null。</param>
    /// <param name="nodeIdToClear">クリア対象 Wait nodeId。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>書いたら <see langword="true"/>。既に終端で何も書かなかったら <see langword="false"/>。</returns>
    public async Task<bool> WriteProjectionAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        Guid tenantId,
        string status,
        string graphJson,
        ExecutionGraphSource? source,
        string? nodeIdToClear,
        CancellationToken ct)
    {
        switch (await executions
            .UpdateExecutionAndSnapshotAsync(uow, executionId, status, graphJson, source, ct)
            .ConfigureAwait(false))
        {
            case ExecutionProjectionWriteResult.AlreadyTerminal:
                return false;
            case ExecutionProjectionWriteResult.StatusOnly when source is not null:
                logger.SkippedStaleEngineGraph(executionId, source.OwnerGeneration, source.CheckpointSeq);
                // 待機も古いグラフからは作らない。新しい保存が書いた待機を消さないように、解決した待機だけを消す。
                if (!string.IsNullOrWhiteSpace(nodeIdToClear))
                    await executionWaits.DeleteByNodeIdAsync(uow, executionId, nodeIdToClear, ct).ConfigureAwait(false);
                return true;
        }

        await SyncOperationalProjectionAsync(uow, executionId, tenantId, status, graphJson, nodeIdToClear, ct)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Engine 状態を executions / operational へ投影し、必要なら Unload と子終端通知を行う。Engine に載っていなければ、保存済みの Checkpoint からグラフだけを作る。
    /// </summary>
    /// <remarks>
    /// <para>書く状態が終端で、このプロセスが所有を持つときだけ、トランザクションの最初で終端の前の確かめ（<see cref="ExecutionTerminalWriteGuard"/>）をする。
    /// 所有を失っていれば <see cref="Contracts.ExecutionOwnershipLostException"/> になり、何も書かない（新しい持ち主の Checkpoint も消さない）。
    /// 終端の後始末まで済んでいれば、何も書かずに Engine を降ろす。同じ所有の間に Cancel が先に同じ終端を書いていれば、グラフを書いて Checkpoint を消す。
    /// 違う終端が先に書かれていれば（合流の失敗の <c>Failed</c> など）、状態は書き換えず、Checkpoint だけを消す。</para>
    /// <para>何も書かなかったときは、DB に書かれた終端を親へ知らせる。Engine の終端と違えば、Engine の output などは渡さない。</para>
    /// <para>書く状態が終端なら、書かなかったときも、分岐の子の終端を親へ知らせる。再開の記録など、知らせない経路が先に終端と Checkpoint の削除をコミットしていることがあるため。
    /// 知らせるのが重なっても、合流は 1 回しか進まない。</para>
    /// <para>所有を持たないときと、終端でない状態を書くときは確かめない。</para>
    /// </remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="shouldDiscardRuntimeCheckpointAsync">checkpoint 破棄候補判定。</param>
    /// <param name="discardOrRefreshRuntimeCheckpointAsync">破棄または所有中 refresh。書いた status を渡す。</param>
    /// <param name="upsertRuntimeCheckpointAsync">runtime checkpoint upsert。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>投影の更新が終わると完了するタスク。</returns>
    public async Task UpdateProjectionAsync(
        Guid executionId,
        Func<Guid, string, string, CancellationToken, Task<bool>> shouldDiscardRuntimeCheckpointAsync,
        Func<ICoreUnitOfWork, Guid, string, CancellationToken, Task<bool>> discardOrRefreshRuntimeCheckpointAsync,
        Func<ICoreUnitOfWork, string, Guid, CancellationToken, Task<bool>> upsertRuntimeCheckpointAsync,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(shouldDiscardRuntimeCheckpointAsync);
        ArgumentNullException.ThrowIfNull(discardOrRefreshRuntimeCheckpointAsync);
        ArgumentNullException.ThrowIfNull(upsertRuntimeCheckpointAsync);

        var graphSource = GetGraphSourceOrNull(executionId);
        var (status, graphJson) = BuildProjectionFromEngineForQueue(executionId);
        if (status is null || graphJson is null)
        {
            await checkpointProjector.ProjectAsync(executionId, ct).ConfigureAwait(false);
            return;
        }

        var engineExecutionId = executionId.ToString();
        // 終端を書くときは、所有の世代を控えて、トランザクションの最初で確かめる（所有が無ければ確かめずに現行どおり書く）。
        var ownerGeneration = ExecutionProjectionStatuses.IsTerminal(status)
            ? ownership.GetGenerationOrNull(executionId)
            : null;
        var (shouldUnloadAfterProjection, terminalStatusToNotify) = await executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                var check = ownerGeneration is { } heldGeneration
                    ? await terminalWriteGuard.TryCheckAsync(uow, executionId, heldGeneration, innerCt).ConfigureAwait(false)
                    : null;
                switch (check?.Decision)
                {
                    // 終端の後始末まで済んでいる。何も書かずに Engine を降ろし、親には DB に書かれた終端を知らせる。
                    case ExecutionTerminalWriteDecision.AlreadyTerminalReleased:
                        return (Unload: true, NotifyStatus: check.Value.Status);
                    // 同じ所有の間に別の経路が違う終端を書いた。終端の書き込みは終端も上書きするので、状態は書かず、Checkpoint の後始末だけをする。
                    // 同じ終端なら（Cancel が先に Cancelled を書いた）、下の書き込みでグラフを Engine に合わせて Checkpoint を消す。
                    case ExecutionTerminalWriteDecision.AlreadyTerminalOwned
                        when !string.Equals(check.Value.Status, status, StringComparison.Ordinal):
                        await discardOrRefreshRuntimeCheckpointAsync(uow, executionId, check.Value.Status, innerCt)
                            .ConfigureAwait(false);
                        return (Unload: true, NotifyStatus: check.Value.Status);
                }

                var unload = await WriteProjectionAndCheckpointAsync(
                        uow,
                        executionId,
                        status,
                        graphJson,
                        graphSource,
                        shouldDiscardRuntimeCheckpointAsync,
                        discardOrRefreshRuntimeCheckpointAsync,
                        upsertRuntimeCheckpointAsync,
                        innerCt)
                    .ConfigureAwait(false);
                return (Unload: unload, NotifyStatus: ExecutionProjectionStatuses.IsTerminal(status) ? status : null);
            },
            ct).ConfigureAwait(false);

        // Unload の前に取る。降ろした後は Engine から読めない。
        // Engine の終端と DB の終端が違うとき（別の経路が先に終端を書いた）は、Engine の文脈を親へ渡さない。
        var (childTerminalOutputJson, childTerminalStatesJson, childTerminalVarsJson) =
            string.Equals(terminalStatusToNotify, status, StringComparison.Ordinal)
                ? CaptureChildTerminalContextJson(engineExecutionId, status)
                : (null, null, null);

        if (shouldUnloadAfterProjection)
        {
            engine.Unload(engineExecutionId);
            logger.CheckpointUnloadedAfterProjectionSync(executionId);
        }

        if (terminalStatusToNotify is not null && forkChildCoordinator is not null)
        {
            await forkChildCoordinator
                .NotifyChildTerminalAsync(
                    executionId,
                    terminalStatusToNotify,
                    childTerminalOutputJson,
                    childTerminalStatesJson,
                    childTerminalVarsJson,
                    ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 実行の状態とグラフを書く。終端を書くときにこのプロセスが所有を持てば、先に終端の前の確かめをし、既に終端なら書かない。
    /// </summary>
    /// <remarks>
    /// <para>Start と再開の記録は、Engine から作った投影を書く。Engine が先に終端まで進むと、終端の状態を書くことになる。
    /// そのときに同じ Worker の投影の更新が先に終端と Checkpoint の削除をコミットしていると、書いた後に所有を確かめて「行が無い」になり、
    /// 所有を失ったと誤判定して、監査イベントと冪等の記録ごと戻していた。</para>
    /// <para>終端を書く前に <see cref="ExecutionTerminalWriteGuard.CheckAsync"/> で実行の行と所有の行をロックし、
    /// 「終端でない・一致」なら書き、「既に終端」なら書かずに <see langword="false"/> を返す。所有を失っていれば例外にする。
    /// 終端でない状態を書くときと、所有を持たないときは、<see cref="WriteProjectionAsync"/> と同じ。</para>
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="status">書く投影 status。</param>
    /// <param name="graphJson">書く実行グラフ JSON。</param>
    /// <param name="source">グラフの出どころ（<see cref="GetGraphSourceOrNull"/>）。所有を持たない経路と、DB のグラフをそのまま書く終端の経路は null。</param>
    /// <param name="nodeIdToClear">消す待機のノード ID（無ければ null）。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>状態を書いたとき <see langword="true"/>。既に終端で書かなかったとき <see langword="false"/>。</returns>
    /// <exception cref="ExecutionOwnershipLostException">終端を書く前の確かめで、所有を失っていたとき。</exception>
    public async Task<bool> WriteProjectionUnderOwnershipAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        Guid tenantId,
        string status,
        string graphJson,
        ExecutionGraphSource? source,
        string? nodeIdToClear,
        CancellationToken ct)
    {
        if (ExecutionProjectionStatuses.IsTerminal(status)
            && ownership.GetGenerationOrNull(executionId) is { } generation
            && (await terminalWriteGuard.CheckAsync(uow, executionId, generation, ct).ConfigureAwait(false)).Decision
                is not ExecutionTerminalWriteDecision.WriteTerminal)
        {
            return false;
        }

        return await WriteProjectionAsync(uow, executionId, tenantId, status, graphJson, source, nodeIdToClear, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 投影の更新のトランザクションで、実行の状態とグラフを書き、Checkpoint を消すか保存する。
    /// </summary>
    /// <returns>投影の後に Engine を降ろしてよいとき <see langword="true"/>。</returns>
    private async Task<bool> WriteProjectionAndCheckpointAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        string status,
        string graphJson,
        ExecutionGraphSource? graphSource,
        Func<Guid, string, string, CancellationToken, Task<bool>> shouldDiscardRuntimeCheckpointAsync,
        Func<ICoreUnitOfWork, Guid, string, CancellationToken, Task<bool>> discardOrRefreshRuntimeCheckpointAsync,
        Func<ICoreUnitOfWork, string, Guid, CancellationToken, Task<bool>> upsertRuntimeCheckpointAsync,
        CancellationToken innerCt)
    {
        var engineExecutionId = executionId.ToString();
        var execution = await executions.GetByExecutionIdAsync(uow, executionId, innerCt).ConfigureAwait(false);
        if (execution is null)
            return false;

        // 既に終端なら、遅れた Running は何も書かない。Engine の後始末は、終端を書いた側と Worker に任せる。
        if (!await WriteProjectionAsync(
                    uow,
                    executionId,
                    execution.TenantId,
                    status,
                    graphJson,
                    graphSource,
                    nodeIdToClear: null,
                    innerCt)
                .ConfigureAwait(false))
        {
            return false;
        }

        // durable Wait / 物理 Join 待ちが無い／終端なら checkpoint を削除する。
        // ただし Worker 所有中は lease / fencing 行を消さない（Heartbeat が世代不一致で落ちる）。
        // Unload / 終端 Delete は「書いた投影 status」が終端のときだけ。live snapshot がこの tx 中に終端しても、
        // Running の graph を書いたあとに Engine を落とすと AwaitLocal が最終投影できない。
        if (await shouldDiscardRuntimeCheckpointAsync(executionId, status, graphJson, innerCt)
                .ConfigureAwait(false))
        {
            if (!ExecutionProjectionStatuses.IsTerminal(status))
                return false;

            return await discardOrRefreshRuntimeCheckpointAsync(
                    uow,
                    executionId,
                    status,
                    innerCt)
                .ConfigureAwait(false);
        }

        var upserted = await upsertRuntimeCheckpointAsync(uow, engineExecutionId, executionId, innerCt)
            .ConfigureAwait(false);
        // 所有セッション中の Unload 境界は Worker（Await / EndOwnedSession）。投影からは落とさない。
        return upserted && !ownership.TryGet(executionId, out _, out _);
    }

    /// <summary>書いた status が終端のときだけ、<see cref="TryGetChildTerminalContextJson"/> で子の終端の文脈を取る。終端でなければ各要素 null。</summary>
    private (string? OutputJson, string? StatesJson, string? VarsJson) CaptureChildTerminalContextJson(
        string engineExecutionId,
        string status) =>
        ExecutionProjectionStatuses.IsTerminal(status)
            ? TryGetChildTerminalContextJson(engineExecutionId)
            : (null, null, null);

    /// <summary>
    /// ロード中 Engine から、子の終端 output と、子が書いた states / vars を JSON 文字列として取り出す。
    /// </summary>
    /// <remarks>
    /// Fork 到達時に親から引き継いだだけの値は含めない。含めると Join で他の枝が書いた値を古い値で上書きし得る。
    /// vars は <c>[{ "path": [...], "value": ... }]</c> の配列にする。
    /// </remarks>
    private (string? OutputJson, string? StatesJson, string? VarsJson) TryGetChildTerminalContextJson(
        string engineExecutionId)
    {
        var checkpoint = engine.ExportCheckpoint(engineExecutionId);
        if (checkpoint is null)
            return (null, null, null);

        var output = checkpoint.Context.WorkflowOutput;
        string? outputJson = null;
        if (output is not null
            && output.Value.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
        {
            outputJson = output.Value.GetRawText();
        }

        var writes = WorkflowExecutionContext.ExportBranchWrites(checkpoint.Context);
        string? statesJson = writes.States is { Count: > 0 }
            ? JsonSerializer.Serialize(writes.States, JsonSerializerProfiles.CamelCase)
            : null;
        string? varsJson = writes.VarWrites is { Count: > 0 }
            ? JsonSerializer.Serialize(writes.VarWrites, JsonSerializerProfiles.CamelCase)
            : null;

        return (outputJson, statesJson, varsJson);
    }

    private sealed class NoopExecutionProjectionUpdateQueue : IExecutionProjectionUpdateQueue
    {
        internal static readonly NoopExecutionProjectionUpdateQueue Instance = new();

        public Task EnqueueAsync(Guid executionId, CancellationToken ct) => Task.CompletedTask;

        public Task DrainAsync(Guid executionId, CancellationToken ct) => Task.CompletedTask;
    }
}
