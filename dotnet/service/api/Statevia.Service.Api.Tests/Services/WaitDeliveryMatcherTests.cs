using Statevia.Core.Application.Services;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>
/// <see cref="WaitDeliveryMatcher"/> が、永続化した待機の行だけで再開とイベント送信を Engine と同じ条件で照合することを確かめる。
/// </summary>
public sealed class WaitDeliveryMatcherTests
{
    private static readonly Guid ExecutionId = Guid.Parse("21212121-2121-2121-2121-212121212121");

    private static ExecutionWaitRow Wait(string nodeId, params string[] allowedEvents) => new()
    {
        ExecutionId = ExecutionId,
        NodeId = nodeId,
        WaitKind = ExecutionWaitKind.EventWait,
        AllowedEvents = allowedEvents
    };

    /// <summary>再開: ノード ID と許可イベントが一致すれば照合し、許可イベントの表記を返す。</summary>
    [Fact]
    public void MatchResume_WhenNodeAndEventMatch_ReturnsMatched()
    {
        // Arrange
        IReadOnlyList<ExecutionWaitRow> waits = [Wait("node-a", "Approve", "Reject")];

        // Act
        var result = WaitDeliveryMatcher.MatchResume(waits, "NODE-A", " approve ");

        // Assert
        Assert.Equal(new WaitDeliveryMatch(WaitDeliveryOutcome.Matched, "node-a", "Approve", null), result);
    }

    /// <summary>再開: 指したノードの待機の行が無い（不明・解消済み）ときは照合しない。</summary>
    [Fact]
    public void MatchResume_WhenWaitIsMissing_ReturnsWaitNotActive()
    {
        // Arrange
        IReadOnlyList<ExecutionWaitRow> waits = [Wait("node-b", "Go")];

        // Act
        var result = WaitDeliveryMatcher.MatchResume(waits, "node-a", "Go");

        // Assert
        Assert.Equal(WaitDeliveryOutcome.WaitNotActive, result.Outcome);
        Assert.Null(result.NodeId);
        Assert.Contains("node-a", result.Message, StringComparison.Ordinal);
    }

    /// <summary>再開: 待機の行が 1 つも無いときも照合しない。</summary>
    [Fact]
    public void MatchResume_WhenNoWaits_ReturnsWaitNotActive()
    {
        // Arrange / Act
        var result = WaitDeliveryMatcher.MatchResume([], "node-a", "Go");

        // Assert
        Assert.Equal(WaitDeliveryOutcome.WaitNotActive, result.Outcome);
    }

    /// <summary>再開: 待機はあるがイベントが許可されていないときは照合しない。</summary>
    [Fact]
    public void MatchResume_WhenEventIsNotAllowed_ReturnsEventNotAllowed()
    {
        // Arrange
        IReadOnlyList<ExecutionWaitRow> waits = [Wait("node-a", "Approve")];

        // Act
        var result = WaitDeliveryMatcher.MatchResume(waits, "node-a", "Reject");

        // Assert
        Assert.Equal(WaitDeliveryOutcome.EventNotAllowed, result.Outcome);
        Assert.False(result.IsMatched);
    }

    /// <summary>イベント送信: 待機が 1 つ、許可イベントが 1 つ、名前が一致すれば照合する。</summary>
    [Fact]
    public void MatchPublish_WhenSingleWaitAndSingleEventMatch_ReturnsMatched()
    {
        // Arrange
        IReadOnlyList<ExecutionWaitRow> waits = [Wait("node-a", "Go")];

        // Act
        var result = WaitDeliveryMatcher.MatchPublish(waits, " go ");

        // Assert
        Assert.Equal(new WaitDeliveryMatch(WaitDeliveryOutcome.Matched, "node-a", "Go", null), result);
    }

    /// <summary>イベント送信: アクティブな待機が無いときは互換の条件の外。</summary>
    [Fact]
    public void MatchPublish_WhenNoWaits_ReturnsPublishRequiresSingleWait()
    {
        // Arrange / Act
        var result = WaitDeliveryMatcher.MatchPublish([], "Go");

        // Assert
        Assert.Equal(WaitDeliveryOutcome.PublishRequiresSingleWait, result.Outcome);
    }

    /// <summary>イベント送信: アクティブな待機が複数あるときは互換の条件の外。</summary>
    [Fact]
    public void MatchPublish_WhenMultipleWaits_ReturnsPublishRequiresSingleWait()
    {
        // Arrange
        IReadOnlyList<ExecutionWaitRow> waits = [Wait("node-a", "Go"), Wait("node-b", "Go")];

        // Act
        var result = WaitDeliveryMatcher.MatchPublish(waits, "Go");

        // Assert
        Assert.Equal(WaitDeliveryOutcome.PublishRequiresSingleWait, result.Outcome);
    }

    /// <summary>イベント送信: 待機の許可イベントが複数あるときは互換の条件の外。</summary>
    [Fact]
    public void MatchPublish_WhenWaitHasMultipleEvents_ReturnsPublishRequiresSingleEvent()
    {
        // Arrange
        IReadOnlyList<ExecutionWaitRow> waits = [Wait("node-a", "Approve", "Reject")];

        // Act
        var result = WaitDeliveryMatcher.MatchPublish(waits, "Approve");

        // Assert
        Assert.Equal(WaitDeliveryOutcome.PublishRequiresSingleEvent, result.Outcome);
    }

    /// <summary>イベント送信: 名前が唯一の許可イベントと一致しないときは互換の条件の外。</summary>
    [Fact]
    public void MatchPublish_WhenEventDoesNotMatch_ReturnsPublishEventMismatch()
    {
        // Arrange
        IReadOnlyList<ExecutionWaitRow> waits = [Wait("node-a", "Go")];

        // Act
        var result = WaitDeliveryMatcher.MatchPublish(waits, "Stop");

        // Assert
        Assert.Equal(WaitDeliveryOutcome.PublishEventMismatch, result.Outcome);
        Assert.Contains("Stop", result.Message, StringComparison.Ordinal);
    }
}
