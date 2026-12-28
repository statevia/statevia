using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Engine;
using Statevia.Core.Engine.Execution;
using Xunit;

namespace Statevia.Core.Engine.Tests.Engine;

/// <summary>
/// Wait を Engine の待機（Waiting のノード）として扱うことを確かめる。待機は並列枠を取らず、再開で受けたイベント名は Checkpoint に残る。
/// </summary>
public sealed class WaitStepTests
{
    /// <summary>並列枠 1 を Action が埋めていても、別の実行の Wait は枠を待たずに待機になる。</summary>
    [Fact]
    public async Task Wait_WhenParallelSlotIsFull_StillBecomesWaiting()
    {
        // Arrange
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        var slowId = engine.Start(CreateSlowDefinition(slowStarted, release));
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Act
        var waitId = engine.Start(CreateWaitDefinition());
        await WaitUntilAsync(() => HasWaitingNode(engine, waitId));

        // Assert
        Assert.False(engine.GetSnapshot(slowId)!.IsTerminal);
        Assert.False(engine.GetSnapshot(waitId)!.IsTerminal);
        release.SetResult();
        await WaitUntilAsync(() => engine.GetSnapshot(slowId)?.IsCompleted == true);
    }

    /// <summary>待機を再開すると、受けたイベント名が完了のノードの出力に入り、1 ステップ（連番 +1）の Checkpoint に残る。</summary>
    [Fact]
    public async Task Resume_RecordsEventNameInCompletedNodeOutput_AsOneStep()
    {
        // Arrange
        var sink = new RecordingSink();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        engine.SetCheckpointSink(sink);
        var id = engine.Start(CreateWaitDefinition());
        await WaitUntilAsync(() => HasWaitingNode(engine, id));
        var seqBeforeResume = engine.ExportCheckpoint(id)!.CheckpointSeq;
        var waitNodeId = engine.ExportCheckpoint(id)!.Graph.Nodes.Single(node => node.NodeType == "Wait").NodeId;

        // Act
        engine.ResumeWaitNode(id, waitNodeId, "  approve  ");
        await WaitUntilAsync(() => engine.GetSnapshot(id)?.IsCompleted == true);

        // Assert
        var afterResume = sink.Checkpoints.First(checkpoint => checkpoint.CheckpointSeq == seqBeforeResume + 1);
        var waitNode = Assert.Single(afterResume.Graph.Nodes, node => node.NodeType == "Wait");
        Assert.Equal(NodeState.Completed, waitNode.State);
        Assert.Equal("approve", waitNode.Output!.Value.GetProperty("event").GetString());
        Assert.Contains(afterResume.Graph.Nodes, node => node.NodeName == "Approved");
    }

    /// <summary>全ノードが待機のときの Cancel は、待機を取り消して実行を終端にする（待機は Action を持たないので Engine が取り消しの Fact を出す）。</summary>
    [Fact]
    public async Task Cancel_WhileOnlyWaiting_CancelsWaitAndTerminatesExecution()
    {
        // Arrange
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        var id = engine.Start(CreateWaitDefinition());
        await WaitUntilAsync(() => HasWaitingNode(engine, id));

        // Act
        await engine.CancelAsync(id);
        await WaitUntilAsync(() => engine.GetSnapshot(id)?.IsTerminal == true);

        // Assert
        Assert.True(engine.GetSnapshot(id)!.IsCancelled);
        Assert.DoesNotContain(engine.ExportCheckpoint(id)!.Graph.Nodes, node => node.State != NodeState.Completed);
    }

    /// <summary>待機のまま保存した Checkpoint から戻した実行は、待ち直す処理なしで、再開のイベントで続きを進める。</summary>
    [Fact]
    public async Task Restore_WaitingCheckpoint_ResumesWithoutReWaiting()
    {
        // Arrange
        using var first = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        var id = first.Start(CreateWaitDefinition());
        await WaitUntilAsync(() => HasWaitingNode(first, id));
        var checkpoint = first.ExportCheckpoint(id)!;
        var waitNode = Assert.Single(checkpoint.Graph.Nodes, node => node.NodeType == "Wait");
        using var second = ExecutionEngineTestHarness.Create(maxParallelism: 1);

        // Act
        second.Restore(checkpoint.ExecutionId, CreateWaitDefinition(), checkpoint);
        second.Run(checkpoint.ExecutionId);
        second.ResumeWaitNode(id, waitNode.NodeId, "approve");
        await WaitUntilAsync(() => second.GetSnapshot(id)?.IsCompleted == true);

        // Assert
        Assert.Equal(0, waitNode.DeliveryCount);
        Assert.Contains(second.ExportCheckpoint(id)!.Graph.Nodes, node => node.NodeName == "Approved" && node.State == NodeState.Completed);
    }

    /// <summary>休止の候補（Wait に着いたこと）は、そのステップを保存してから Host へ知らせる。</summary>
    [Fact]
    public async Task Wait_SuspendNotification_ComesAfterSinkAccepted()
    {
        // Arrange
        var order = new List<string>();
        var sink = new RecordingSink(onAccepted: _ => { lock (order) { order.Add("sink"); } });
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        engine.SetCheckpointSink(sink);
        engine.SetSuspendHandler((_, _) =>
        {
            lock (order) { order.Add("suspend"); }
            return Task.CompletedTask;
        });

        // Act
        var id = engine.Start(CreateWaitDefinition());
        await WaitUntilAsync(() => { lock (order) { return order.Contains("suspend"); } });

        // Assert
        Assert.NotNull(id);
        lock (order)
        {
            Assert.Equal(["sink", "suspend"], order.ToArray());
        }
    }

    private static CompiledWorkflowDefinition CreateWaitDefinition() => new()
    {
        Name = "WaitOnly",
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
            ["Approved"] = new DefaultStateExecutor((_, _, _) => Task.FromResult<object?>(null)),
        }),
    };

    private static CompiledWorkflowDefinition CreateSlowDefinition(TaskCompletionSource started, TaskCompletionSource release) => new()
    {
        Name = "Slow",
        Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Slow"] = new Dictionary<string, TransitionTarget>(StringComparer.OrdinalIgnoreCase)
            {
                ["Completed"] = new TransitionTarget { End = true },
            },
        },
        ForkTable = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
        JoinTable = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
        WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
        InitialState = "Slow",
        StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>(StringComparer.OrdinalIgnoreCase)
        {
            ["Slow"] = new DefaultStateExecutor(async (_, _, ct) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
                return null;
            }),
        }),
    };

    private static bool HasWaitingNode(ExecutionEngine engine, string executionId) =>
        engine.ExportCheckpoint(executionId)?.Graph.Nodes.Any(node => node.State == NodeState.Waiting) == true;

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < timeoutMs)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20).ConfigureAwait(true);
        }

        throw new TimeoutException("Condition was not met within the timeout.");
    }

    private sealed class RecordingSink(Action<ExecutionRuntimeCheckpoint>? onAccepted = null) : ICheckpointSink
    {
        private readonly List<ExecutionRuntimeCheckpoint> _checkpoints = [];

        public IReadOnlyList<ExecutionRuntimeCheckpoint> Checkpoints
        {
            get
            {
                lock (_checkpoints)
                {
                    return _checkpoints.ToList();
                }
            }
        }

        public ValueTask AcceptAsync(ExecutionRuntimeCheckpoint checkpoint, CancellationToken cancellationToken)
        {
            lock (_checkpoints)
            {
                _checkpoints.Add(checkpoint);
            }

            onAccepted?.Invoke(checkpoint);
            return ValueTask.CompletedTask;
        }
    }
}
