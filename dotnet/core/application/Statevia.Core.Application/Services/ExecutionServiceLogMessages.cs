using Microsoft.Extensions.Logging;
using System.Diagnostics.CodeAnalysis;

namespace Statevia.Core.Application.Services;

/// <summary>
/// <see cref="ExecutionService"/> 用のログ（<see cref="LoggerMessageAttribute"/>）。
/// </summary>
internal static partial class ExecutionServiceLogMessages
{
    /// <summary>
    /// 投影キューの更新用に Engine から投影を組もうとしたが、実行が Engine に載っていなかったので更新を飛ばしたことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    [LoggerMessage(
        EventId = 30001,
        Level = LogLevel.Debug,
        Message = "Skip projection queue update because runtime is missing for ExecutionId={executionId}")]
    public static partial void SkipProjectionQueueUpdateDebug(this ILogger logger, Guid executionId);

    /// <summary>
    /// Serializable 永続化リトライを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="details">ログに載せる構造化プロパティ。</param>
    public static void SerializablePersistRetry(this ILogger logger, SerializablePersistRetryDetails details) =>
        SerializablePersistRetry(
            logger,
            details.TraceId,
            details.ExecutionId,
            details.TenantId,
            details.ClientEventId,
            details.Attempt,
            details.MaxAttempts,
            details.DelayMs,
            details.FailureMessage);

    /// <summary>
    /// Serializable 永続化の衝突で再試行することを記録する実体。
    /// </summary>
    /// <remarks>呼び出しは公開の <c>SerializablePersistRetry</c>（<see cref="SerializablePersistRetryDetails"/> を受け取る版）から行う。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="traceId">相関に使うトレース ID。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="clientEventId">クライアントイベント ID。</param>
    /// <param name="attempt">何回目の試行か。</param>
    /// <param name="maxAttempts">試行の上限回数。</param>
    /// <param name="delayMs">次の試行までの待機時間（ミリ秒）。</param>
    /// <param name="failureMessage">失敗した例外のメッセージ。</param>
    [LoggerMessage(
        EventId = 30002,
        Level = LogLevel.Information,
        Message = "serializable_persist_retry TraceId={traceId} ExecutionId={executionId} TenantId={tenantId} ClientEventId={clientEventId} Attempt={attempt} MaxAttempts={maxAttempts} DelayMs={delayMs} FailureMessage={failureMessage}")]
    [SuppressMessage(
        "Major Code Smell",
        "S107:Methods should not have too many parameters",
        Justification = "LoggerMessage のテンプレートはプレースホルダごとに引数が必要。")]
    private static partial void SerializablePersistRetry(
        ILogger logger,
        string traceId,
        Guid executionId,
        Guid tenantId,
        Guid clientEventId,
        int attempt,
        int maxAttempts,
        int delayMs,
        string failureMessage);

    /// <summary>
    /// イベント配送 dedup の Information ログを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="details">ログに載せる構造化プロパティ。</param>
    public static void EventDeliveryDecisionInformation(
        this ILogger logger,
        EventDeliveryDecisionDetails details) =>
        EventDeliveryDecisionInformation(
            logger,
            details.TraceId,
            details.ExecutionId,
            details.TenantId,
            details.ClientEventId,
            details.Decision,
            details.Attempt,
            details.ElapsedMs,
            details.ErrorCode);

    /// <summary>
    /// イベント配送の冪等キー（<c>event_delivery_dedup</c>）の判定を Information で記録する実体。
    /// </summary>
    /// <remarks>呼び出しは公開の <c>EventDeliveryDecisionInformation</c>（<see cref="EventDeliveryDecisionDetails"/> を受け取る版）から行う。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="traceId">相関に使うトレース ID。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="clientEventId">クライアントイベント ID。</param>
    /// <param name="decision">冪等キーの判定結果。</param>
    /// <param name="attempt">何回目の試行か。</param>
    /// <param name="elapsedMs">判定までにかかった時間（ミリ秒）。</param>
    /// <param name="errorCode">エラーコード。</param>
    [LoggerMessage(
        EventId = 30003,
        Level = LogLevel.Information,
        Message = "event_delivery_decision TraceId={traceId} ExecutionId={executionId} TenantId={tenantId} ClientEventId={clientEventId} Decision={decision} Attempt={attempt} ElapsedMs={elapsedMs} ErrorCode={errorCode}")]
    [SuppressMessage(
        "Major Code Smell",
        "S107:Methods should not have too many parameters",
        Justification = "LoggerMessage のテンプレートはプレースホルダごとに引数が必要。")]
    private static partial void EventDeliveryDecisionInformation(
        ILogger logger,
        string traceId,
        Guid executionId,
        Guid tenantId,
        Guid clientEventId,
        string decision,
        int attempt,
        long elapsedMs,
        string errorCode);

    /// <summary>
    /// イベント配送 dedup の Warning ログを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="ex">記録する例外。</param>
    /// <param name="details">ログに載せる構造化プロパティ。</param>
    public static void EventDeliveryDecisionWarning(
        this ILogger logger,
        Exception ex,
        EventDeliveryDecisionDetails details) =>
        EventDeliveryDecisionWarning(
            logger,
            ex,
            details.TraceId,
            details.ExecutionId,
            details.TenantId,
            details.ClientEventId,
            details.Decision,
            details.Attempt,
            details.ElapsedMs,
            details.ErrorCode);

    /// <summary>
    /// イベント配送の冪等キー（<c>event_delivery_dedup</c>）の判定を Warning で記録する実体。
    /// </summary>
    /// <remarks>呼び出しは公開の <c>EventDeliveryDecisionWarning</c>（<see cref="EventDeliveryDecisionDetails"/> を受け取る版）から行う。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="ex">記録する例外。</param>
    /// <param name="traceId">相関に使うトレース ID。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="clientEventId">クライアントイベント ID。</param>
    /// <param name="decision">冪等キーの判定結果。</param>
    /// <param name="attempt">何回目の試行か。</param>
    /// <param name="elapsedMs">判定までにかかった時間（ミリ秒）。</param>
    /// <param name="errorCode">エラーコード。</param>
    [LoggerMessage(
        EventId = 30004,
        Level = LogLevel.Warning,
        Message = "event_delivery_decision TraceId={traceId} ExecutionId={executionId} TenantId={tenantId} ClientEventId={clientEventId} Decision={decision} Attempt={attempt} ElapsedMs={elapsedMs} ErrorCode={errorCode}")]
    [SuppressMessage(
        "Major Code Smell",
        "S107:Methods should not have too many parameters",
        Justification = "LoggerMessage のテンプレートはプレースホルダごとに引数が必要。")]
    private static partial void EventDeliveryDecisionWarning(
        ILogger logger,
        Exception ex,
        string traceId,
        Guid executionId,
        Guid tenantId,
        Guid clientEventId,
        string decision,
        int attempt,
        long elapsedMs,
        string errorCode);

    /// <summary>
    /// イベント配送 dedup の Error ログを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="ex">記録する例外。</param>
    /// <param name="details">ログに載せる構造化プロパティ。</param>
    public static void EventDeliveryDecisionError(
        this ILogger logger,
        Exception ex,
        EventDeliveryDecisionDetails details) =>
        EventDeliveryDecisionError(
            logger,
            ex,
            details.TraceId,
            details.ExecutionId,
            details.TenantId,
            details.ClientEventId,
            details.Decision,
            details.Attempt,
            details.ElapsedMs,
            details.ErrorCode);

    /// <summary>
    /// イベント配送の冪等キー（<c>event_delivery_dedup</c>）の判定を Error で記録する実体。
    /// </summary>
    /// <remarks>呼び出しは公開の <c>EventDeliveryDecisionError</c>（<see cref="EventDeliveryDecisionDetails"/> を受け取る版）から行う。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="ex">記録する例外。</param>
    /// <param name="traceId">相関に使うトレース ID。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="clientEventId">クライアントイベント ID。</param>
    /// <param name="decision">冪等キーの判定結果。</param>
    /// <param name="attempt">何回目の試行か。</param>
    /// <param name="elapsedMs">判定までにかかった時間（ミリ秒）。</param>
    /// <param name="errorCode">エラーコード。</param>
    [LoggerMessage(
        EventId = 30005,
        Level = LogLevel.Error,
        Message = "event_delivery_decision TraceId={traceId} ExecutionId={executionId} TenantId={tenantId} ClientEventId={clientEventId} Decision={decision} Attempt={attempt} ElapsedMs={elapsedMs} ErrorCode={errorCode}")]
    [SuppressMessage(
        "Major Code Smell",
        "S107:Methods should not have too many parameters",
        Justification = "LoggerMessage のテンプレートはプレースホルダごとに引数が必要。")]
    private static partial void EventDeliveryDecisionError(
        ILogger logger,
        Exception ex,
        string traceId,
        Guid executionId,
        Guid tenantId,
        Guid clientEventId,
        string decision,
        int attempt,
        long elapsedMs,
        string errorCode);

    /// <summary>
    /// 開始の同期処理で永続化される待機に達した実行の checkpoint を保存し、Engine から外した（Unload）ことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30006,
        Level = LogLevel.Information,
        Message = "Persisted runtime checkpoint and unloaded execution after start-sync. ExecutionId={executionId} TenantId={tenantId}")]
    public static partial void CheckpointUnloadedAfterStartSync(this ILogger logger, Guid executionId, Guid tenantId);

    /// <summary>
    /// Engine に載せたまま checkpoint を保存しようとしたが、Engine の実行 ID が Guid でなかったので保存を飛ばしたことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="engineExecutionId">Engine に渡した実行 ID（辞書キー）。</param>
    [LoggerMessage(
        EventId = 30008,
        Level = LogLevel.Warning,
        Message = "Skip keep-loaded checkpoint because engine execution id is not a Guid. EngineExecutionId={engineExecutionId}")]
    public static partial void SkipKeepLoadedCheckpointInvalidExecutionId(this ILogger logger, string engineExecutionId);

    /// <summary>
    /// Engine に載せたままの checkpoint の保存が、所有の世代（<c>owner_generation</c>）の不一致で拒まれたことを記録する。
    /// </summary>
    /// <remarks>別の Worker が所有を引き継いだときに起きる。書き込みはしない。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    [LoggerMessage(
        EventId = 30009,
        Level = LogLevel.Warning,
        Message = "Keep-loaded checkpoint rejected by fencing. ExecutionId={executionId}")]
    public static partial void KeepLoadedCheckpointRejectedByFencing(this ILogger logger, Guid executionId);

    /// <summary>
    /// 所有を手放すときの Engine からの Unload が例外で失敗したことを記録する。
    /// </summary>
    /// <remarks>手放しはベストエフォートで、失敗しても Worker は止めない。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">Unload が投げた例外。</param>
    /// <param name="executionId">実行 ID。</param>
    [LoggerMessage(
        EventId = 30010,
        Level = LogLevel.Debug,
        Message = "Unload during abandon. ExecutionId={executionId}")]
    public static partial void UnloadDuringAbandon(this ILogger logger, Exception exception, Guid executionId);

    /// <summary>
    /// 待機の再開後、待機のノードが完了するのを待ったが時間内に完了しなかったことを記録する。
    /// </summary>
    /// <remarks>待つのをやめて処理を続ける。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="nodeId">待機のノード ID。</param>
    /// <param name="executionId">Engine に渡した実行 ID（辞書キー）。</param>
    [LoggerMessage(
        EventId = 30011,
        Level = LogLevel.Warning,
        Message = "Timed out waiting for Wait node to complete. NodeId={nodeId} ExecutionId={executionId}")]
    public static partial void WaitNodeCompletionTimedOut(this ILogger logger, string nodeId, string executionId);

    /// <summary>
    /// 待機の再開後または物理 Join の完了後に、実行が落ち着くのを待ったが時間内に落ち着かなかったことを記録する。
    /// </summary>
    /// <remarks>呼び出しは <c>ExecutionWaitEventService.WaitForEngineQuiescedAfterWaitAsync</c>（待機の再開後）と <c>ExecutionForkJoinCoordinator.WaitForPhysicalJoinSettlementAsync</c>（物理 Join の完了後）の 2 か所。どちらも 10 ミリ秒間隔で最大 200 回待ったあと、待つのをやめて処理を続ける。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">Engine に渡した実行 ID（辞書キー）。</param>
    [LoggerMessage(
        EventId = 30012,
        Level = LogLevel.Warning,
        Message = "Timed out waiting for execution to quiesce after Wait resume. ExecutionId={executionId}")]
    public static partial void WaitResumeQuiesceTimedOut(this ILogger logger, string executionId);

    /// <summary>
    /// checkpoint を保存して Unload しようとしたが、Engine の実行 ID が Guid でなかったので保存を飛ばしたことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="engineExecutionId">Engine に渡した実行 ID（辞書キー）。</param>
    [LoggerMessage(
        EventId = 30013,
        Level = LogLevel.Warning,
        Message = "Skip checkpoint persist because engine execution id is not a Guid. EngineExecutionId={engineExecutionId}")]
    public static partial void SkipCheckpointPersistInvalidExecutionId(this ILogger logger, string engineExecutionId);

    /// <summary>
    /// Engine の checkpoint の書き出しが null を返したので、Unload を飛ばしたことを記録する。
    /// </summary>
    /// <remarks>実行が既に Engine から外れているときに起きる。保存の前（何も書かない）と、保存の後の再確認（checkpoint は書き終わっていて、スナップショットが取れたときは投影も書き終わっている。Unload だけ飛ばす）の 2 か所から出る。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">Engine に渡した実行 ID（辞書キー）。</param>
    /// <param name="nodeId">保存を要求したノード ID（待機のノード、または Fork の元ノード）。</param>
    [LoggerMessage(
        EventId = 30014,
        Level = LogLevel.Warning,
        Message = "ExportCheckpoint returned null; skip unload. ExecutionId={executionId} NodeId={nodeId}")]
    public static partial void ExportCheckpointNullSkipUnload(this ILogger logger, string executionId, string nodeId);

    /// <summary>
    /// 保存しようとした checkpoint が保存済みのものより古いので、上書きせずに保存と Unload を飛ばしたことを記録する。
    /// </summary>
    /// <remarks>古いとみなすのは、保存しようとした checkpoint が終端でなく、ノードが少ないか、保存済みにあった待機が消えて実行中の状態も無いとき。古い断面で新しい待機の状態を消さないための防御。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="nodeId">保存を要求したノード ID（待機のノード、または Fork の元ノード）。</param>
    /// <param name="storedPendingWaits">保存済みの checkpoint の待機の数。</param>
    /// <param name="incomingPendingWaits">保存しようとした checkpoint の待機の数。</param>
    /// <param name="storedNodes">保存済みの checkpoint のノードの数。</param>
    /// <param name="incomingNodes">保存しようとした checkpoint のノードの数。</param>
    [LoggerMessage(
        EventId = 30015,
        Level = LogLevel.Warning,
        Message = "Skip stale checkpoint persist that would overwrite newer Wait state. ExecutionId={executionId} NodeId={nodeId} StoredPendingWaits={storedPendingWaits} IncomingPendingWaits={incomingPendingWaits} StoredNodes={storedNodes} IncomingNodes={incomingNodes}")]
    public static partial void SkipStaleCheckpointPersist(
        this ILogger logger,
        Guid executionId,
        string nodeId,
        int storedPendingWaits,
        int incomingPendingWaits,
        int storedNodes,
        int incomingNodes);

    /// <summary>
    /// Fork の展開から遅れて届いた保存と Unload の要求のうち、実行が既に Fork の先へ進んでいたので Unload を飛ばしたことを記録する。
    /// </summary>
    /// <remarks>遅れた Unload で、待機の登録の前後にある判定を潰さないための防御。保存の前（何も書かない）と、保存の後の再確認（checkpoint は書き終わっていて、スナップショットが取れたときは投影も書き終わっている。Unload だけ飛ばす）の 2 か所から出る。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="forkNodeId">保存を要求した Fork の元ノード ID（種別は Fork に限らず、Start や Wait のこともある）。</param>
    /// <param name="activeStates">実行中の状態の数。</param>
    /// <param name="pendingWaits">解消されていない待機の数。</param>
    [LoggerMessage(
        EventId = 30016,
        Level = LogLevel.Information,
        Message = "Skip delayed Fork expansion unload; execution already progressed past Fork wait. ExecutionId={executionId} ForkNodeId={forkNodeId} ActiveStates={activeStates} PendingWaits={pendingWaits}")]
    public static partial void SkipForkExpansionUnloadAlreadyProgressed(
        this ILogger logger,
        Guid executionId,
        string forkNodeId,
        int activeStates,
        int pendingWaits);

    /// <summary>
    /// 保存済みの Checkpoint からグラフを作って反映したことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="checkpointSeq">反映した保存の連番。</param>
    [LoggerMessage(
        EventId = 30017,
        Level = LogLevel.Debug,
        Message = "Projected execution graph from runtime checkpoint. ExecutionId={executionId} CheckpointSeq={checkpointSeq}")]
    public static partial void ProjectedGraphFromCheckpoint(
        this ILogger logger,
        Guid executionId,
        long checkpointSeq);

    /// <summary>
    /// 新しい持ち主か、より新しい保存のグラフが既にあるので、Engine から作った古いグラフを書かなかったことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ownerGeneration">グラフを作った所有の世代。</param>
    /// <param name="checkpointSeq">グラフを作った所有を獲得した時点の保存の連番。</param>
    [LoggerMessage(
        EventId = 30032,
        Level = LogLevel.Information,
        Message = "Skipped stale execution graph built from engine. ExecutionId={executionId} OwnerGeneration={ownerGeneration} CheckpointSeq={checkpointSeq}")]
    public static partial void SkippedStaleEngineGraph(
        this ILogger logger,
        Guid executionId,
        long ownerGeneration,
        long checkpointSeq);

    /// <summary>保存の後の投影を、取り消されたので積まなかったことを記録する。グラフは追いつきが直す。</summary>
    /// <param name="logger">出力先のロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    [LoggerMessage(
        EventId = 30033,
        Level = LogLevel.Information,
        Message = "Projection enqueue after checkpoint save was canceled; catch-up will project it. ExecutionId={executionId}")]
    public static partial void ProjectionEnqueueAfterSaveCanceled(
        this ILogger logger,
        Guid executionId);

    /// <summary>
    /// 待機に達した後、または Fork の展開の後の checkpoint の保存で所有の世代の不一致（fencing の喪失）が起き、checkpoint を保存せずに（投影は書いたうえで）Engine から外したことを記録する。
    /// </summary>
    /// <remarks>DB の所有の列は変えず、このプロセスの所有と Engine だけを破棄する。別の Worker が正本を持つ。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="nodeId">保存を要求したノード ID（待機のノード、または Fork の元ノード）。</param>
    /// <param name="executionId">実行 ID。</param>
    [LoggerMessage(
        EventId = 30018,
        Level = LogLevel.Warning,
        Message = "Unload after Wait because ownership fencing was lost. NodeId={nodeId} ExecutionId={executionId}")]
    public static partial void UnloadAfterWaitFencingLost(this ILogger logger, string nodeId, Guid executionId);

    /// <summary>
    /// 待機に達した実行、または Fork を展開した実行の checkpoint を保存し、Engine から外した（Unload）ことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="nodeId">保存を要求したノード ID（待機のノード、または Fork の元ノード）。</param>
    [LoggerMessage(
        EventId = 30019,
        Level = LogLevel.Information,
        Message = "Persisted runtime checkpoint and unloaded execution after Wait. ExecutionId={executionId} NodeId={nodeId}")]
    public static partial void CheckpointUnloadedAfterWait(this ILogger logger, Guid executionId, string nodeId);

    /// <summary>
    /// 待機の保存の前に実行の終端がコミットされていたので、checkpoint を保存せずに Engine から外した（Unload）ことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="nodeId">保存を要求したノード ID（待機のノード、または Fork の元ノード）。</param>
    [LoggerMessage(
        EventId = 30031,
        Level = LogLevel.Information,
        Message = "Unloaded execution without persisting the Wait because it had already reached a terminal state. ExecutionId={executionId} NodeId={nodeId}")]
    public static partial void UnloadAfterWaitAlreadyTerminal(this ILogger logger, Guid executionId, string nodeId);

    /// <summary>
    /// 進まない実行の見張り（no-progress watchdog）が、時間切れの実行を Engine から外したことを記録する。
    /// </summary>
    /// <remarks>外す前の checkpoint の保存は、待機か未完了の物理 Join があるときだけ行う。待機があるときは見張りの前に別の経路で保存して外すので、ここで保存するのはほぼ未完了の物理 Join があるときに限られる。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="elapsedMs">進まなかった時間（ミリ秒）。</param>
    [LoggerMessage(
        EventId = 30021,
        Level = LogLevel.Error,
        Message = "No-progress watchdog unloaded execution. ExecutionId={executionId} ElapsedMs={elapsedMs}")]
    public static partial void NoProgressWatchdogUnloaded(this ILogger logger, Guid executionId, long elapsedMs);

    /// <summary>
    /// Engine に載せる前の実行を、載せずに Cancelled で終えたことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30022,
        Level = LogLevel.Information,
        Message = "Terminated unstarted execution as Cancelled without hydrate. ExecutionId={executionId} TenantId={tenantId}")]
    public static partial void UnstartedCancelTerminated(this ILogger logger, Guid executionId, Guid tenantId);

    /// <summary>
    /// キューの開始の work item を、キャンセルを受け付け済みか実行が終端なので何もせずに終えたことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30023,
        Level = LogLevel.Information,
        Message = "Skipped queued Start because cancel was already accepted or execution is terminal. ExecutionId={executionId} TenantId={tenantId}")]
    public static partial void QueuedStartSkippedAfterCancel(this ILogger logger, Guid executionId, Guid tenantId);

    /// <summary>
    /// キューの開始の work item を、実行が既に Engine に載ったことがある（実行グラフか checkpoint がある）ので何もせずに終えたことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30024,
        Level = LogLevel.Information,
        Message = "Skipped queued Start because execution is already hydrated. ExecutionId={executionId} TenantId={tenantId}")]
    public static partial void QueuedStartSkippedAlreadyHydrated(this ILogger logger, Guid executionId, Guid tenantId);

    /// <summary>
    /// Engine に載せる前の実行を、work item の恒久的な失敗で Failed にしたことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30025,
        Level = LogLevel.Error,
        Message = "Marked unstarted execution as Failed after a permanent work item failure. ExecutionId={executionId} TenantId={tenantId}")]
    public static partial void UnstartedPermanentFailureMarked(this ILogger logger, Guid executionId, Guid tenantId);

    /// <summary>
    /// 未分類の例外で試行の上限に達したが、実行が既に Engine に載ったことがあるので Failed にせず checkpoint を残したことを記録する。
    /// </summary>
    /// <remarks>実行には <c>restartLost</c> を付ける。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30026,
        Level = LogLevel.Warning,
        Message = "Kept checkpoint after unclassified attempt limit on a hydrated execution. ExecutionId={executionId} TenantId={tenantId}")]
    public static partial void HydratedAttemptLimitKeptCheckpoint(this ILogger logger, Guid executionId, Guid tenantId);

    /// <summary>
    /// 最初の待機より前でプロセスが止まった実行を、開始の work item を取り直したときに Failed にしたことを記録する。
    /// </summary>
    /// <remarks>input・output・例外の本文は出さない。閉じたノードが無いとき（ノードの完了と次の開始のあいだで止まった）は件数 0、状態名は空。実行グラフ JSON を読めなかったときは書き換えずに Failed にし、<c>GraphReadable=false</c> で区別する。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="interruptedNodeCount">失敗理由を残したノードの数。</param>
    /// <param name="stateName">最初に閉じたノードの状態名。</param>
    /// <param name="failureCode">ノードに残した公開コード。</param>
    /// <param name="graphReadable">実行グラフ JSON を読めたか。</param>
    [LoggerMessage(
        EventId = 30027,
        Level = LogLevel.Warning,
        Message = "Marked execution as Failed because the process running it stopped before its first Wait. ExecutionId={executionId} TenantId={tenantId} InterruptedNodeCount={interruptedNodeCount} StateName={stateName} FailureCode={failureCode} GraphReadable={graphReadable}")]
    public static partial void InterruptedExecutionMarkedFailed(
        this ILogger logger,
        Guid executionId,
        Guid tenantId,
        int interruptedNodeCount,
        string stateName,
        string failureCode,
        bool graphReadable);

    /// <summary>HTTP の再開・イベント送信を受け付け、<c>Resume</c> の work item を積んだことを記録する。</summary>
    /// <remarks>適用（Engine で待機を解消すること）は Worker が後で行う。イベント送信では、照合した待機のノード ID と許可イベントの表記を出す。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="nodeId">再開する待機のノード ID。</param>
    /// <param name="eventName">再開のイベント名。</param>
    [LoggerMessage(
        EventId = 30028,
        Level = LogLevel.Information,
        Message = "Accepted wait resume and enqueued a Resume work item. ExecutionId={executionId} TenantId={tenantId} NodeId={nodeId} EventName={eventName}")]
    public static partial void WaitMutationAccepted(
        this ILogger logger,
        Guid executionId,
        Guid tenantId,
        string nodeId,
        string eventName);

    /// <summary>Worker が <c>Resume</c> の work item を適用する直前に、checkpoint から載せた実行に指す待機がもう無かったので何もせずに終えたことを記録する。</summary>
    /// <remarks>受け付けてから適用するまでに待機が解消された（同じ待機への 2 つ目、別の入口の再開、別の待機へ進んだ後）。再試行せず、実行を失敗にせず、<c>EventPublished</c> も残さない。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="nodeId">work item が指した待機のノード ID。</param>
    /// <param name="eventName">work item のイベント名。</param>
    /// <param name="skipReason">照合が外れた理由（<c>WaitNotActive</c> / <c>EventNotAllowed</c>）。</param>
    [LoggerMessage(
        EventId = 30029,
        Level = LogLevel.Information,
        Message = "Skipped Resume because it no longer matches an active wait. ExecutionId={executionId} TenantId={tenantId} NodeId={nodeId} EventName={eventName} SkipReason={skipReason}")]
    public static partial void ResumeSkippedWaitNoLongerActive(
        this ILogger logger,
        Guid executionId,
        Guid tenantId,
        string nodeId,
        string eventName,
        WaitDeliveryOutcome skipReason);

    /// <summary>
    /// 開始前と判定した Cancel が、書き込みのトランザクションで確かめ直すと開始前でなくなっていたので、開始前の終端として書かなかったことを記録する。
    /// </summary>
    /// <remarks>判定のあとに実行が終端になったか、正当な runtime checkpoint が保存された。この後は開始済みの実行と同じ Cancel の経路へ進む。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30030,
        Level = LogLevel.Information,
        Message = "Skipped unstarted cancel because the execution is no longer unstarted. ExecutionId={executionId} TenantId={tenantId}")]
    public static partial void UnstartedCancelNoLongerUnstarted(this ILogger logger, Guid executionId, Guid tenantId);

    /// <summary>
    /// 所有を手放した後に Engine が終端に着いていたので、終端を書かずに Engine から降ろしたことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    [LoggerMessage(
        EventId = 30034,
        Level = LogLevel.Warning,
        Message = "Unloaded a terminal engine without recording it because the worker no longer holds ownership. ExecutionId={executionId}")]
    public static partial void UnloadedUnownedTerminalEngine(this ILogger logger, Guid executionId);

    /// <summary>
    /// 終端を記録するときに、取り消しに応じない Action のノードが残っていたので、未完了のまま記録することを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="elapsedMs">待った時間（ミリ秒）。</param>
    [LoggerMessage(
        EventId = 30035,
        Level = LogLevel.Warning,
        Message = "Recorded the terminal checkpoint while action nodes were still running. ExecutionId={executionId} ElapsedMs={elapsedMs}")]
    public static partial void TerminalRecordedWithRunningNodes(this ILogger logger, string executionId, long elapsedMs);

    /// <summary>
    /// 保存の間に同じ Worker の別の work item が所有を取り直したので、所有と Engine に触らなかったことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="nodeId">保存のきっかけになったノード ID。</param>
    [LoggerMessage(
        EventId = 30036,
        Level = LogLevel.Information,
        Message = "Kept the engine loaded because ownership was reacquired while the checkpoint was saved. ExecutionId={executionId} NodeId={nodeId}")]
    public static partial void SkipUnloadOwnershipReacquired(this ILogger logger, Guid executionId, string nodeId);

    /// <summary>
    /// 前の所有が残した古い Engine を降ろしたことを記録する。実行は保存済みの Checkpoint から続く。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    [LoggerMessage(
        EventId = 30037,
        Level = LogLevel.Warning,
        Message = "Unloaded a stale engine left by an earlier ownership. ExecutionId={executionId}")]
    public static partial void UnloadedStaleEngine(this ILogger logger, Guid executionId);

    /// <summary>
    /// 合流を処理している間に、その Fork の展開の処理が遅れて届いたので、待機として保存しなかったことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="nodeId">Fork の元ノードの ID。</param>
    [LoggerMessage(
        EventId = 30038,
        Level = LogLevel.Information,
        Message = "Skipped the repeated Fork expansion checkpoint because its join is in progress. ExecutionId={executionId} NodeId={nodeId}")]
    public static partial void SkipForkExpansionPersistWhileJoining(this ILogger logger, Guid executionId, string nodeId);

    /// <summary>
    /// Checkpoint を消す前のグラフの反映に失敗したので、グラフが古いまま実行を終端にすることを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">反映の失敗。</param>
    /// <param name="executionId">実行 ID。</param>
    [LoggerMessage(
        EventId = 30039,
        Level = LogLevel.Error,
        Message = "Failed to project the saved checkpoint before discarding it; the graph stays behind. ExecutionId={executionId}")]
    public static partial void ProjectBeforeDiscardFailed(this ILogger logger, Exception exception, Guid executionId);

    /// <summary>
    /// 適用した再開が保存されていないので、適用済みと記録せずに、保存済みの待機からやり直すことを記録する。
    /// </summary>
    /// <remarks>続けて出るときは、Engine の実行の枠が埋まっていて、再開が進めていない可能性がある。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="nodeId">再開した待機のノード ID。</param>
    [LoggerMessage(
        EventId = 30040,
        Level = LogLevel.Warning,
        Message = "The applied resume was not saved and will be applied again. ExecutionId={executionId} NodeId={nodeId}")]
    public static partial void AppliedResumeNotSaved(this ILogger logger, Guid executionId, string nodeId);

    /// <summary>
    /// 分岐の子の終わりを待つ親を Checkpoint から載せ直しただけで、進むものが無いので、保存せずに Engine から降ろしたことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    [LoggerMessage(
        EventId = 30041,
        Level = LogLevel.Information,
        Message = "Unloaded a restored parent that only waits for its fork children. ExecutionId={executionId}")]
    public static partial void UnloadedRestoredJoinWait(this ILogger logger, Guid executionId);
}
