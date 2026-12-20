namespace Statevia.Service.Api.Services;

/// <summary>
/// <see cref="ExecutionProjectionUpdateQueueService"/> 用のログ（<see cref="LoggerMessageAttribute"/>）。
/// </summary>
internal static partial class ExecutionProjectionUpdateQueueLogMessages
{
    [LoggerMessage(
        EventId = 70402,
        Level = LogLevel.Warning,
        Message = "Projection queue drain on shutdown timed out RemainingExecutions={remainingExecutions}")]
    public static partial void DrainShutdownTimeout(this ILogger logger, int remainingExecutions);

    [LoggerMessage(
        EventId = 70404,
        Level = LogLevel.Error,
        Message = "Projection update failed. Catch-up will retry ExecutionId={executionId} ConsecutiveFailures={consecutiveFailures} RetryAfterUtc={retryAfterUtc}")]
    public static partial void ProjectionUpdateFailed(
        this ILogger logger,
        Exception ex,
        Guid executionId,
        int consecutiveFailures,
        DateTime retryAfterUtc);

    [LoggerMessage(
        EventId = 70405,
        Level = LogLevel.Warning,
        Message = "Skip projection update because execution tenant was not found ExecutionId={executionId}")]
    public static partial void ExecutionTenantNotFound(this ILogger logger, Guid executionId);

    [LoggerMessage(
        EventId = 70408,
        Level = LogLevel.Warning,
        Message = "Projection queue skipped update because the worker lost ownership ExecutionId={executionId}")]
    public static partial void ProjectionSkippedOwnershipLost(this ILogger logger, Guid executionId);
}
