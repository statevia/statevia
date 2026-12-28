using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Engine;
using Statevia.Core.Engine.Execution;
using System.Text.Json;
using Xunit;

namespace Statevia.Core.Engine.Tests.Engine;

/// <summary><see cref="ApplyResult"/> と clientEventId 冪等の Engine 挙動。</summary>
public class ClientEventIdApplyResultTests
{
    /// <summary>同一 Wait・同一 clientEventId の 2 回目 Publish は AlreadyApplied になる。</summary>
    [Fact]
    public async Task PublishEvent_SecondCallWithSameClientEventId_ReturnsAlreadyApplied()
    {
        // Arrange
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        var executionId = engine.Start(CreateSingleWaitDefinition());
        await WaitUntilAsync(() => CountActiveWaits(engine, executionId) == 1);
        var clientEventId = Guid.Parse("c3d4e5f6-a7b8-4901-c234-567890abcdef");

        // Act
        var first = engine.PublishEvent(executionId, "approve", clientEventId);
        await WaitUntilAsync(() => engine.GetSnapshot(executionId)?.IsCompleted == true);
        var second = engine.PublishEvent(executionId, "approve", clientEventId);

        // Assert
        Assert.True(first.IsApplied);
        Assert.True(second.IsAlreadyApplied);
    }

    /// <summary>イベントのクライアントイベント ID は、待機が完了したステップの Checkpoint から入る。待機が開いたままの Checkpoint には入らない。</summary>
    [Fact]
    public async Task PublishEvent_ClientEventId_AppearsWithResumedWaitInCheckpoint()
    {
        // Arrange
        var checkpoints = new System.Collections.Concurrent.ConcurrentQueue<ExecutionRuntimeCheckpoint>();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        engine.SetCheckpointSink(new RecordingSink(checkpoints));
        var executionId = engine.Start(CreateSingleWaitDefinition());
        await WaitUntilAsync(() => CountActiveWaits(engine, executionId) == 1);
        var clientEventId = Guid.Parse("c3d4e5f6-a7b8-4901-c234-567890abcdef");

        // Act
        engine.PublishEvent(executionId, "approve", clientEventId);
        await WaitUntilAsync(() => checkpoints.Any(checkpoint => checkpoint.IsCompleted));

        // Assert
        var registered = checkpoints.Where(checkpoint => checkpoint.AppliedPublishClientEventIds.Contains(clientEventId)).ToList();
        Assert.Equal(2, registered.Count);
        Assert.All(registered, checkpoint => Assert.Empty(checkpoint.PendingWaits));
    }

    /// <summary>受け付けられなかったイベントのクライアントイベント ID は残らず、同じ ID で送り直せる。</summary>
    [Fact]
    public async Task PublishEvent_WhenRejected_ClientEventIdCanBeRetried()
    {
        // Arrange
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        var executionId = engine.Start(CreateSingleWaitDefinition());
        await WaitUntilAsync(() => CountActiveWaits(engine, executionId) == 1);
        var clientEventId = Guid.Parse("c3d4e5f6-a7b8-4901-c234-567890abcdef");

        // Act
        var rejected = Record.Exception(() => engine.PublishEvent(executionId, "unknown", clientEventId));
        var retried = engine.PublishEvent(executionId, "approve", clientEventId);

        // Assert
        Assert.IsType<InvalidOperationException>(rejected);
        Assert.True(retried.IsApplied);
    }

    /// <summary>Cancel のクライアントイベント ID が入った Checkpoint は、取り消しも記録している。同じ ID の 2 回目は AlreadyApplied になる。</summary>
    [Fact]
    public async Task CancelAsync_ClientEventId_AppearsWithCancellationInCheckpoint()
    {
        // Arrange
        var checkpoints = new System.Collections.Concurrent.ConcurrentQueue<ExecutionRuntimeCheckpoint>();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        engine.SetCheckpointSink(new RecordingSink(checkpoints));
        var executionId = engine.Start(CreateSingleWaitDefinition());
        await WaitUntilAsync(() => CountActiveWaits(engine, executionId) == 1);
        var clientEventId = Guid.Parse("d4e5f6a7-b8c9-4012-d345-67890abcdef0");

        // Act
        var first = await engine.CancelAsync(executionId, clientEventId);
        var second = await engine.CancelAsync(executionId, clientEventId);

        // Assert
        Assert.True(first.IsApplied);
        Assert.True(second.IsAlreadyApplied);
        var registered = Assert.Single(checkpoints, checkpoint => checkpoint.AppliedCancelClientEventIds.Contains(clientEventId));
        Assert.True(registered.IsCancelled);
    }

    /// <summary>受け取った Checkpoint を控える渡し先。</summary>
    private sealed class RecordingSink(System.Collections.Concurrent.ConcurrentQueue<ExecutionRuntimeCheckpoint> received) : ICheckpointSink
    {
        public ValueTask AcceptAsync(ExecutionRuntimeCheckpoint checkpoint, CancellationToken cancellationToken)
        {
            received.Enqueue(checkpoint);
            return ValueTask.CompletedTask;
        }
    }

    private static CompiledWorkflowDefinition CreateSingleWaitDefinition() => new()
    {
        Name = "SingleWait",
        Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>(StringComparer.OrdinalIgnoreCase)
        {
            ["ApproveTask"] = new Dictionary<string, TransitionTarget>(StringComparer.OrdinalIgnoreCase),
            ["Approved"] = new Dictionary<string, TransitionTarget>(StringComparer.OrdinalIgnoreCase)
            {
                ["Completed"] = new TransitionTarget { End = true },
            },
        },
        ForkTable = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
        JoinTable = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
        WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase)
        {
            ["ApproveTask"] = new Dictionary<string, WaitEventRouteDefinition>(StringComparer.OrdinalIgnoreCase)
            {
                ["approve"] = new WaitEventRouteDefinition { Next = "Approved" },
            },
        },
        InitialState = "ApproveTask",
        StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>(StringComparer.OrdinalIgnoreCase)
        {
            ["Approved"] = DefaultStateExecutor.Create(new ImmediateState()),
        }),
    };

    private static int CountActiveWaits(ExecutionEngine engine, string executionId)
    {
        using var doc = JsonDocument.Parse(engine.ExportExecutionGraph(executionId));
        if (!doc.RootElement.TryGetProperty("nodes", out var nodes))
        {
            return 0;
        }

        return nodes.EnumerateArray()
            .Count(n =>
                string.Equals(n.GetProperty("nodeType").GetString(), "Wait", StringComparison.OrdinalIgnoreCase)
                && (!n.TryGetProperty("completedAt", out var completedAt)
                    || completedAt.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20).ConfigureAwait(true);
        }

        throw new TimeoutException("Condition was not met within the timeout.");
    }

    private sealed class ImmediateState : IState<Unit, Unit>
    {
        public Task<Unit> ExecuteAsync(StateContext ctx, Unit _, CancellationToken ct) =>
            Task.FromResult(Unit.Value);
    }

}
