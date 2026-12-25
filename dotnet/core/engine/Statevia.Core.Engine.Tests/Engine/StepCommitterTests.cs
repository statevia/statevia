using Microsoft.Extensions.Logging.Abstractions;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Engine;
using Statevia.Core.Engine.Execution;
using Statevia.Core.Engine.FSM;
using Xunit;

namespace Statevia.Core.Engine.Tests.Engine;

/// <summary>
/// 1 ステップの反映（<see cref="StepCommitter"/>）と、保存してから次の Action を呼ぶ順序（<see cref="ICheckpointSink"/>）を確かめる。
/// </summary>
public sealed class StepCommitterTests
{
    /// <summary>開始・各 Fact のきっかけごとに、連番が 1 ずつだけ増えた Checkpoint が渡る。</summary>
    [Fact]
    public async Task Run_EachTrigger_IncreasesCheckpointSeqByExactlyOne()
    {
        // Arrange
        var sink = new RecordingSink();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        engine.SetCheckpointSink(sink);

        // Act
        var id = engine.Start(CreateTwoStepDefinition());
        await WaitUntilAsync(() => engine.GetSnapshot(id)?.IsCompleted == true);
        await WaitUntilAsync(() => sink.Checkpoints.Count >= 3);

        // Assert
        Assert.Equal([1L, 2L, 3L], sink.Checkpoints.Select(checkpoint => checkpoint.CheckpointSeq).ToArray());
    }

    /// <summary>Fact を受けたステップの Checkpoint は、遷移まで反映済み（完了したノードに出辺があり、次のノードが発行済み）である。</summary>
    [Fact]
    public async Task Run_CheckpointAfterFact_ContainsTransitionAndNextDispatchedNode()
    {
        // Arrange
        var sink = new RecordingSink();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        engine.SetCheckpointSink(sink);

        // Act
        var id = engine.Start(CreateTwoStepDefinition());
        await WaitUntilAsync(() => sink.Checkpoints.Count >= 2);

        // Assert
        var afterFirstFact = sink.Checkpoints[1];
        var stepA = Assert.Single(afterFirstFact.Graph.Nodes, node => node.NodeName == "StepA");
        Assert.Equal(NodeState.Completed, stepA.State);
        var stepB = Assert.Single(afterFirstFact.Graph.Nodes, node => node.NodeName == "StepB");
        Assert.Equal(NodeState.Dispatched, stepB.State);
        Assert.Contains(afterFirstFact.Graph.Edges, edge => edge.From == stepA.NodeId && edge.To == stepB.NodeId);
        Assert.Equal(ExecutionPhase.Running, afterFirstFact.Phase);
        Assert.NotNull(id);
    }

    /// <summary>終端のステップの Checkpoint は、終端のフェーズで、発行済みと待機のノードを持たない。</summary>
    [Fact]
    public async Task Run_TerminalStep_ClosesOpenNodes()
    {
        // Arrange
        var sink = new RecordingSink();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        engine.SetCheckpointSink(sink);

        // Act
        engine.Start(CreateTwoStepDefinition());
        await WaitUntilAsync(() => sink.Checkpoints.Count >= 3);

        // Assert
        var last = sink.Checkpoints[^1];
        Assert.Equal(ExecutionPhase.Terminal, last.Phase);
        Assert.All(last.Graph.Nodes, node => Assert.Equal(NodeState.Completed, node.State));
    }

    /// <summary>次の Action は、Checkpoint を渡し終えてから呼ばれる。</summary>
    [Fact]
    public async Task Run_NextAction_IsCalledOnlyAfterSinkAccepted()
    {
        // Arrange
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stepBStarted = 0;
        var sink = new GateSink(seq => seq == 2 ? release.Task : Task.CompletedTask);
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        engine.SetCheckpointSink(sink);
        var definition = CreateTwoStepDefinition(onStepB: () => Interlocked.Increment(ref stepBStarted));

        // Act
        var id = engine.Start(definition);
        await WaitUntilAsync(() => sink.Seen.Contains(2));
        await Task.Delay(150);
        var startedWhileSinkBlocked = Volatile.Read(ref stepBStarted);
        release.SetResult();
        await WaitUntilAsync(() => engine.GetSnapshot(id)?.IsCompleted == true);

        // Assert
        Assert.Equal(0, startedWhileSinkBlocked);
        Assert.Equal(1, Volatile.Read(ref stepBStarted));
    }

    /// <summary>Checkpoint を渡せなかったステップの Action は、呼ばずに残す。</summary>
    [Fact]
    public async Task Run_WhenSinkFails_DoesNotCallNextAction()
    {
        // Arrange
        var stepBStarted = 0;
        var sink = new GateSink(seq => seq == 2 ? Task.FromException(new InvalidOperationException("save failed")) : Task.CompletedTask);
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        engine.SetCheckpointSink(sink);
        var definition = CreateTwoStepDefinition(onStepB: () => Interlocked.Increment(ref stepBStarted));

        // Act
        var id = engine.Start(definition);
        await WaitUntilAsync(() => sink.Seen.Contains(2));
        await Task.Delay(200);

        // Assert
        Assert.Equal(0, Volatile.Read(ref stepBStarted));
        Assert.False(engine.GetSnapshot(id)!.IsCompleted);
        var checkpoint = engine.ExportCheckpoint(id)!;
        Assert.Equal(NodeState.Dispatched, checkpoint.Graph.Nodes.Single(node => node.NodeName == "StepB").State);
    }

    /// <summary>設定が無い構成は、保存を待たずに進む。</summary>
    [Fact]
    public async Task Run_WithoutSink_ProceedsWithoutWaiting()
    {
        // Arrange
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);

        // Act
        var id = engine.Start(CreateTwoStepDefinition());
        await WaitUntilAsync(() => engine.GetSnapshot(id)?.IsCompleted == true);

        // Assert
        Assert.Equal(3, engine.ExportCheckpoint(id)!.CheckpointSeq);
    }

    /// <summary>同じ論理的な呼び出しの Fact が 2 回届いても、1 回だけ反映し、2 回目は連番を進めずに捨てる。</summary>
    [Fact]
    public void CommitFact_SameFactTwice_RecordsOnlyOnce()
    {
        // Arrange
        var definition = CreateTwoStepDefinition();
        var instance = new DefaultExecutionInstanceFactory().Create(definition, "e1");
        instance.InitializeContext(null);
        var eventProvider = new EventProvider("e1");
        var committer = new StepCommitter(
            new ExecutionEngine.ExecutionEngineLogger(NullLogger<ExecutionEngine.ExecutionEngineLogger>.Instance),
            "w1",
            () => false);
        var start = committer.CommitStart(instance, "StepA", null, mapInput: false);
        var nodeId = Assert.Single(start.Dispatches).Dispatch.NodeId;
        var outcome = new ActionOutcome(nodeId, "StepA", Fact.Completed, 1, null, 0, null);

        // Act
        var first = committer.CommitFact(instance, eventProvider, outcome);
        var second = committer.CommitFact(instance, eventProvider, outcome);

        // Assert
        Assert.NotNull(first.Checkpoint);
        Assert.True(second.Dropped);
        Assert.Null(second.Checkpoint);
        Assert.Equal(2, instance.CheckpointSeq);
    }

    /// <summary>発行の情報に、冪等キーと配送回数 1 が載る。</summary>
    [Fact]
    public void CommitStart_Dispatch_CarriesIdempotencyKeyAndFirstDelivery()
    {
        // Arrange
        var instance = new DefaultExecutionInstanceFactory().Create(CreateTwoStepDefinition(), "e1");
        instance.InitializeContext(null);
        var committer = new StepCommitter(
            new ExecutionEngine.ExecutionEngineLogger(NullLogger<ExecutionEngine.ExecutionEngineLogger>.Instance),
            "w1",
            () => false);

        // Act
        var start = committer.CommitStart(instance, "StepA", null, mapInput: false);

        // Assert
        var dispatch = Assert.Single(start.Dispatches).Dispatch;
        Assert.Equal(ActionIdempotencyKey.Create("e1", "StepA", 1), dispatch.IdempotencyKey);
        Assert.Equal(1, dispatch.Occurrence);
        Assert.Equal(1, dispatch.DeliveryCount);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.Fail($"Condition not met within {timeoutMs}ms.");
    }

    private static CompiledWorkflowDefinition CreateTwoStepDefinition(Action? onStepB = null) => new()
    {
        Name = "TwoStep",
        Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>(StringComparer.OrdinalIgnoreCase)
        {
            ["StepA"] = new Dictionary<string, TransitionTarget>(StringComparer.OrdinalIgnoreCase)
            {
                ["Completed"] = new TransitionTarget { Next = "StepB" },
            },
            ["StepB"] = new Dictionary<string, TransitionTarget>(StringComparer.OrdinalIgnoreCase)
            {
                ["Completed"] = new TransitionTarget { End = true },
            },
        },
        ForkTable = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
        JoinTable = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
        WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
        InitialState = "StepA",
        StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>(StringComparer.OrdinalIgnoreCase)
        {
            ["StepA"] = DefaultStateExecutor.Create(new ImmediateState(null)),
            ["StepB"] = DefaultStateExecutor.Create(new ImmediateState(onStepB)),
        }),
    };

    private sealed class ImmediateState(Action? onRun) : IState<object?, object?>
    {
        public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct)
        {
            onRun?.Invoke();
            return Task.FromResult(input);
        }
    }

    private sealed class RecordingSink : ICheckpointSink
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

            return ValueTask.CompletedTask;
        }
    }

    private sealed class GateSink(Func<long, Task> onAccept) : ICheckpointSink
    {
        private readonly List<long> _seen = [];

        public IReadOnlyList<long> Seen
        {
            get
            {
                lock (_seen)
                {
                    return _seen.ToList();
                }
            }
        }

        public async ValueTask AcceptAsync(ExecutionRuntimeCheckpoint checkpoint, CancellationToken cancellationToken)
        {
            lock (_seen)
            {
                _seen.Add(checkpoint.CheckpointSeq);
            }

            await onAccept(checkpoint.CheckpointSeq).ConfigureAwait(false);
        }
    }
}
