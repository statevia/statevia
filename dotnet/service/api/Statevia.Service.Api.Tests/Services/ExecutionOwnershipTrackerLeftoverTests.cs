using Statevia.Core.Application.Services;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>所有トラッカーの、残った Engine と合流中の Fork の控えの単体テスト。</summary>
public sealed class ExecutionOwnershipTrackerLeftoverTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>期限より前に残った Engine だけを返し、控えは消さない。</summary>
    [Fact]
    public void ListLeftoverEnginesBefore_ReturnsOnlyExpiredAndKeepsRecord()
    {
        // Arrange
        var tracker = new ExecutionOwnershipTracker();
        var expired = Guid.NewGuid();
        tracker.ClearLeavingEngine(expired, 1, Now.AddMinutes(-11));
        tracker.ClearLeavingEngine(Guid.NewGuid(), 5, Now.AddMinutes(-9));

        // Act
        var listed = tracker.ListLeftoverEnginesBefore(Now.AddMinutes(-10));

        // Assert
        Assert.Equal([expired], listed);
        Assert.True(tracker.IsLeftoverEngine(expired));
    }

    /// <summary>手放す前に別の世代で取り直されていたら、その所有を残し、残った Engine として控えない。</summary>
    [Fact]
    public void ClearLeavingEngine_WhenReacquired_KeepsNewSession()
    {
        // Arrange
        var tracker = new ExecutionOwnershipTracker();
        var executionId = Guid.NewGuid();
        tracker.Set(executionId, "worker-1", 2, checkpointSeq: 0);

        // Act
        tracker.ClearLeavingEngine(executionId, 1, Now);

        // Assert
        Assert.Equal(2, tracker.GetEngineGenerationOrNull(executionId));
        Assert.Null(tracker.TakeLeftoverEngineGeneration(executionId));
    }

    /// <summary>残った Engine を次の所有で続けて使うときは、復元した時点の進み具合を引き継ぎ、新しく完了したノードがあると分かる。</summary>
    [Fact]
    public void HasProgressedSinceRestore_AfterEngineLeftAndReacquired_KeepsRestoredProgress()
    {
        // Arrange
        var tracker = new ExecutionOwnershipTracker();
        var executionId = Guid.NewGuid();
        tracker.Set(executionId, "worker-1", 1, checkpointSeq: 0);
        tracker.SetRestoredProgress(executionId, completedNodeCount: 0);
        tracker.ClearLeavingEngine(executionId, 1, Now);

        // Act
        tracker.Set(executionId, "worker-1", 2, checkpointSeq: 1);

        // Assert
        Assert.True(tracker.HasProgressedSinceRestore(
            executionId,
            ExecutionServiceTests.CreateDispatchedCheckpoint(executionId.ToString("D"), isCompleted: true)));
    }

    /// <summary>合流中の控えは、所有を取り直すと消える。</summary>
    [Fact]
    public void IsJoining_AfterOwnershipReacquired_IsCleared()
    {
        // Arrange
        var tracker = new ExecutionOwnershipTracker();
        var executionId = Guid.NewGuid();
        tracker.Set(executionId, "worker-1", 1, checkpointSeq: 0);
        tracker.MarkJoining(executionId, "fork-1");
        var whileJoining = tracker.IsJoining(executionId, "fork-1");

        // Act
        tracker.Set(executionId, "worker-1", 2, checkpointSeq: 1);

        // Assert
        Assert.Equal((true, false), (whileJoining, tracker.IsJoining(executionId, "fork-1")));
    }
}
