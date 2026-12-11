using Microsoft.Extensions.Logging;

namespace Statevia.Runtime.Services;

/// <summary>
/// Worker の停止で、処理中の work item を待機か終端まで待ち（ドレイン）、上限時間を過ぎたら打ち切る。
/// </summary>
/// <remarks>
/// <para>
/// 停止の合図（新しい work item の取得を止める）と、処理の打ち切りを分けるためのクラス。
/// 処理中の work item には、停止の合図ではなく <see cref="AbortToken"/> を渡す。
/// </para>
/// <para>ドレインの上限時間は <see cref="Configuration.WorkerRuntimeOptions.DrainTimeout"/>。0 なら待たずに打ち切る。</para>
/// </remarks>
/// <param name="drainTimeout">ドレインの上限時間。</param>
/// <param name="timeProvider">上限時間の計測に使う時計。</param>
/// <param name="logger">構造化ログ。</param>
internal sealed class WorkerDrainCoordinator(
    TimeSpan drainTimeout,
    TimeProvider timeProvider,
    ILogger logger) : IDisposable
{
    private readonly CancellationTokenSource _abortCts = new();

    /// <summary>処理中の work item を打ち切るトークン。ドレインの上限時間を過ぎるまで発火しない。</summary>
    public CancellationToken AbortToken => _abortCts.Token;

    /// <summary>
    /// 処理中の work item が全部終わるまで待つ。上限時間を過ぎたら <see cref="AbortToken"/> を発火し、処理が抜けるのを待つ。
    /// </summary>
    /// <remarks>取得を止めた後に 1 回だけ呼ぶ。処理中の work item が無ければすぐ戻り、ログも出さない。</remarks>
    /// <param name="inFlight">処理中の work item が全部終わると完了するタスク。</param>
    /// <param name="inFlightCount">処理中の work item の件数。</param>
    /// <param name="getLoadedExecutionIds">まだ載せている実行の ID を返す。上限時間切れのログに出す。</param>
    /// <returns>ドレインが終わると完了するタスク。上限時間を過ぎたときは、打ち切った処理が抜けると完了する。</returns>
    public async Task DrainAsync(Task inFlight, int inFlightCount, Func<IReadOnlyList<Guid>> getLoadedExecutionIds)
    {
        ArgumentNullException.ThrowIfNull(inFlight);
        ArgumentNullException.ThrowIfNull(getLoadedExecutionIds);
        if (inFlightCount == 0)
        {
            await inFlight.ConfigureAwait(false);
            return;
        }

        logger.WorkerDrainStarted(inFlightCount, (long)drainTimeout.TotalMilliseconds);
        var startedAt = timeProvider.GetTimestamp();
        if (await CompletesWithinTimeoutAsync(inFlight).ConfigureAwait(false))
        {
            await inFlight.ConfigureAwait(false);
            var elapsedMs = (long)timeProvider.GetElapsedTime(startedAt).TotalMilliseconds;
            logger.WorkerDrainCompleted(elapsedMs);
            return;
        }

        var abandoned = getLoadedExecutionIds();
        var abandonedIds = string.Join(',', abandoned);
        logger.WorkerDrainTimedOut(abandoned.Count, abandonedIds);
        try
        {
            await _abortCts.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            // 打ち切りの通知先が例外を投げても、処理が抜ける（後片付けが終わる）のを待つ。
            await inFlight.ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _abortCts.Dispose();

    /// <summary>上限時間の内に終わったか。上限時間が 0 なら、すでに終わっているときだけ true。</summary>
    private async Task<bool> CompletesWithinTimeoutAsync(Task inFlight)
    {
        if (drainTimeout <= TimeSpan.Zero)
            return inFlight.IsCompleted;

        using var timerCts = new CancellationTokenSource();
        var timeout = Task.Delay(drainTimeout, timeProvider, timerCts.Token);
        var first = await Task.WhenAny(inFlight, timeout).ConfigureAwait(false);
        await timerCts.CancelAsync().ConfigureAwait(false);
        return first == inFlight;
    }
}
