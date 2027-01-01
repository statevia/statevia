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

    /// <summary>再開を待つ Wait がある間だけ true を返す。終端か、載っていなければ false。</summary>
    [Fact]
    public async Task HasPendingWait_IsTrueOnlyWhileWaitIsOpen()
    {
        // Arrange
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        var id = engine.Start(CreateWaitDefinition());
        await engine.WaitForSettledAsync(id);
        var waitNodeId = Assert.Single(engine.ExportCheckpoint(id)!.PendingWaits).NodeId;

        // Act
        var whileWaiting = engine.HasPendingWait(id);
        engine.ResumeWaitNode(id, waitNodeId, "approve");
        await engine.WaitForSettledAsync(id);
        var afterCompleted = engine.HasPendingWait(id);

        // Assert
        Assert.True(whileWaiting);
        Assert.False(afterCompleted);
        Assert.False(engine.HasPendingWait("missing"));
    }

    /// <summary>待機だけになった実行は、休止として降ろせる。降ろした後の再開は、失われずに例外になる。</summary>
    [Fact]
    public async Task TryUnloadParked_WhenOnlyWaitIsLeft_UnloadsAndRejectsLaterResume()
    {
        // Arrange
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        var id = engine.Start(CreateWaitDefinition());
        await engine.WaitForSettledAsync(id);
        var waitNodeId = Assert.Single(engine.ExportCheckpoint(id)!.PendingWaits).NodeId;

        // Act
        var result = engine.TryUnloadParked(id);

        // Assert
        Assert.Equal(ParkedUnloadResult.Unloaded, result);
        Assert.Null(engine.GetSnapshot(id));
        Assert.Throws<InvalidOperationException>(() => engine.ResumeWaitNode(id, waitNodeId, "approve"));
    }

    /// <summary>待機に着いたステップの保存が終わるまでは、休止として降ろさない。</summary>
    [Fact]
    public async Task TryUnloadParked_WhileStepIsBeingSaved_ReturnsBusy()
    {
        // Arrange
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        engine.SetCheckpointSink(new BlockingSink(saving.Task));
        var id = engine.Start(CreateWaitDefinition());

        // Act
        var whileSaving = engine.TryUnloadParked(id);
        saving.SetResult();
        await engine.WaitForSettledAsync(id);
        var afterSaved = engine.TryUnloadParked(id);

        // Assert
        Assert.Equal(ParkedUnloadResult.Busy, whileSaving);
        Assert.Equal(ParkedUnloadResult.Unloaded, afterSaved);
    }

    /// <summary>終端の実行は、休止ではないので降ろさない。</summary>
    [Fact]
    public async Task TryUnloadParked_WhenTerminal_ReturnsNotParked()
    {
        // Arrange
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        var id = engine.Start(CreateWaitDefinition());
        await engine.CancelAsync(id);
        await engine.WaitForSettledAsync(id);

        // Act
        var result = engine.TryUnloadParked(id);

        // Assert
        Assert.Equal(ParkedUnloadResult.NotParked, result);
        Assert.NotNull(engine.GetSnapshot(id));
    }

    /// <summary>載っていない実行は、降ろし終えたものとして扱う。</summary>
    [Fact]
    public void TryUnloadParked_WhenNotLoaded_ReturnsUnloaded()
    {
        // Arrange
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);

        // Act
        var result = engine.TryUnloadParked("missing");

        // Assert
        Assert.Equal(ParkedUnloadResult.Unloaded, result);
    }

    /// <summary>休止して降ろすことと再開を同時に繰り返しても、再開は反映されるか例外になるかのどちらかで、黙って失われない。</summary>
    [Fact]
    public async Task TryUnloadParked_RacingWithResume_NeverLosesResumeSilently()
    {
        // Arrange
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        var definition = CreateWaitDefinition();

        for (var round = 0; round < 300; round++)
        {
            var id = engine.Start(definition);
            await engine.WaitForSettledAsync(id);
            var waitNodeId = Assert.Single(engine.ExportCheckpoint(id)!.PendingWaits).NodeId;
            using var start = new Barrier(2);

            // Act
            var resume = Task.Run(() =>
            {
                start.SignalAndWait();
                return Record.Exception(() => engine.ResumeWaitNode(id, waitNodeId, "approve"));
            });
            start.SignalAndWait();
            var unload = engine.TryUnloadParked(id);
            var rejected = await resume;
            await engine.WaitForSettledAsync(id);

            // Assert
            if (unload is ParkedUnloadResult.Unloaded)
                Assert.IsType<InvalidOperationException>(rejected);
            else
                Assert.True(rejected is null && engine.GetSnapshot(id) is { IsCompleted: true });
        }
    }

    private sealed class BlockingSink(Task saving) : ICheckpointSink
    {
        public async ValueTask AcceptAsync(ExecutionRuntimeCheckpoint checkpoint, CancellationToken cancellationToken) =>
            await saving.ConfigureAwait(false);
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
