using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Engine.Engine;

/// <summary>
/// <see cref="IEventProvider"/> の実装。Action がノードスコープでイベントを待つ経路と、トピックの発行を提供します。
/// 各待機は一度だけ Resume（ノードスコープ）で再開できます。
/// </summary>
/// <remarks>
/// 定義の <c>wait</c> の State は、この型を使わず Engine が待機（Waiting）のノードとして持つ（再開は <see cref="ExecutionEngine.ResumeWaitNode"/>）。
/// 再開で受けたイベント名は、完了のノードの出力として Checkpoint に残るので、この型にはメモリだけの記録を持たない。
/// </remarks>
public sealed partial class EventProvider : IEventProvider
{
    private readonly string _executionId;
    private readonly Dictionary<string, NodeWaitRegistration> _nodeWaiters = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>待機の登録前に届いた Resume（nodeId → eventName）。登録の直後に即完了させる。</summary>
    private readonly Dictionary<string, string> _pendingNodeResumes = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _lock = new();
    private readonly ILogger _logger;

    /// <summary>
    /// 指定ワークフローに紐づくイベントプロバイダを構築する（相関用の識別子を保持する）。
    /// </summary>
    /// <param name="executionId">ワークフローインスタンス ID。</param>
    /// <param name="logger">トピック発行ログ用（省略時は Null）。</param>
    public EventProvider(string executionId, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        _executionId = executionId;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    public Task<string> WaitForEventAsync(string nodeId, IReadOnlyList<string> eventNames, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        var allowed = CreateAllowedEventSet(eventNames);

        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? pendingEvent = null;
        lock (_lock)
        {
            if (_nodeWaiters.ContainsKey(nodeId))
            {
                throw new InvalidOperationException(
                    $"Node '{nodeId}' already has an active wait (1 Wait = 1 resume).");
            }

            // Resume が Wait 登録より先に来た場合は即完了（hydrate 直後の競合）。
            if (_pendingNodeResumes.Remove(nodeId, out var buffered) && allowed.Contains(buffered))
            {
                pendingEvent = buffered;
            }

            if (pendingEvent is null)
                _nodeWaiters[nodeId] = new NodeWaitRegistration(allowed, tcs);
        }

        if (pendingEvent is not null)
        {
            tcs.TrySetResult(pendingEvent);
            return tcs.Task;
        }

        RegisterWaitCancellation(nodeId, tcs, ct);
        return tcs.Task;
    }

    /// <summary>許可イベント名集合を構築する（空白要素は拒否）。</summary>
    private static HashSet<string> CreateAllowedEventSet(IReadOnlyList<string> eventNames)
    {
        ArgumentNullException.ThrowIfNull(eventNames);
        if (eventNames.Count == 0)
            throw new ArgumentException("eventNames must not be empty.", nameof(eventNames));

        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in eventNames)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("eventNames must not contain null or whitespace.", nameof(eventNames));

            allowed.Add(name.Trim());
        }

        if (allowed.Count == 0)
            throw new ArgumentException("eventNames must not be empty.", nameof(eventNames));

        return allowed;
    }

    /// <summary>キャンセル時に当該ノード Wait 登録を外す。</summary>
    private void RegisterWaitCancellation(
        string nodeId,
        TaskCompletionSource<string> tcs,
        CancellationToken ct)
    {
        if (!ct.CanBeCanceled)
            return;

        ct.Register(() =>
        {
            lock (_lock)
            {
                if (_nodeWaiters.TryGetValue(nodeId, out var registration)
                    && ReferenceEquals(registration.Completion, tcs))
                {
                    _nodeWaiters.Remove(nodeId);
                }
            }

            tcs.TrySetCanceled(ct);
        });
    }

    /// <inheritdoc />
    public void Resume(string nodeId, string eventName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);

        var trimmedEventName = eventName.Trim();
        TaskCompletionSource<string>? completion = null;
        lock (_lock)
        {
            if (!_nodeWaiters.TryGetValue(nodeId, out var registration))
            {
                // 待機が未登録なら保留する（登録の直後に即完了させる）。
                _pendingNodeResumes[nodeId] = trimmedEventName;
                return;
            }

            if (!registration.AllowedEvents.Contains(trimmedEventName))
            {
                return;
            }

            // 1 Wait = 1 回再開: 未使用イベント分の waiter もまとめて除去する。
            _nodeWaiters.Remove(nodeId);
            _pendingNodeResumes.Remove(nodeId);
            completion = registration.Completion;
        }

        completion.TrySetResult(trimmedEventName);
    }

    /// <summary>
    /// unload 時に全待機を <see cref="ExecutionUnloadException"/> で打ち切る。
    /// </summary>
    public void AbortForUnload()
    {
        List<TaskCompletionSource<string>> nodeCompletions = [];
        lock (_lock)
        {
            foreach (var registration in _nodeWaiters.Values)
            {
                nodeCompletions.Add(registration.Completion);
            }

            _nodeWaiters.Clear();
            _pendingNodeResumes.Clear();
        }

        var unload = new ExecutionUnloadException();
        foreach (var tcs in nodeCompletions)
        {
            tcs.TrySetException(unload);
        }
    }

    /// <inheritdoc />
    public void PublishTopic(string topic, object? payloadSummary)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        EventProviderLog.DomainEventDispatched(
            _logger,
            _executionId,
            topic,
            payloadSummary?.GetType().Name ?? "null");
    }

    /// <summary>ノード単位のイベント待機登録。</summary>
    /// <param name="AllowedEvents">受付イベント名集合。</param>
    /// <param name="Completion">Resume 時に完了する TCS。</param>
    private sealed record NodeWaitRegistration(
        HashSet<string> AllowedEvents,
        TaskCompletionSource<string> Completion);
}
