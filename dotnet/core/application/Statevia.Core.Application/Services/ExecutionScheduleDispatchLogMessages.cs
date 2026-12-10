using Microsoft.Extensions.Logging;

namespace Statevia.Core.Application.Services;

/// <summary>
/// <see cref="ExecutionScheduleDispatchService"/> 用のログ（<see cref="LoggerMessageAttribute"/>）。
/// </summary>
internal static partial class ExecutionScheduleDispatchLogMessages
{
    /// <summary>
    /// 定期実行の発火で実行を開始したことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="scheduleId">定期実行の ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="executionId">開始した実行の ID。</param>
    [LoggerMessage(
        EventId = 30101,
        Level = LogLevel.Information,
        Message = "Schedule fire started. ScheduleId={scheduleId} TenantId={tenantId} ExecutionId={executionId}")]
    public static partial void ScheduleFireStarted(
        this ILogger logger,
        Guid scheduleId,
        Guid tenantId,
        Guid executionId);

    /// <summary>
    /// 同時実行の設定が「スキップ」で、前の発火の実行がまだ終端でないので、今回の発火を飛ばしたことを記録する。
    /// </summary>
    /// <remarks>飛ばした発火も実行履歴（<c>ExecutionScheduleRunOutcomes.SkippedOverlap</c>、値は <c>skipped_overlap</c>）に残す。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="scheduleId">定期実行の ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30102,
        Level = LogLevel.Information,
        Message = "Schedule fire skipped overlap. ScheduleId={scheduleId} TenantId={tenantId}")]
    public static partial void ScheduleFireSkippedOverlap(this ILogger logger, Guid scheduleId, Guid tenantId);

    /// <summary>
    /// 次の発火の時刻も既に過ぎていたので、遅れた発火をせずに次の発火の時刻を現在より後へ進めたことを記録する。
    /// </summary>
    /// <remarks>プロセスが止まっていた間の発火は、まとめて実行し直さない。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="scheduleId">定期実行の ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30103,
        Level = LogLevel.Information,
        Message = "Schedule fire missed slot. ScheduleId={scheduleId} TenantId={tenantId}")]
    public static partial void ScheduleFireMissedSlot(this ILogger logger, Guid scheduleId, Guid tenantId);

    /// <summary>
    /// 定期実行の発火（手動の実行を含む）が失敗したことを記録する。
    /// </summary>
    /// <remarks>cron 式や時刻帯が不正なとき（<c>VALIDATION_ERROR</c>）、テナントが有効でないか実行するサービスアカウントが使えないとき（<c>START_FAILED</c>）、実行の開始が例外で失敗したとき（例外を写像したコード）に出る。システムの定期実行の失敗では出さない（集計の例外では <c>ScheduleFireStartException</c>（30107）だけを出す）。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="scheduleId">定期実行の ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="errorCode">実行履歴に残したエラーコード。</param>
    [LoggerMessage(
        EventId = 30104,
        Level = LogLevel.Warning,
        Message = "Schedule fire failed. ScheduleId={scheduleId} TenantId={tenantId} ErrorCode={errorCode}")]
    public static partial void ScheduleFireFailed(
        this ILogger logger,
        Guid scheduleId,
        Guid tenantId,
        string? errorCode);

    /// <summary>
    /// 定期実行の手動の実行（<c>POST /v1/schedules/{id}/run</c>）で実行を開始したことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="scheduleId">定期実行の ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="executionId">開始した実行の ID。</param>
    [LoggerMessage(
        EventId = 30105,
        Level = LogLevel.Information,
        Message = "Schedule manual run started. ScheduleId={scheduleId} TenantId={tenantId} ExecutionId={executionId}")]
    public static partial void ScheduleManualRunStarted(
        this ILogger logger,
        Guid scheduleId,
        Guid tenantId,
        Guid executionId);

    /// <summary>
    /// システムの定期実行（滞留した実行のレポート）が件数を数え終えたことを記録する。
    /// </summary>
    /// <remarks>ログに出すのはテナント ID と件数だけ。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="stuckExecutionCount">滞留した実行の件数。</param>
    /// <param name="failedScheduleRunCount">失敗した定期実行の実行履歴の件数。</param>
    [LoggerMessage(
        EventId = 30106,
        Level = LogLevel.Information,
        Message = "Stuck execution report completed. TenantId={tenantId} StuckExecutionCount={stuckExecutionCount} FailedScheduleRunCount={failedScheduleRunCount}")]
    public static partial void StuckExecutionReportCompleted(
        this ILogger logger,
        Guid tenantId,
        int stuckExecutionCount,
        int failedScheduleRunCount);

    /// <summary>
    /// 定期実行の発火（手動の実行を含む）で、実行の開始またはシステムの定期実行の集計が例外で失敗したことを記録する。
    /// </summary>
    /// <remarks>実行の開始の失敗では、続けて <c>ScheduleFireFailed</c>（30104）も出す。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">失敗の例外。</param>
    /// <param name="scheduleId">定期実行の ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30107,
        Level = LogLevel.Warning,
        Message = "Schedule fire Start failed. ScheduleId={scheduleId} TenantId={tenantId}")]
    public static partial void ScheduleFireStartException(
        this ILogger logger,
        Exception exception,
        Guid scheduleId,
        Guid tenantId);
}
