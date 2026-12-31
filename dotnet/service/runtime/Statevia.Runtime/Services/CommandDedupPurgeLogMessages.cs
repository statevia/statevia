using Microsoft.Extensions.Logging;

namespace Statevia.Runtime.Services;

/// <summary><see cref="CommandDedupPurgeHostedService"/> 用のログ（<see cref="LoggerMessageAttribute"/>）。</summary>
internal static partial class CommandDedupPurgeLogMessages
{
    /// <summary>期限切れの冪等キーの記録の削除が 1 回失敗した。次の周期でやり直す。</summary>
    [LoggerMessage(EventId = 70601, Level = LogLevel.Error, Message = "Expired command dedup purge iteration failed.")]
    public static partial void PurgeIterationFailed(this ILogger logger, Exception exception);

    /// <summary>期限切れの冪等キーの記録を消した。</summary>
    [LoggerMessage(EventId = 70602, Level = LogLevel.Information, Message = "Purged {Count} expired command dedup records.")]
    public static partial void ExpiredCommandDedupPurged(this ILogger logger, int count);
}
