using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Engine.Engine;

/// <summary>
/// <see cref="IEventProvider"/> の実装。トピックの発行を提供します。
/// </summary>
/// <remarks>
/// 定義の <c>wait</c> の State は、Engine が待機（Waiting）のノードとして持つ（再開は <see cref="ExecutionEngine.ResumeWaitNode"/>）。
/// 再開で受けたイベント名は、完了のノードの出力として Checkpoint に残るので、この型には待機の記録を持たない。
/// </remarks>
public sealed partial class EventProvider : IEventProvider
{
    private readonly string _executionId;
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
    public void PublishTopic(string topic, object? payloadSummary)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        EventProviderLog.DomainEventDispatched(
            _logger,
            _executionId,
            topic,
            payloadSummary?.GetType().Name ?? "null");
    }
}
