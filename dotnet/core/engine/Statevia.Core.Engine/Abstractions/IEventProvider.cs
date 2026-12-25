namespace Statevia.Core.Engine.Abstractions;

/// <summary>
/// Action がシステムスコープのトピックへイベントを発行する経路を提供します。
/// </summary>
/// <remarks>
/// <c>wait</c> の State の待機と再開は Engine が持つ（<see cref="IExecutionEngine.ResumeWaitNode"/>）。この型は待機の経路を持たない。
/// </remarks>
public interface IEventProvider
{
    /// <summary>システムスコープのトピックへイベントを発行します（外部 bus 未接続時は dispatch ログのみ）。</summary>
    /// <param name="topic">イベントを発行するトピック名。</param>
    /// <param name="payloadSummary">ログに載せるペイロードの要約。無ければ null。</param>
    void PublishTopic(string topic, object? payloadSummary);
}
