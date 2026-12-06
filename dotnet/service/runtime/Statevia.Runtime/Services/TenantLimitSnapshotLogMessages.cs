using Microsoft.Extensions.Logging;

namespace Statevia.Runtime.Services;

/// <summary><see cref="TenantLimitSnapshot"/> 用のログ（<see cref="LoggerMessageAttribute"/>）。</summary>
/// <remarks>再読込の成功はログに出さない。上書きの値もログに出さない（値を出すのはブートストラップ CLI の変更 1 回だけ）。</remarks>
internal static partial class TenantLimitSnapshotLogMessages
{
    [LoggerMessage(EventId = 70501, Level = LogLevel.Warning, Message = "Tenant limit overrides refresh failed. Keeping the previous snapshot.")]
    public static partial void RefreshFailed(this ILogger logger, Exception exception);
}
