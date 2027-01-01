using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Core.Application.Services;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.FSM;
using Statevia.Infrastructure.Persistence;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>所有トラッカーの、保存を待っている再開の控えと、その記録（<see cref="ExecutionResumeRecorder"/>）の単体テスト。</summary>
public sealed class ExecutionOwnershipTrackerPendingResumeTests
{
    private readonly ExecutionOwnershipTracker _tracker = new();
    private readonly Guid _executionId = Guid.NewGuid();

    /// <summary>2 つの再開のうち、保存した断面が閉じているものだけを保存済みにし、もう片方の控えは残す。</summary>
    [Fact]
    public async Task SettleSavedResumes_WhenOneOfTwoIsClosed_KeepsOther()
    {
        // Arrange
        _tracker.Set(_executionId, "worker-1", 1);
        var closed = Hold("wait-1");
        var open = Hold("wait-2");

        // Act
        _tracker.SettleSavedResumes(_executionId, CreateCheckpoint(("wait-1", Fact.Completed), ("wait-2", null)));

        // Assert
        Assert.True(await closed.Settled.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(open.Settled.IsCompleted);
        Assert.Equal([open], _tracker.GetPendingResumes(_executionId));
    }

    /// <summary>1 つの断面が 2 つの待機を閉じていれば、両方を保存済みにする。</summary>
    [Fact]
    public async Task SettleSavedResumes_WhenBothAreClosed_SettlesBoth()
    {
        // Arrange
        _tracker.Set(_executionId, "worker-1", 1);
        var first = Hold("wait-1");
        var second = Hold("wait-2");

        // Act
        _tracker.SettleSavedResumes(_executionId, CreateCheckpoint(("wait-1", Fact.Completed), ("wait-2", Fact.Completed)));

        // Assert
        Assert.True(await first.Settled.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await second.Settled.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(_tracker.GetPendingResumes(_executionId));
    }

    /// <summary>所有が終わるか、ステップの保存に失敗したら、残っている控えをすべて、保存できなかったものとして知らせる。</summary>
    /// <param name="ending">所有の終わり方。</param>
    [Theory]
    [InlineData("clear")]
    [InlineData("try-clear")]
    [InlineData("reacquire")]
    [InlineData("save-failed")]
    public async Task EndingSession_SettlesAllAsUnsaved(string ending)
    {
        // Arrange
        _tracker.Set(_executionId, "worker-1", 1);
        var first = Hold("wait-1");
        var second = Hold("wait-2");

        // Act
        switch (ending)
        {
            case "clear":
                _tracker.Clear(_executionId);
                break;
            case "try-clear":
                _tracker.TryClear(_executionId, 1);
                break;
            case "reacquire":
                _tracker.Set(_executionId, "worker-1", 2);
                break;
            default:
                _tracker.MarkStepSaveFailed(_executionId);
                break;
        }

        // Assert
        Assert.False(await first.Settled.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(await second.Settled.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    /// <summary>1 回の保存が 2 つの待機を閉じたら、監査イベントと適用済みの記録を 2 件ずつ残す。同じ断面を保存し直しても増えない。</summary>
    [Fact]
    public async Task RecordIfClosed_WhenOneSaveClosesTwoWaits_RecordsBothOnce()
    {
        // Arrange
        using var db = new InMemoryTestDatabase();
        var uowFactory = new TestCoreUnitOfWorkFactory(db.Factory);
        var recorder = new ExecutionResumeRecorder(_tracker, new EventDeliveryDedupRepository(), new EventStoreRepository(new DefaultIdGenerator()));
        _tracker.Set(_executionId, "worker-1", 1);
        var first = Hold("wait-1");
        var second = Hold("wait-2");
        var checkpoint = CreateCheckpoint(("wait-1", Fact.Completed), ("wait-2", Fact.Completed));

        // Act
        for (var save = 0; save < 2; save++)
        {
            await using var uow = await uowFactory.CreateAsync();
            await recorder.RecordIfClosedAsync(uow, _executionId, checkpoint, CancellationToken.None);
            await uow.SaveChangesAsync(CancellationToken.None);
        }

        // Assert
        await using var saved = new CoreDbContext(db.Options);
        var applied = await saved.EventDeliveryDedup.IgnoreQueryFilters().Select(row => row.ClientEventId).ToListAsync();
        var published = await saved.EventStore.IgnoreQueryFilters().CountAsync(row => row.ExecutionId == _executionId);
        Assert.Equal(new[] { first.ApplicationId, second.ApplicationId }.Order(), applied.Order());
        Assert.Equal(2, published);
    }

    /// <summary>所有していない実行には控えられない。</summary>
    [Fact]
    public void SetPendingResume_WhenNotOwned_ReturnsFalse()
    {
        // Arrange
        var resume = CreateResume("wait-1");

        // Act
        var isHeld = _tracker.SetPendingResume(_executionId, resume);

        // Assert
        Assert.False(isHeld);
    }

    private PendingResume Hold(string nodeId)
    {
        var resume = CreateResume(nodeId);
        Assert.True(_tracker.SetPendingResume(_executionId, resume));
        return resume;
    }

    private static PendingResume CreateResume(string nodeId) =>
        new(Guid.NewGuid(), Guid.NewGuid(), nodeId, "{}", AuditOrigin.System);

    private static ExecutionRuntimeCheckpoint CreateCheckpoint(params (string NodeId, string? Fact)[] nodes) =>
        new()
        {
            GraphHash = "hash",
            Phase = ExecutionPhase.Running,
            CheckpointSeq = 2,
            ExecutionId = "x",
            DefinitionName = "def",
            ActiveStates = [],
            StateOccurrences = new Dictionary<string, int>(),
            AppliedPublishClientEventIds = [],
            AppliedCancelClientEventIds = [],
            Context = new CheckpointContextData { States = new Dictionary<string, JsonElement?>() },
            Graph = new CheckpointGraphData
            {
                Nodes = [.. nodes.Select(node => new CheckpointGraphNode { NodeId = node.NodeId, NodeName = node.NodeId, NodeType = "Wait", StartedAt = DateTime.UnixEpoch, Fact = node.Fact })],
                Edges = []
            },
            Join = new CheckpointJoinData
            {
                JoinStateResults = new Dictionary<string, IReadOnlyDictionary<string, CheckpointJoinObserved>>(),
                JoinSourceNodeIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
                StartedJoins = []
            },
            PendingWaits = []
        };
}
