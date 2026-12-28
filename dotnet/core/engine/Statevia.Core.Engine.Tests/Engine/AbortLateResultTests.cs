using Statevia.Core.Engine.Abstractions;
using Xunit;

namespace Statevia.Core.Engine.Tests.Engine;

/// <summary>Abort の後に、取り消しに協調しない Action が返した結果を捨てることを、載せ直した後まで含めて確かめる。</summary>
public sealed class AbortLateResultTests
{
    /// <summary>
    /// Abort して外した実行を同じ Engine に載せ直した後で、前の Action の結果が遅れて届いても、載せ直した実行には反映しない。
    /// 載せ直した実行は、呼び直した Action の結果で進む。
    /// </summary>
    [Fact]
    public async Task Abort_ThenRestoreInSameEngine_IgnoresLateResultOfFirstCall()
    {
        // Arrange
        var firstCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstResult = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondResult = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminal = new TaskCompletionSource<ExecutionRuntimeCheckpoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var definition = DurabilityScenario.Get("linear").Compile(async (context, _, body) =>
        {
            if (context.StateName != "A")
                return body();
            if (Interlocked.Increment(ref calls) > 1)
            {
                secondCalled.SetResult();
                return await secondResult.Task;
            }

            firstCalled.SetResult();
            var result = await firstResult.Task;
            firstReturned.SetResult();
            return result;
        });
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        engine.SetCheckpointSink(new TerminalSink(terminal));
        var id = engine.Start(definition);
        await firstCalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var saved = engine.ExportCheckpoint(id)!;

        // Act
        engine.Abort(id);
        engine.Unload(id);
        engine.Restore(saved.ExecutionId, definition, saved);
        engine.Run(id);
        await secondCalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        firstResult.SetResult("late");
        await firstReturned.Task.WaitAsync(TimeSpan.FromSeconds(10));
        secondResult.SetResult("redelivered");
        var final = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        var node = Assert.Single(final.Graph.Nodes, node => node.NodeName == "A");
        Assert.Equal("redelivered", node.Output?.GetString());
        Assert.Equal(2, node.DeliveryCount);
        Assert.Equal("""{"fromA":"redelivered"}""", CanonicalJson.Write(final.Graph.Nodes.Single(next => next.NodeName == "B").Input));
    }

    /// <summary>分岐の枝で Abort すると、すべての枝の遅れた結果を捨て、Checkpoint は打ち切りの前の断面のままになる。</summary>
    [Fact]
    public async Task Abort_WhileBothBranchesRun_DropsResultsOfAllBranches()
    {
        // Arrange
        using var branchesCalled = new CountdownEvent(2);
        using var branchesReturned = new CountdownEvent(2);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var joined = 0;
        var definition = DurabilityScenario.Get("fork").Compile(async (context, _, body) =>
        {
            if (context.StateName is "A1" or "B1")
            {
                branchesCalled.Signal();
                await release.Task;
                branchesReturned.Signal();
            }
            else if (context.StateName == "After")
            {
                Interlocked.Increment(ref joined);
            }

            return body();
        });
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        var id = engine.Start(definition);
        Assert.True(branchesCalled.Wait(TimeSpan.FromSeconds(10)));
        var before = engine.ExportCheckpoint(id)!;

        // Act
        engine.Abort(id);
        release.SetResult();
        var returned = branchesReturned.Wait(TimeSpan.FromSeconds(10));

        // Park は、呼び出し中の Action がすべて戻り、結果の扱いが決まるまで待つ。
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await engine.ParkAsync(id, deadline.Token);

        // Assert
        Assert.True(returned);
        var after = engine.ExportCheckpoint(id)!;
        Assert.Equal(before.CheckpointSeq, after.CheckpointSeq);
        Assert.Equal(2, after.Graph.Nodes.Count(node => node.State is NodeState.Dispatched));
        Assert.Equal(0, joined);
    }

    private sealed class TerminalSink(TaskCompletionSource<ExecutionRuntimeCheckpoint> terminal) : ICheckpointSink
    {
        public ValueTask AcceptAsync(ExecutionRuntimeCheckpoint checkpoint, CancellationToken cancellationToken)
        {
            if (checkpoint.IsTerminal)
                terminal.TrySetResult(checkpoint);
            return ValueTask.CompletedTask;
        }
    }
}
