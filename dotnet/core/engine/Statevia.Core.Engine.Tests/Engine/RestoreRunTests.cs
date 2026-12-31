using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Execution;
using Xunit;

namespace Statevia.Core.Engine.Tests.Engine;

/// <summary>
/// 実行のライフサイクル（Create・Run・Restore・Park・Abort・Unload）の契約を確かめる。
/// Restore は何も発行せず、Run が発行済みのノードを再発行する。Unload は休止・打ち切り・終端のときだけ許す。
/// </summary>
public sealed class RestoreRunTests
{
    /// <summary>Restore だけでは Action を 1 回も呼ばない。Run を呼んで初めて、発行済みのノードを再発行する（配送回数 +1）。</summary>
    [Fact]
    public async Task Restore_DoesNotInvokeAction_UntilRun()
    {
        // Arrange
        var checkpoint = await CaptureDispatchedCheckpointAsync();
        var calls = new CallCounter();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);

        // Act
        engine.Restore(checkpoint.ExecutionId, CreateTwoStepDefinition(calls), checkpoint);
        await Task.Delay(200);
        var callsAfterRestore = calls.Count;
        engine.Run(checkpoint.ExecutionId);
        await WaitUntilAsync(() => engine.GetSnapshot(checkpoint.ExecutionId)?.IsCompleted == true);

        // Assert
        Assert.Equal(0, callsAfterRestore);
        var restored = engine.ExportCheckpoint(checkpoint.ExecutionId)!;
        Assert.Equal(2, restored.Graph.Nodes.Single(node => node.NodeName == "StepA").DeliveryCount);
    }

    /// <summary>再発行した Action には、最初の発行と同じ冪等キーと Occurrence が届き、DeliveryCount だけが増える。</summary>
    [Fact]
    public async Task Run_RedeliveredAction_ReceivesSameKeyAndIncrementedDeliveryCount()
    {
        // Arrange
        var checkpoint = await CaptureDispatchedCheckpointAsync();
        StateContext? received = null;
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        engine.Restore(
            checkpoint.ExecutionId,
            CreateTwoStepDefinition(new CallCounter(), onStepA: context => received = context),
            checkpoint);

        // Act
        engine.Run(checkpoint.ExecutionId);
        await WaitUntilAsync(() => engine.GetSnapshot(checkpoint.ExecutionId)?.IsCompleted == true);

        // Assert
        Assert.NotNull(received);
        Assert.Equal(ActionIdempotencyKey.Create(checkpoint.ExecutionId, "StepA", 1), received.IdempotencyKey);
        Assert.Equal((1, 2), (received.Occurrence, received.DeliveryCount));
    }

    /// <summary>循環で同じ State をもう一度通ると、Occurrence が増えて冪等キーが変わり、DeliveryCount は 1 から始まる。</summary>
    [Fact]
    public async Task Start_LoopVisitsStateAgain_ReceivesNewKeyPerOccurrence()
    {
        // Arrange
        var received = new System.Collections.Concurrent.ConcurrentQueue<StateContext>();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // 2 回目の StepA で止めて、循環を続けさせない。
        var steps = CreateTwoStepDefinition(
            new CallCounter(),
            stepAWork: () => received.Count >= 2 ? hold.Task : Task.CompletedTask,
            onStepA: received.Enqueue);
        var definition = new CompiledWorkflowDefinition
        {
            Name = steps.Name,
            Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>(StringComparer.OrdinalIgnoreCase)
            {
                ["StepA"] = steps.Transitions["StepA"],
                ["StepB"] = new Dictionary<string, TransitionTarget>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Completed"] = new TransitionTarget { Next = "StepA" },
                },
            },
            ForkTable = steps.ForkTable,
            JoinTable = steps.JoinTable,
            WaitEventRouteTable = steps.WaitEventRouteTable,
            InitialState = steps.InitialState,
            StateExecutorFactory = steps.StateExecutorFactory,
        };
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);

        // Act
        var id = engine.Start(definition);
        await WaitUntilAsync(() => received.Count >= 2);
        engine.Abort(id);
        hold.TrySetResult();

        // Assert
        Assert.Equal([(1, 1), (2, 1)], received.Select(context => (context.Occurrence, context.DeliveryCount)));
        Assert.Equal(
            [ActionIdempotencyKey.Create(id, "StepA", 1), ActionIdempotencyKey.Create(id, "StepA", 2)],
            received.Select(context => context.IdempotencyKey));
    }

    /// <summary>Restore の後、Run の前に Cancel を渡すと、発行済みのノードは Cancelled になり、再発行されない。</summary>
    [Fact]
    public async Task Cancel_AfterRestoreBeforeRun_DoesNotRedispatch()
    {
        // Arrange
        var checkpoint = await CaptureDispatchedCheckpointAsync();
        var calls = new CallCounter();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        engine.Restore(checkpoint.ExecutionId, CreateTwoStepDefinition(calls), checkpoint);

        // Act
        await engine.CancelAsync(checkpoint.ExecutionId);
        engine.Run(checkpoint.ExecutionId);
        await Task.Delay(200);

        // Assert
        Assert.Equal(0, calls.Count);
        var snapshot = engine.GetSnapshot(checkpoint.ExecutionId)!;
        Assert.True(snapshot.IsCancelled);
        var node = Assert.Single(engine.ExportCheckpoint(checkpoint.ExecutionId)!.Graph.Nodes);
        Assert.Equal("Cancelled", node.Fact);
    }

    /// <summary>配送ポリシーが再発行しないノードは、呼ばずに Failed（action.outcome_unknown）にして、実行を Failed で終える。</summary>
    [Fact]
    public async Task Run_NoRedeliverNode_FailsWithoutInvokingAction()
    {
        // Arrange
        var checkpoint = await CaptureDispatchedCheckpointAsync();
        var calls = new CallCounter();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        engine.Restore(checkpoint.ExecutionId, CreateTwoStepDefinition(calls), checkpoint);

        // Act
        engine.Run(checkpoint.ExecutionId, _ => ActionDeliveryPolicy.NoRedeliver);
        await WaitUntilAsync(() => engine.GetSnapshot(checkpoint.ExecutionId)?.IsFailed == true);

        // Assert
        Assert.Equal(0, calls.Count);
        var node = Assert.Single(engine.ExportCheckpoint(checkpoint.ExecutionId)!.Graph.Nodes);
        Assert.Equal("Failed", node.Fact);
        Assert.Equal(CheckpointFailureCodes.ActionOutcomeUnknown, node.Failure!.Code);
    }

    /// <summary>Run は実行ごとに 1 回だけ呼べる。</summary>
    [Fact]
    public void Run_Twice_Throws()
    {
        // Arrange
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        var created = engine.Create(CreateTwoStepDefinition(new CallCounter()));
        engine.Run(created.ExecutionId);

        // Act
        var act = () => engine.Run(created.ExecutionId);

        // Assert
        Assert.Throws<InvalidOperationException>(act);
    }

    /// <summary>Create は受け付け済みの Checkpoint を返し、Run を呼ぶまで何も発行しない。</summary>
    [Fact]
    public async Task Create_ReturnsCreatedCheckpoint_AndInvokesNothingUntilRun()
    {
        // Arrange
        var calls = new CallCounter();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);

        // Act
        var created = engine.Create(CreateTwoStepDefinition(calls), input: "payload");
        await Task.Delay(200);
        var callsBeforeRun = calls.Count;
        engine.Run(created.ExecutionId);
        await WaitUntilAsync(() => engine.GetSnapshot(created.ExecutionId)?.IsCompleted == true);

        // Assert
        Assert.Equal(ExecutionPhase.Created, created.Phase);
        Assert.Equal(0, created.CheckpointSeq);
        Assert.Empty(created.Graph.Nodes);
        Assert.Equal("StepA", created.Start!.StartState);
        Assert.Equal(0, callsBeforeRun);
        Assert.Equal(2, calls.Count);
    }

    /// <summary>受け付け済みの Checkpoint を別の Engine で Restore して Run すると、先頭の State のステップから始まる。</summary>
    [Fact]
    public async Task Restore_CreatedCheckpoint_RunStartsFromFirstState()
    {
        // Arrange
        var calls = new CallCounter();
        using var first = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        var created = first.Create(CreateTwoStepDefinition(new CallCounter()));
        using var second = ExecutionEngineTestHarness.Create(maxParallelism: 2);

        // Act
        second.Restore(created.ExecutionId, CreateTwoStepDefinition(calls), created);
        second.Run(created.ExecutionId);
        await WaitUntilAsync(() => second.GetSnapshot(created.ExecutionId)?.IsCompleted == true);

        // Assert
        Assert.Equal(2, calls.Count);
    }

    /// <summary>休止でも打ち切りでも終端でもない実行の Unload は拒否する。Abort した後は外せる。</summary>
    [Fact]
    public async Task Unload_RunningExecution_ThrowsUntilAborted()
    {
        // Arrange
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        var id = engine.Start(CreateSlowDefinition(started, release));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Act
        var rejected = Assert.Throws<InvalidOperationException>(() => engine.Unload(id));
        engine.Abort(id);
        var unloaded = engine.Unload(id);

        // Assert
        Assert.Contains("Abort", rejected.Message, StringComparison.Ordinal);
        Assert.True(unloaded);
        Assert.Null(engine.GetSnapshot(id));
        release.TrySetResult();
    }

    /// <summary>発行済みが 0 で待機だけが残った実行（休止）と、終端の実行は、Abort せずに Unload できる。</summary>
    [Fact]
    public async Task Unload_ParkedAndTerminalExecutions_Succeed()
    {
        // Arrange
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        var waitingId = engine.Start(CreateWaitDefinition());
        var doneId = engine.Start(CreateTwoStepDefinition(new CallCounter()));
        await WaitUntilAsync(() => engine.ExportCheckpoint(waitingId)?.Phase == ExecutionPhase.Parked);
        await WaitUntilAsync(() => engine.GetSnapshot(doneId)?.IsCompleted == true);

        // Act
        var parkedUnloaded = engine.Unload(waitingId);
        var terminalUnloaded = engine.Unload(doneId);

        // Assert
        Assert.True(parkedUnloaded);
        Assert.True(terminalUnloaded);
    }

    /// <summary>Abort の後に協調しない Action が結果を返しても、その Fact は記録されない（Checkpoint は最後に保存した値のまま）。</summary>
    [Fact]
    public async Task Abort_DropsFactFromUncooperativeAction()
    {
        // Arrange
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        var id = engine.Start(CreateSlowDefinition(started, release, cooperative: false));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var before = engine.ExportCheckpoint(id)!;

        // Act
        engine.Abort(id);
        release.SetResult();
        await Task.Delay(200);

        // Assert
        var after = engine.ExportCheckpoint(id)!;
        Assert.Equal(before.CheckpointSeq, after.CheckpointSeq);
        Assert.False(engine.GetSnapshot(id)!.IsTerminal);
        Assert.Null(Assert.Single(after.Graph.Nodes).Fact);
    }

    /// <summary>Park は呼び出し中の Action が戻るのを待ち、次の Action は呼ばずに記録だけして休止にする。</summary>
    [Fact]
    public async Task ParkAsync_WaitsForRunningAction_AndHoldsNextDispatch()
    {
        // Arrange
        var calls = new CallCounter();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        var id = engine.Start(CreateTwoStepDefinition(calls, async () =>
        {
            started.TrySetResult();
            await release.Task;
        }));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Act
        var park = engine.ParkAsync(id);
        await Task.Delay(100);
        var completedEarly = park.IsCompleted;
        release.SetResult();
        await park.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.False(completedEarly);
        Assert.Equal(1, calls.Count);
        var checkpoint = engine.ExportCheckpoint(id)!;
        Assert.Contains(checkpoint.Graph.Nodes, node => node.NodeName == "StepB" && node.State == NodeState.Dispatched);
        Assert.True(engine.Unload(id));
    }

    /// <summary>Park は、反映したステップの保存が終わるのも待つ。保存の後も、決めてあった Action は呼ばない。</summary>
    [Fact]
    public async Task ParkAsync_WhileStepIsBeingSaved_WaitsForSaveAndDispatchesNothing()
    {
        // Arrange
        var calls = new CallCounter();
        var sink = new BlockingSink();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        engine.SetCheckpointSink(sink);
        var id = engine.Start(CreateTwoStepDefinition(calls));
        await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Act
        var park = engine.ParkAsync(id);
        var completedEarly = park.IsCompleted;
        sink.Release.SetResult();
        await park.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.False(completedEarly);
        Assert.Equal(0, calls.Count);
        Assert.True(engine.Unload(id));
    }

    /// <summary>渡し先に渡すトークンは、実行の Cancel では取り消されず、打ち切り（Host が手放したとき）で取り消される。</summary>
    [Fact]
    public async Task CheckpointSinkToken_IsCancelledByAbortButNotByCancel()
    {
        // Arrange
        var sink = new BlockingSink();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        engine.SetCheckpointSink(sink);
        var id = engine.Start(CreateTwoStepDefinition(new CallCounter()));
        await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Act
        await engine.CancelAsync(id);
        var afterCancel = sink.Token.IsCancellationRequested;
        engine.Abort(id);
        var afterAbort = sink.Token.IsCancellationRequested;
        sink.Release.SetResult();

        // Assert
        Assert.False(afterCancel);
        Assert.True(afterAbort);
    }

    /// <summary>Park の期限（CancellationToken）を過ぎると OperationCanceledException になり、Host が Abort できる。</summary>
    [Fact]
    public async Task ParkAsync_WhenDeadlineExpires_ThrowsOperationCanceled()
    {
        // Arrange
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        var id = engine.Start(CreateSlowDefinition(started, release));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        // Act
        var act = () => engine.ParkAsync(id, deadline.Token);

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(act);
        engine.Abort(id);
        Assert.True(engine.Unload(id));
        release.TrySetResult();
    }

    private static async Task<ExecutionRuntimeCheckpoint> CaptureDispatchedCheckpointAsync()
    {
        // 開始のステップの保存を失敗させ、先頭の State が発行済みで、Action がまだ呼ばれていない断面を固定する。
        var sink = new FailingSink();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        engine.SetCheckpointSink(sink);
        var id = engine.Start(CreateTwoStepDefinition(new CallCounter()));
        await WaitUntilAsync(() => sink.Captured is not null);
        engine.Abort(id);
        return sink.Captured!;
    }

    private static CompiledWorkflowDefinition CreateTwoStepDefinition(
        CallCounter calls,
        Func<Task>? stepAWork = null,
        Action<StateContext>? onStepA = null) => new()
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
                ["StepA"] = new DefaultStateExecutor(async (context, _, _) =>
                {
                    calls.Increment();
                    onStepA?.Invoke(context);
                    if (stepAWork is not null)
                    {
                        await stepAWork();
                    }

                    return null;
                }),
                ["StepB"] = new DefaultStateExecutor((_, _, _) =>
                {
                    calls.Increment();
                    return Task.FromResult<object?>(null);
                }),
            }),
        };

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

    private static CompiledWorkflowDefinition CreateSlowDefinition(
        TaskCompletionSource started,
        TaskCompletionSource release,
        bool cooperative = true) => new()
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
                    await (cooperative ? release.Task.WaitAsync(ct) : release.Task);
                    return null;
                }),
            }),
        };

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

    private sealed class CallCounter
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Increment() => Interlocked.Increment(ref _count);
    }

    /// <summary>解放するまで、保存を終えない。</summary>
    private sealed class BlockingSink : ICheckpointSink
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken Token { get; private set; }

        public async ValueTask AcceptAsync(ExecutionRuntimeCheckpoint checkpoint, CancellationToken cancellationToken)
        {
            Token = cancellationToken;
            Entered.TrySetResult();
            await Release.Task;
        }
    }

    /// <summary>最初の Checkpoint を控え、保存に失敗させる（次の Action を呼ばせない）。</summary>
    private sealed class FailingSink : ICheckpointSink
    {
        public ExecutionRuntimeCheckpoint? Captured { get; private set; }

        public ValueTask AcceptAsync(ExecutionRuntimeCheckpoint checkpoint, CancellationToken cancellationToken)
        {
            Captured ??= checkpoint;
            throw new InvalidOperationException("sink unavailable");
        }
    }
}
