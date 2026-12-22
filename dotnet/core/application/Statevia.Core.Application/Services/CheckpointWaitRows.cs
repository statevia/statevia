using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Application.Services;

/// <summary>runtime checkpoint の待機から、永続化する待機（<c>execution_waits</c> と購読）を作る。</summary>
/// <remarks>
/// 表示用のグラフからは作らない。グラフは実行の記録より遅れうるため。
/// 許可イベントの無い待機は、外から再開できないので入れない。
/// </remarks>
internal static class CheckpointWaitRows
{
    /// <summary>checkpoint の未完了の待機を、永続化する待機の形で返す。</summary>
    /// <remarks>Worker が <c>Resume</c> を適用する直前の照合にも使う。購読 ID は採番せず、保存するリポジトリに任せる。</remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="checkpoint">Engine から取った断面。</param>
    /// <param name="createdAtUtc">作成時刻（UTC）。</param>
    /// <returns>待機の一覧。無ければ空。</returns>
    public static IReadOnlyList<ExecutionWaitRow> Create(
        Guid executionId,
        ExecutionRuntimeCheckpoint checkpoint,
        DateTime createdAtUtc) =>
        [.. checkpoint.PendingWaits
            .Select(wait => new ExecutionWaitRow
            {
                ExecutionId = executionId,
                NodeId = wait.NodeId,
                WaitKind = ExecutionWaitKind.EventWait,
                AllowedEvents = NormalizeEvents(wait.AllowedEvents),
                ExpiresAt = null,
                CreatedAt = createdAtUtc,
                Subscriptions = CreateSubscriptions(executionId, wait, createdAtUtc)
            })
            .Where(row => row.AllowedEvents.Count > 0)];

    private static List<string> NormalizeEvents(IReadOnlyList<string> allowedEvents) =>
        [.. allowedEvents
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    private static List<ExecutionWaitSubscriptionRow> CreateSubscriptions(
        Guid executionId,
        CheckpointPendingWait wait,
        DateTime createdAtUtc) =>
        [.. (wait.Subscriptions ?? [])
            .Where(subscription => !string.IsNullOrWhiteSpace(subscription.Topic)
                && !string.IsNullOrWhiteSpace(subscription.ResumeEventName))
            .Select(subscription => new ExecutionWaitSubscriptionRow
            {
                ExecutionId = executionId,
                NodeId = wait.NodeId,
                Topic = subscription.Topic.Trim(),
                CorrelationKey = string.IsNullOrWhiteSpace(subscription.Key) ? string.Empty : subscription.Key.Trim(),
                ResumeEventName = subscription.ResumeEventName.Trim(),
                CreatedAt = createdAtUtc
            })];
}
