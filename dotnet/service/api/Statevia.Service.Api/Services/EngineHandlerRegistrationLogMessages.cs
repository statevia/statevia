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

    /// <summary>ステップの保存に失敗し、間隔を空けてやり直すことを記録する。</summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">発生した例外。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="attempt">失敗した回数。</param>
    /// <param name="delayMs">次に試すまでの時間（ミリ秒）。</param>
    [LoggerMessage(
        EventId = 70413,
        Level = LogLevel.Warning,
        Message = "Saving a step of execution {ExecutionId} failed (attempt {Attempt}); retrying in {DelayMs} ms.")]
    public static partial void StepSaveRetrying(this ILogger logger, Exception exception, Guid executionId, int attempt, double delayMs);

    /// <summary>ステップを保存できないまま上限に達し、Engine を打ち切ったことを記録する。</summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">最後に発生した例外。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="attempts">試した回数。</param>
    [LoggerMessage(
        EventId = 70414,
        Level = LogLevel.Error,
        Message = "Saving a step of execution {ExecutionId} failed {Attempts} times; the engine was aborted.")]
    public static partial void StepSaveAborted(this ILogger logger, Exception exception, Guid executionId, int attempts);

    /// <summary>ステップの後の投影の更新を積めなかったことを記録する。実行は止めない。</summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">発生した例外。</param>
    /// <param name="executionId">実行 ID。</param>
    [LoggerMessage(
        EventId = 70415,
        Level = LogLevel.Warning,
        Message = "Could not enqueue a projection update after a step of execution {ExecutionId}; the execution continues.")]
    public static partial void StepProjectionEnqueueFailed(this ILogger logger, Exception exception, Guid executionId);
}
