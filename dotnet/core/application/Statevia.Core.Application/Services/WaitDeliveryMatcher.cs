namespace Statevia.Core.Application.Services;

/// <summary>待機への再開・イベント送信を、永続化した待機（<c>execution_waits</c>）と照合した結果の種類。</summary>
internal enum WaitDeliveryOutcome
{
    /// <summary>照合した。<see cref="WaitDeliveryMatch.NodeId"/> と <see cref="WaitDeliveryMatch.EventName"/> で再開できる。</summary>
    Matched,

    /// <summary>指した <c>nodeId</c> のアクティブな待機が無い（不明なノード、解消済みの待機、待機でないノード）。</summary>
    WaitNotActive,

    /// <summary>待機はあるが、イベントが許可されていない。</summary>
    EventNotAllowed,

    /// <summary>イベント送信の互換の条件の外: アクティブな待機がちょうど 1 つではない。</summary>
    PublishRequiresSingleWait,

    /// <summary>イベント送信の互換の条件の外: アクティブな待機の許可イベントがちょうど 1 つではない。</summary>
    PublishRequiresSingleEvent,

    /// <summary>イベント送信の互換の条件の外: イベント名が唯一の許可イベントと一致しない。</summary>
    PublishEventMismatch
}

/// <summary>照合の結果。</summary>
/// <param name="Outcome">結果の種類。</param>
/// <param name="NodeId">照合した待機のノード ID。照合しなかったときは null。</param>
/// <param name="EventName">再開に渡すイベント名（許可イベントの表記）。照合しなかったときは null。</param>
/// <param name="Message">照合しなかったときの理由（HTTP の 422 の本文とログに使う）。照合したときは null。</param>
internal sealed record WaitDeliveryMatch(
    WaitDeliveryOutcome Outcome,
    string? NodeId,
    string? EventName,
    string? Message)
{
    /// <summary>照合したか。</summary>
    public bool IsMatched => Outcome == WaitDeliveryOutcome.Matched;
}

/// <summary>
/// 待機への再開（<c>nodeId</c> + イベント名）とイベント送信（イベント名だけの互換の経路）を、
/// 待機の行（<see cref="ExecutionWaitRow"/>）の一覧で照合する。照合そのものは Engine を使わない。
/// </summary>
/// <remarks>
/// <para>HTTP の受け付け（Service API）と、Worker が <c>Resume</c> の work item を適用する直前の両方で使い、条件をそろえる。
/// 受け付けてから適用するまでに待機が解消されることがあるので、Worker でも照合をやり直す。</para>
/// <para>条件は Engine の <c>ResumeWaitNode</c> / <c>PublishEvent</c> と同じにする。ノード ID は大文字・小文字を区別せず、
/// イベント名は前後の空白を落として大文字・小文字を区別しない（route table の比較と同じ）。
/// イベント送信は、アクティブな待機がちょうど 1 つで、許可イベントがちょうど 1 つで、名前が一致するときだけ照合する
/// （<c>wait-cancel.md</c> の互換シムの表）。</para>
/// <para>渡す待機の行は、受け付けでは永続化した待機（<c>execution_waits</c>）、Worker では checkpoint から載せた実行グラフから
/// 取り出した待機（<c>ExecutionOperationalProjectionSync.ListActiveDurableWaits</c>）。どちらも許可イベントのある待機だけが入る。</para>
/// </remarks>
internal static class WaitDeliveryMatcher
{
    /// <summary>待機への再開（<c>POST …/nodes/{nodeId}/resume</c> と <c>Resume</c> の work item）を照合する。</summary>
    /// <param name="waits">対象の実行の、永続化した待機の行。</param>
    /// <param name="nodeId">待機のノード ID。</param>
    /// <param name="eventName">再開のイベント名。</param>
    /// <returns>照合の結果。</returns>
    public static WaitDeliveryMatch MatchResume(IReadOnlyList<ExecutionWaitRow> waits, string nodeId, string eventName)
    {
        ArgumentNullException.ThrowIfNull(waits);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);

        var trimmedEventName = eventName.Trim();
        var wait = waits.FirstOrDefault(row => string.Equals(row.NodeId, nodeId, StringComparison.OrdinalIgnoreCase));
        if (wait is null)
        {
            return Rejected(
                WaitDeliveryOutcome.WaitNotActive,
                $"Node '{nodeId}' is not an active Wait node.");
        }

        var allowedEvent = wait.AllowedEvents.FirstOrDefault(allowed =>
            string.Equals(allowed.Trim(), trimmedEventName, StringComparison.OrdinalIgnoreCase));
        return allowedEvent is null
            ? Rejected(
                WaitDeliveryOutcome.EventNotAllowed,
                $"Event '{trimmedEventName}' is not allowed for Wait node '{wait.NodeId}'.")
            : new WaitDeliveryMatch(WaitDeliveryOutcome.Matched, wait.NodeId, allowedEvent.Trim(), null);
    }

    /// <summary>イベント送信（<c>POST …/events</c>）を、互換の条件で照合する。</summary>
    /// <param name="waits">対象の実行の、永続化した待機の行。</param>
    /// <param name="eventName">送られたイベント名。</param>
    /// <returns>照合の結果。照合したときは、唯一の待機のノード ID と許可イベントの表記を返す。</returns>
    public static WaitDeliveryMatch MatchPublish(IReadOnlyList<ExecutionWaitRow> waits, string eventName)
    {
        ArgumentNullException.ThrowIfNull(waits);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);

        var trimmedEventName = eventName.Trim();
        if (waits.Count != 1)
        {
            return Rejected(
                WaitDeliveryOutcome.PublishRequiresSingleWait,
                $"PublishEvent requires exactly one active Wait node (found {waits.Count}).");
        }

        var wait = waits[0];
        if (wait.AllowedEvents.Count != 1)
        {
            return Rejected(
                WaitDeliveryOutcome.PublishRequiresSingleEvent,
                $"PublishEvent requires the active Wait node '{wait.NodeId}' to have exactly one event.");
        }

        var soleAllowedEvent = wait.AllowedEvents[0].Trim();
        return string.Equals(soleAllowedEvent, trimmedEventName, StringComparison.OrdinalIgnoreCase)
            ? new WaitDeliveryMatch(WaitDeliveryOutcome.Matched, wait.NodeId, soleAllowedEvent, null)
            : Rejected(
                WaitDeliveryOutcome.PublishEventMismatch,
                $"PublishEvent event '{trimmedEventName}' does not match the sole allowed event '{soleAllowedEvent}' for Wait node '{wait.NodeId}'.");
    }

    /// <summary>照合しなかった結果を作る。</summary>
    private static WaitDeliveryMatch Rejected(WaitDeliveryOutcome outcome, string message) =>
        new(outcome, null, null, message);
}
