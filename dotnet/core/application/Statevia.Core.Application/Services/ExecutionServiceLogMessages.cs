using Microsoft.Extensions.Logging;
using System.Diagnostics.CodeAnalysis;

namespace Statevia.Core.Application.Services;

/// <summary>
/// <see cref="ExecutionService"/> 用のログ（<see cref="LoggerMessageAttribute"/>）。
/// </summary>
internal static partial class ExecutionServiceLogMessages
{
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

    [LoggerMessage(
        EventId = 30006,
        Level = LogLevel.Information,
        Message = "Persisted runtime checkpoint and unloaded execution after start-sync. ExecutionId={executionId} TenantId={tenantId}")]
    public static partial void CheckpointUnloadedAfterStartSync(this ILogger logger, Guid executionId, Guid tenantId);

    [LoggerMessage(
        EventId = 30007,
        Level = LogLevel.Warning,
        Message = "ExportCheckpoint returned null while durable waits were present. ExecutionId={executionId}")]
    public static partial void ExportCheckpointNullWithDurableWaits(this ILogger logger, string executionId);

    [LoggerMessage(
        EventId = 30008,
        Level = LogLevel.Warning,
        Message = "Skip keep-loaded checkpoint because engine execution id is not a Guid. EngineExecutionId={engineExecutionId}")]
    public static partial void SkipKeepLoadedCheckpointInvalidExecutionId(this ILogger logger, string engineExecutionId);

    [LoggerMessage(
        EventId = 30009,
        Level = LogLevel.Warning,
        Message = "Keep-loaded checkpoint rejected by fencing. ExecutionId={executionId}")]
    public static partial void KeepLoadedCheckpointRejectedByFencing(this ILogger logger, Guid executionId);

    [LoggerMessage(
        EventId = 30010,
        Level = LogLevel.Debug,
        Message = "Unload during abandon. ExecutionId={executionId}")]
    public static partial void UnloadDuringAbandon(this ILogger logger, Exception exception, Guid executionId);

    [LoggerMessage(
        EventId = 30011,
        Level = LogLevel.Warning,
        Message = "Timed out waiting for Wait node to complete. NodeId={nodeId} ExecutionId={executionId}")]
    public static partial void WaitNodeCompletionTimedOut(this ILogger logger, string nodeId, string executionId);

    [LoggerMessage(
        EventId = 30012,
        Level = LogLevel.Warning,
        Message = "Timed out waiting for execution to quiesce after Wait resume. ExecutionId={executionId}")]
    public static partial void WaitResumeQuiesceTimedOut(this ILogger logger, string executionId);

    [LoggerMessage(
        EventId = 30013,
        Level = LogLevel.Warning,
        Message = "Skip checkpoint persist because engine execution id is not a Guid. EngineExecutionId={engineExecutionId}")]
    public static partial void SkipCheckpointPersistInvalidExecutionId(this ILogger logger, string engineExecutionId);

    [LoggerMessage(
        EventId = 30014,
        Level = LogLevel.Warning,
        Message = "ExportCheckpoint returned null; skip unload. ExecutionId={executionId} NodeId={nodeId}")]
    public static partial void ExportCheckpointNullSkipUnload(this ILogger logger, string executionId, string nodeId);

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

    [LoggerMessage(
        EventId = 30017,
        Level = LogLevel.Information,
        Message = "Synced graph snapshot from runtime checkpoint after Join unload. ExecutionId={executionId} PendingWaits={pendingWaits} CheckpointNodes={checkpointNodes}")]
    public static partial void SyncedGraphSnapshotFromRuntimeCheckpoint(
        this ILogger logger,
        Guid executionId,
        int pendingWaits,
        int checkpointNodes);

    [LoggerMessage(
        EventId = 30018,
        Level = LogLevel.Warning,
        Message = "Unload after Wait because ownership fencing was lost. NodeId={nodeId} ExecutionId={executionId}")]
    public static partial void UnloadAfterWaitFencingLost(this ILogger logger, string nodeId, Guid executionId);

    [LoggerMessage(
        EventId = 30019,
        Level = LogLevel.Information,
        Message = "Persisted runtime checkpoint and unloaded execution after Wait. ExecutionId={executionId} NodeId={nodeId}")]
    public static partial void CheckpointUnloadedAfterWait(this ILogger logger, Guid executionId, string nodeId);

    [LoggerMessage(
        EventId = 30020,
        Level = LogLevel.Information,
        Message = "Persisted runtime checkpoint and unloaded execution after projection-sync. ExecutionId={executionId}")]
    public static partial void CheckpointUnloadedAfterProjectionSync(this ILogger logger, Guid executionId);

    [LoggerMessage(
        EventId = 30021,
        Level = LogLevel.Error,
        Message = "No-progress watchdog unloaded execution. ExecutionId={executionId} ElapsedMs={elapsedMs}")]
    public static partial void NoProgressWatchdogUnloaded(this ILogger logger, Guid executionId, long elapsedMs);

    [LoggerMessage(
        EventId = 30022,
        Level = LogLevel.Information,
        Message = "Terminated unstarted execution as Cancelled without hydrate. ExecutionId={executionId} TenantId={tenantId}")]
    public static partial void UnstartedCancelTerminated(this ILogger logger, Guid executionId, Guid tenantId);

    [LoggerMessage(
        EventId = 30023,
        Level = LogLevel.Information,
        Message = "Skipped queued Start because cancel was already accepted or execution is terminal. ExecutionId={executionId} TenantId={tenantId}")]
    public static partial void QueuedStartSkippedAfterCancel(this ILogger logger, Guid executionId, Guid tenantId);

    [LoggerMessage(
        EventId = 30024,
        Level = LogLevel.Information,
        Message = "Skipped queued Start because execution is already hydrated. ExecutionId={executionId} TenantId={tenantId}")]
    public static partial void QueuedStartSkippedAlreadyHydrated(this ILogger logger, Guid executionId, Guid tenantId);

    [LoggerMessage(
        EventId = 30025,
        Level = LogLevel.Error,
        Message = "Marked unstarted execution as Failed after a permanent work item failure. ExecutionId={executionId} TenantId={tenantId}")]
    public static partial void UnstartedPermanentFailureMarked(this ILogger logger, Guid executionId, Guid tenantId);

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
        string skipReason);
}
