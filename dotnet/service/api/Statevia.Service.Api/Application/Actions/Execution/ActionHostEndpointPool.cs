using Statevia.Core.Actions.Abstractions.Execution;

namespace Statevia.Service.Api.Application.Actions.Execution;

/// <summary>エンドポイントごとに進行中件数を持ち、空いている宛先を選ぶ。</summary>
/// <remarks>
/// 進行中件数はこの呼び出し側プロセスのメモリだけである。ホスト側の排他が環境変数の境界になる。
/// 空きが無いときは期限またはキャンセルまで待ち、待てなければ <c>ActionHostBusy</c> を返す。
/// 期限切れで戻った宛先では、取り消しに応じない Action がまだ動いていることがある。空いている宛先が複数あれば、期限切れになっていない宛先を先に選ぶ。
/// </remarks>
internal sealed class ActionHostEndpointPool : IDisposable
{
    private const int NoIdleEndpoint = -1;

    private readonly IActionHostCall[] _calls;
    private readonly int[] _inFlight;

    /// <summary>宛先ごとの、期限切れになった順番。期限切れでなければ 0。</summary>
    private readonly long[] _timedOutOrder;
    private long _timedOutCount;
    private readonly object _gate = new();
    private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _disposed;

    /// <summary>呼び出し先の一覧でプールを作る。空なら未設定として扱う。</summary>
    /// <param name="calls">エンドポイントごとの呼び出し。起動時に検証済みの URI から作る。</param>
    public ActionHostEndpointPool(IReadOnlyList<IActionHostCall> calls)
    {
        ArgumentNullException.ThrowIfNull(calls);
        _calls = calls.ToArray();
        _inFlight = new int[_calls.Length];
        _timedOutOrder = new long[_calls.Length];
    }

    /// <summary>進行中 0 の宛先を優先して実行する。</summary>
    /// <param name="request">実行リクエスト。期限があれば待ちの上限に使う。</param>
    /// <param name="cancellationToken">キャンセル。待ちを打ち切る。</param>
    /// <returns>RPC 結果、未設定、または <c>ActionHostBusy</c>。</returns>
    public async Task<ActionExecutionResult> ExecuteAsync(
        ActionExecutionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_calls.Length == 0)
        {
            return NotConfigured();
        }

        using var wait = CreateWaitSource(request.Deadline, cancellationToken);
        int index;
        try
        {
            index = await AcquireIdleAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Busy();
        }

        try
        {
            var result = await _calls[index].ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
            RecordOutcome(index, result.ErrorCode);
            return result;
        }
        finally
        {
            Release(index);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var call in _calls)
        {
            if (call is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    private async Task<int> AcquireIdleAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task wait;
            lock (_gate)
            {
                var idle = Enumerable.Range(0, _inFlight.Length)
                    .Where(index => _inFlight[index] == 0)
                    .DefaultIfEmpty(NoIdleEndpoint)
                    .MinBy(index => index == NoIdleEndpoint ? 0 : _timedOutOrder[index]);
                if (idle != NoIdleEndpoint)
                {
                    _inFlight[idle] = 1;
                    return idle;
                }

                wait = _released.Task;
            }

            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>期限切れの宛先を後回しにする。期限切れが新しいほど後になり、ほかの結果が返れば元の順に戻る。</summary>
    /// <remarks>取り消しと通信の失敗は、宛先が空いたことを示さないので順番を変えない。</remarks>
    private void RecordOutcome(int index, string? errorCode)
    {
        lock (_gate)
        {
            _timedOutOrder[index] = errorCode switch
            {
                ActionExecutionErrorCodes.DeadlineExceeded => ++_timedOutCount,
                "Cancelled" or ActionExecutionErrorCodes.ActionHostUnavailable or "ActionHostRpcFailed" => _timedOutOrder[index],
                _ => 0,
            };
        }
    }

    private void Release(int index)
    {
        TaskCompletionSource released;
        lock (_gate)
        {
            _inFlight[index] = 0;
            released = _released;
            _released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        released.TrySetResult();
    }

    private static CancellationTokenSource CreateWaitSource(
        DateTimeOffset? deadline,
        CancellationToken cancellationToken)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (deadline is not { } deadlineValue)
        {
            return linked;
        }

        var remaining = deadlineValue - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            linked.Cancel();
        }
        else
        {
            linked.CancelAfter(remaining);
        }

        return linked;
    }

    private static ActionExecutionResult NotConfigured() =>
        new()
        {
            Success = false,
            ErrorCode = ActionExecutionErrorCodes.ActionHostNotConfigured,
            ErrorMessage = "Action Host base URL is not configured.",
        };

    private static ActionExecutionResult Busy() =>
        new()
        {
            Success = false,
            ErrorCode = ActionExecutionErrorCodes.ActionHostBusy,
            ErrorMessage = "Action Host endpoints were busy until the deadline or cancellation.",
        };
}
