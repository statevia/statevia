namespace Statevia.Service.Api.Services;

/// <summary>
/// <see cref="ExecutionProjectionCatchUpHostedService"/> 用のログ（<see cref="LoggerMessageAttribute"/>）。
/// </summary>
internal static partial class ExecutionProjectionCatchUpLogMessages
{
    [LoggerMessage(
        EventId = 70411,
        Level = LogLevel.Information,
        Message = "Projection catch-up enqueued lagging executions Count={count}")]
    public static partial void LaggingProjectionsEnqueued(this ILogger logger, int count);

    [LoggerMessage(
        EventId = 70412,
        Level = LogLevel.Error,
        Message = "Projection catch-up iteration failed")]
    public static partial void CatchUpIterationFailed(this ILogger logger, Exception ex);
}
