namespace Statevia.Service.Api.Services;

/// <summary>
/// <see cref="EngineHandlerRegistrationService"/> 用のログ（<see cref="LoggerMessageAttribute"/>）。
/// </summary>
/// <remarks>EventId は投影キューから分けたときの値（70406・70407）を保つ。</remarks>
internal static partial class EngineHandlerRegistrationLogMessages
{
    [LoggerMessage(
        EventId = 70406,
        Level = LogLevel.Warning,
        Message = "Skip suspend checkpoint because execution id '{ExecutionId}' is not a Guid.")]
    public static partial void SkipSuspendCheckpointInvalidExecutionId(this ILogger logger, string executionId);

    [LoggerMessage(
        EventId = 70407,
        Level = LogLevel.Warning,
        Message = "Skip suspend checkpoint because tenant was not found for execution {ExecutionId}.")]
    public static partial void SkipSuspendCheckpointTenantNotFound(this ILogger logger, Guid executionId);
}
