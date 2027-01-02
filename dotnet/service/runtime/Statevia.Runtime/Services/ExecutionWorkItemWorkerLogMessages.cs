using Microsoft.Extensions.Logging;
using System.Diagnostics.CodeAnalysis;

namespace Statevia.Runtime.Services;

/// <summary>
/// <see cref="ExecutionWorkItemWorkerHostedService"/> 用のログ（<see cref="LoggerMessageAttribute"/>）。
/// </summary>
/// <remarks>
/// work item 処理でテナントが手元にある行には <c>TenantId</c>（内部 UUID）を載せる。
/// 反復失敗やスロット数などプロセス全体の行には載せない。
/// </remarks>
internal static partial class ExecutionWorkItemWorkerLogMessages
{
    /// <summary>
    /// work item の取得の反復、またはドレインで待っていた処理が、例外で失敗したことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">発生した例外。</param>
    [LoggerMessage(
        EventId = 70001,
        Level = LogLevel.Error,
        Message = "Execution work item worker iteration failed.")]
    public static partial void WorkerIterationFailed(this ILogger logger, Exception exception);

    /// <summary>
    /// work item の処理が失敗し、再試行のために Release することを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">発生した例外。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70002,
        Level = LogLevel.Error,
        Message = "Execution work item {WorkItemId} failed. TenantId={tenantId}")]
    public static partial void WorkItemFailed(
        this ILogger logger,
        Exception exception,
        Guid workItemId,
        Guid? tenantId);

    /// <summary>
    /// 処理中に work item か所有の lease を失い、処理を中断したことを記録する。
    /// </summary>
    /// <remarks>ほかの Worker が引き継ぎうる。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70003,
        Level = LogLevel.Warning,
        Message = "Execution work item {WorkItemId} lost lease during processing; another worker may reclaim it. TenantId={tenantId}")]
    public static partial void WorkItemLeaseLost(this ILogger logger, Guid workItemId, Guid? tenantId);

    /// <summary>
    /// lease を延ばす heartbeat が例外で失敗したことを記録する。
    /// </summary>
    /// <remarks>lease の喪失として処理を中断する。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">発生した例外。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70004,
        Level = LogLevel.Warning,
        Message = "Execution work item {WorkItemId} heartbeat failed. TenantId={tenantId}")]
    public static partial void WorkItemHeartbeatFailed(
        this ILogger logger,
        Exception exception,
        Guid workItemId,
        Guid? tenantId);

    /// <summary>
    /// 実行の所有を取れず、work item を試行に数えずに Release することを記録する。
    /// </summary>
    /// <remarks>ほかの Worker がその実行を所有しているときに出る。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70005,
        Level = LogLevel.Warning,
        Message = "Execution work item {WorkItemId} could not acquire checkpoint ownership for execution {ExecutionId}. TenantId={tenantId}")]
    public static partial void WorkItemOwnershipAcquireFailed(
        this ILogger logger,
        Guid workItemId,
        Guid executionId,
        Guid tenantId);

    /// <summary>
    /// 処理の後に所有を解放できなかったことを記録する。
    /// </summary>
    /// <remarks>所有は lease が切れるまで残る。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">発生した例外。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70006,
        Level = LogLevel.Warning,
        Message = "Execution work item {WorkItemId} failed to end owned session. TenantId={tenantId}")]
    public static partial void WorkItemSessionEndFailed(
        this ILogger logger,
        Exception exception,
        Guid workItemId,
        Guid? tenantId);

    /// <summary>
    /// この Worker が載せている実行への Cancel で、処理に割り込んだことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70007,
        Level = LogLevel.Information,
        Message = "Worker interrupted locally owned execution for Cancel. ExecutionId={executionId} TenantId={tenantId}")]
    public static partial void WorkerLocalCancelInterrupt(this ILogger logger, Guid executionId, Guid? tenantId);

    /// <summary>
    /// この Worker が載せている実行への Cancel を、割り込みの前に Engine へ適用することを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70008,
        Level = LogLevel.Information,
        Message = "Worker applied Engine cancel before local IRQ. ExecutionId={executionId} TenantId={tenantId}")]
    public static partial void WorkerLocalCancelApplied(this ILogger logger, Guid executionId, Guid? tenantId);

    /// <summary>
    /// 使用中のライフサイクル（Start / Resume）のスロット数が変わったことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="activeLifecycleSlots">使用中のスロット数。</param>
    /// <param name="maxConcurrency">同時処理の上限。</param>
    [LoggerMessage(
        EventId = 70009,
        Level = LogLevel.Information,
        Message = "Worker lifecycle slots changed. ActiveLifecycleSlots={activeLifecycleSlots} MaxConcurrency={maxConcurrency}")]
    public static partial void WorkerLifecycleSlotsChanged(
        this ILogger logger,
        int activeLifecycleSlots,
        int maxConcurrency);

    /// <summary>
    /// work item を恒久の失敗、または試行の上限として終えることを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">発生した例外。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="workItemKind">work item の種別（Start / Resume / Cancel）。</param>
    /// <param name="failureReason">恒久失敗の理由。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70010,
        Level = LogLevel.Error,
        Message = "Work item permanent failure. ExecutionId={executionId} WorkItemId={workItemId} WorkItemKind={workItemKind} FailureReason={failureReason} TenantId={tenantId}")]
    [SuppressMessage(
        "Major Code Smell",
        "S107:Methods should not have too many parameters",
        Justification = "LoggerMessage のテンプレートはプレースホルダごとに引数が必要。")]
    public static partial void WorkItemPermanentFailure(
        this ILogger logger,
        Exception exception,
        Guid workItemId,
        Guid executionId,
        string workItemKind,
        string failureReason,
        Guid? tenantId);

    /// <summary>
    /// 保存された Checkpoint の形式の版がこの Worker より新しいので、新しい Worker に任せるために work item を戻したことを記録する。
    /// </summary>
    /// <remarks>実行は失敗にせず、試行にも数えない。Worker の版が混在している間だけ出る。出続けるときは、新しい版の Worker が動いていない。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">版の違いを伝える例外。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70022,
        Level = LogLevel.Warning,
        Message = "Released work item because the stored checkpoint needs a newer worker. ExecutionId={executionId} WorkItemId={workItemId} TenantId={tenantId}")]
    public static partial void WorkItemNeedsNewerWorker(
        this ILogger logger,
        Exception exception,
        Guid workItemId,
        Guid executionId,
        Guid? tenantId);

    /// <summary>
    /// ドレイン（停止の合図の後、処理中の work item が待機か終端に達するのを待つこと）を始めたことを記録する。
    /// </summary>
    /// <remarks>処理中の work item が無いときは出さない。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="inFlightCount">処理中の work item の件数。</param>
    /// <param name="drainTimeoutMs">ドレインの上限時間（ミリ秒）。</param>
    [LoggerMessage(
        EventId = 70011,
        Level = LogLevel.Information,
        Message = "Worker drain started. InFlightCount={inFlightCount} DrainTimeoutMs={drainTimeoutMs}")]
    public static partial void WorkerDrainStarted(this ILogger logger, int inFlightCount, long drainTimeoutMs);

    /// <summary>
    /// 上限時間の内に、処理中の work item が全部終わってドレインを終えたことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="elapsedMs">ドレインにかかった時間（ミリ秒）。</param>
    [LoggerMessage(
        EventId = 70012,
        Level = LogLevel.Information,
        Message = "Worker drain completed. ElapsedMs={elapsedMs}")]
    public static partial void WorkerDrainCompleted(this ILogger logger, long elapsedMs);

    /// <summary>
    /// ドレインの上限時間を過ぎたので、まだ載せている実行を打ち切って手放すことを記録する。
    /// </summary>
    /// <remarks>実行 ID は並列度の上限（64）までなので、1 件のログに並べる。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="abandonedCount">手放す実行の件数。</param>
    /// <param name="executionIds">手放す実行の ID（カンマ区切り）。</param>
    [LoggerMessage(
        EventId = 70013,
        Level = LogLevel.Warning,
        Message = "Worker drain timed out; abandoning loaded executions. AbandonedCount={abandonedCount} ExecutionIds={executionIds}")]
    public static partial void WorkerDrainTimedOut(this ILogger logger, int abandonedCount, string executionIds);

    /// <summary>
    /// ドレインの打ち切りで、所有の解放か work item の Release に失敗したことを記録する。
    /// </summary>
    /// <remarks>手放せなかった分は、lease が切れた後にほかの Worker が引き継ぐ。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">発生した例外。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70014,
        Level = LogLevel.Warning,
        Message = "Worker drain failed to abandon work item. WorkItemId={workItemId} ExecutionId={executionId} TenantId={tenantId}")]
    public static partial void WorkerDrainAbandonFailed(
        this ILogger logger,
        Exception exception,
        Guid workItemId,
        Guid executionId,
        Guid? tenantId);

    /// <summary>
    /// Cancel で割り込まれた処理がもう一度 Cancel を適用しようとしたとき、実行がすでに終端で Engine に無かったことを記録する。
    /// </summary>
    /// <remarks>割り込みの前の Cancel が適用済みなので、異常ではない。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70015,
        Level = LogLevel.Information,
        Message = "Worker skipped second cancel because the execution is already terminal. ExecutionId={executionId} TenantId={tenantId}")]
    public static partial void WorkerLocalCancelAlreadyTerminal(this ILogger logger, Guid executionId, Guid? tenantId);

    /// <summary>
    /// 実行の記録を書くトランザクションで、コミットの前に、Worker が実行の所有を失っていた（所有の世代が上がっていた）ことを記録する。
    /// </summary>
    /// <remarks>トランザクションはロールバック済み。ローカルの所有を捨てて Unload し、work item は試行に数えずに戻す。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70016,
        Level = LogLevel.Warning,
        Message = "Execution work item {WorkItemId} found the worker had lost ownership of execution {ExecutionId}; discarded local state without writing. TenantId={tenantId}")]
    public static partial void WorkItemOwnershipLost(this ILogger logger, Guid workItemId, Guid executionId, Guid? tenantId);

    /// <summary>
    /// このプロセスの別のスロットが同じ実行のセッションを開いているので、work item を処理せずに試行に数えずに戻すことを記録する。
    /// </summary>
    /// <remarks>
    /// 同じ親への <c>child.completed</c> の Resume が続けて届いたときなどに出る。異常ではない。
    /// テナントを引く前に戻すので、<c>TenantId</c> は載せない。
    /// </remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="executionId">実行 ID。</param>
    [LoggerMessage(
        EventId = 70017,
        Level = LogLevel.Information,
        Message = "Execution work item {WorkItemId} was released without counting an attempt because execution {ExecutionId} already has an owned session in this worker")]
    public static partial void WorkItemExecutionBusyInWorker(this ILogger logger, Guid workItemId, Guid executionId);

    /// <summary>
    /// 同じ実行を処理中なので戻そうとした work item を、戻せなかったことを記録する。
    /// </summary>
    /// <remarks>work item は処理していない。lease が切れた後にもう一度取れるので、取り残されない。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">発生した例外。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="executionId">実行 ID。</param>
    [LoggerMessage(
        EventId = 70018,
        Level = LogLevel.Warning,
        Message = "Execution work item {WorkItemId} for busy execution {ExecutionId} could not be released; it will be claimable after its lease expires")]
    public static partial void WorkItemBusyReleaseFailed(
        this ILogger logger,
        Exception exception,
        Guid workItemId,
        Guid executionId);

    /// <summary>
    /// 実行の所有を取る前（テナントの解決や所有の獲得）に例外になったので、work item を試行に数えずに戻すことを記録する。
    /// </summary>
    /// <remarks>
    /// 所有の無い Worker は、実行を終わらせない。試行の上限に達していても Complete せずに戻し、
    /// DB が直った後の取得で所有を取ってから、開始・再開・Cancel を適用する。
    /// </remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">発生した例外。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。解決する前なら null。</param>
    [LoggerMessage(
        EventId = 70019,
        Level = LogLevel.Warning,
        Message = "Execution work item {WorkItemId} failed before the worker took ownership of execution {ExecutionId}; released without counting an attempt. TenantId={tenantId}")]
    public static partial void WorkItemFailedBeforeOwnership(
        this ILogger logger,
        Exception exception,
        Guid workItemId,
        Guid executionId,
        Guid? tenantId);

    /// <summary>所有を手放した後に長く残っていた Engine を、定期の掃除で降ろせなかったことを記録する。</summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">発生した例外。</param>
    /// <param name="executionId">実行 ID。</param>
    [LoggerMessage(
        EventId = 70020,
        Level = LogLevel.Warning,
        Message = "A leftover engine for execution {ExecutionId} could not be unloaded")]
    public static partial void LeftoverEngineDiscardFailed(this ILogger logger, Exception exception, Guid executionId);

    /// <summary>ステップを保存できずに打ち切った実行を、ローカルだけ捨てたことを記録する。</summary>
    /// <remarks>work item と所有は残し、lease が切れた後に引き継がれる。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70021,
        Level = LogLevel.Warning,
        Message = "Execution work item {WorkItemId} stopped because a step of execution {ExecutionId} could not be saved; it will be taken over after the lease expires. TenantId={tenantId}")]
    public static partial void WorkItemStepNotSaved(this ILogger logger, Guid workItemId, Guid executionId, Guid? tenantId);

    /// <summary>この Worker が動かしている実行への再開を適用し、保存を確かめて work item を終えたことを記録する。</summary>
    /// <remarks>待機がもう閉じていて、適用するものが無かったときにも出る。そのときは、先に <c>30029</c> が出る。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70023,
        Level = LogLevel.Information,
        Message = "Resume work item {WorkItemId} was completed on the running execution {ExecutionId}. TenantId={TenantId}")]
    public static partial void LoadedExecutionResumeCompleted(this ILogger logger, Guid workItemId, Guid executionId, Guid tenantId);

    /// <summary>この Worker が動かしていた実行が降りたか、再開を保存できなかったので、work item を数えずに戻したことを記録する。</summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70024,
        Level = LogLevel.Information,
        Message = "Resume work item {WorkItemId} was released without counting an attempt because execution {ExecutionId} was unloaded or the resume was not saved. TenantId={TenantId}")]
    public static partial void LoadedExecutionResumeReleased(this ILogger logger, Guid workItemId, Guid executionId, Guid tenantId);

    /// <summary>テナントが一時停止中なので、work item を適用せず、試行に数えずに保留したことを記録する。</summary>
    /// <remarks>停止が続く間は、取り直すたびに出る。停止を解除すると、次に取ったときに適用する。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="workItemKind">work item の種別（Start / Resume / Cancel）。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70025,
        Level = LogLevel.Information,
        Message = "Execution work item {WorkItemId} ({WorkItemKind}) was held without counting an attempt because the tenant of execution {ExecutionId} is suspended. TenantId={TenantId}")]
    public static partial void WorkItemHeldForSuspendedTenant(
        this ILogger logger,
        Guid workItemId,
        string workItemKind,
        Guid executionId,
        Guid tenantId);

    /// <summary>テナントがアーカイブ済みなので、work item を適用せずに Complete することを記録する。</summary>
    /// <remarks>アーカイブは解除できないので、取り直さない。実行は終端にならずに残る。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="workItemKind">work item の種別（Start / Resume / Cancel）。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID（内部 UUID）。</param>
    [LoggerMessage(
        EventId = 70026,
        Level = LogLevel.Warning,
        Message = "Execution work item {WorkItemId} ({WorkItemKind}) is discarded without being applied because the tenant of execution {ExecutionId} is archived. TenantId={TenantId}")]
    public static partial void WorkItemDiscardedForArchivedTenant(
        this ILogger logger,
        Guid workItemId,
        string workItemKind,
        Guid executionId,
        Guid tenantId);

    /// <summary>実行かそのテナントが見つからないので、work item を適用せずに Complete することを記録する。</summary>
    /// <remarks>テナントを解決できていないので、<c>TenantId</c> は載せない。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="workItemId">work item の ID。</param>
    /// <param name="workItemKind">work item の種別（Start / Resume / Cancel）。</param>
    /// <param name="executionId">実行 ID。</param>
    [LoggerMessage(
        EventId = 70027,
        Level = LogLevel.Warning,
        Message = "Execution work item {WorkItemId} ({WorkItemKind}) is discarded without being applied because execution {ExecutionId} or its tenant was not found")]
    public static partial void WorkItemTenantNotFound(
        this ILogger logger,
        Guid workItemId,
        string workItemKind,
        Guid executionId);
}
