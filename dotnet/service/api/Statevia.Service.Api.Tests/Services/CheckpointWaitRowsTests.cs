using Statevia.Core.Application.Services;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Service.Api.Tests.Services;

/// <summary><see cref="CheckpointWaitRows"/> が、Checkpoint の待機から永続化する待機を作る。</summary>
public sealed class CheckpointWaitRowsTests
{
    private static readonly DateTime CreatedAt = new(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>許可イベントは前後の空白を除き、大文字小文字だけが違う重複と空を除いて残す。</summary>
    [Fact]
    public void Create_WhenWaitHasEvents_NormalizesAllowedEvents()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        var checkpoint = CreateCheckpoint(CreateWait("wait-1", [" approve ", "Approve", "", "reject"]));

        // Act
        var row = Assert.Single(CheckpointWaitRows.Create(executionId, checkpoint, CreatedAt));

        // Assert
        Assert.Equal((executionId, "wait-1", ExecutionWaitKind.EventWait), (row.ExecutionId, row.NodeId, row.WaitKind));
        Assert.Equal(["approve", "reject"], row.AllowedEvents);
        Assert.Equal((CreatedAt, null), (row.CreatedAt, row.ExpiresAt));
        Assert.Empty(row.Subscriptions);
    }

    /// <summary>購読は Topic と再開のイベント名があるものだけを残し、相関キーが無ければ空文字にする。</summary>
    [Fact]
    public void Create_WhenWaitHasSubscriptions_KeepsCompleteOnes()
    {
        // Arrange
        var checkpoint = CreateCheckpoint(
            CreateWait(
                "wait-1",
                ["statevia.event.subscribe.0"],
                [
                    CreateSubscription(" order.created ", " k1 ", " statevia.event.subscribe.0 "),
                    CreateSubscription("order.updated", " ", "statevia.event.subscribe.1"),
                    CreateSubscription(" ", "k2", "statevia.event.subscribe.2"),
                    CreateSubscription("order.deleted", "k3", " ")
                ]));

        // Act
        var row = Assert.Single(CheckpointWaitRows.Create(Guid.NewGuid(), checkpoint, CreatedAt));

        // Assert
        Assert.Equal(
            [
                ("wait-1", "order.created", "k1", "statevia.event.subscribe.0"),
                ("wait-1", "order.updated", string.Empty, "statevia.event.subscribe.1")
            ],
            row.Subscriptions.Select(s => (s.NodeId, s.Topic, s.CorrelationKey, s.ResumeEventName)));
    }

    /// <summary>許可イベントの無い待機は、外から再開できないので入れない。</summary>
    [Fact]
    public void Create_WhenWaitHasNoEvents_SkipsWait()
    {
        // Arrange
        var checkpoint = CreateCheckpoint(CreateWait("wait-empty", []), CreateWait("wait-1", ["go"]));

        // Act
        var rows = CheckpointWaitRows.Create(Guid.NewGuid(), checkpoint, CreatedAt);

        // Assert
        Assert.Equal(["wait-1"], rows.Select(row => row.NodeId));
    }

    private static CheckpointPendingWait CreateWait(
        string nodeId,
        IReadOnlyList<string> allowedEvents,
        IReadOnlyList<CheckpointWaitSubscription>? subscriptions = null) =>
        new() { NodeId = nodeId, NodeName = "Ask", AllowedEvents = allowedEvents, Subscriptions = subscriptions };

    private static CheckpointWaitSubscription CreateSubscription(string topic, string key, string resumeEventName) =>
        new() { Topic = topic, Key = key, ResumeEventName = resumeEventName };

    private static ExecutionRuntimeCheckpoint CreateCheckpoint(params CheckpointPendingWait[] waits) =>
        new()
        {
            ExecutionId = "x",
            DefinitionName = "def",
            ActiveStates = [],
            StateAttempts = new Dictionary<string, int>(),
            StateOutputs = new Dictionary<string, System.Text.Json.JsonElement?>(),
            AppliedPublishClientEventIds = [],
            AppliedCancelClientEventIds = [],
            Context = new CheckpointContextData { States = new Dictionary<string, System.Text.Json.JsonElement?>() },
            Graph = new CheckpointGraphData { Nodes = [], Edges = [] },
            Join = new CheckpointJoinData
            {
                JoinStateResults = new Dictionary<string, IReadOnlyDictionary<string, CheckpointJoinObserved>>(),
                JoinSourceNodeIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
                StartedJoins = []
            },
            PendingWaits = waits
        };
}
