using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Engine;
using Xunit;

namespace Statevia.Core.Engine.Tests.Engine;

/// <summary>
/// Host が、載せた実行を手放す時機を知るための待ち（<see cref="IExecutionEngine.WaitForSettledAsync"/> と
/// <see cref="IExecutionEngine.WaitForIdleAsync"/>）が、進むものがある間は戻らず、無くなったら戻ることを確かめる。
/// </summary>
public sealed class WaitForSettledTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    /// <summary>「まだ戻らない」ことを確かめるときに置く間。</summary>
    private static readonly TimeSpan StillWaiting = TimeSpan.FromMilliseconds(150);

    /// <summary>載っていない実行は、どちらの待ちもすぐ戻る。</summary>
    [Fact]
    public async Task Wait_WhenNotLoaded_ReturnsImmediately()
    {
        // Arrange
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);

        // Act
        var exception = await Record.ExceptionAsync(() => Task.WhenAll(
            engine.WaitForSettledAsync("missing"),
            engine.WaitForIdleAsync("missing")).WaitAsync(Limit));

        // Assert
        Assert.Null(exception);
    }

    /// <summary>Action が動いている間は戻らず、実行が終端に着いたら戻る。</summary>
    [Fact]
    public async Task Settled_WhileActionRuns_ReturnsOnlyAfterTerminal()
    {
        // Arrange
        using var held = new HeldLinear();
        var id = await held.StartAsync();

        // Act
        var settled = held.Engine.WaitForSettledAsync(id);
        await Task.Delay(StillWaiting);
        var returnedWhileRunning = settled.IsCompleted;
        held.Release();
        await settled.WaitAsync(Limit);

        // Assert
        Assert.False(returnedWhileRunning);
        Assert.True(held.Engine.GetSnapshot(id)!.IsCompleted);
    }

    /// <summary>待ち始めより先に終わっていた実行は、すぐ戻る（終わりを取りこぼさない）。</summary>
    [Fact]
    public async Task Settled_WhenAlreadyFinished_ReturnsImmediately()
    {
        // Arrange
        using var held = new HeldLinear();
        var id = await held.StartAsync();
        held.Release();
        await held.Engine.WaitForSettledAsync(id).WaitAsync(Limit);

        // Act
        var second = held.Engine.WaitForSettledAsync(id);

        // Assert
        Assert.True(second.IsCompletedSuccessfully);
    }

    /// <summary>待機に着いた実行は終端でなくても戻る。</summary>
    [Fact]
    public async Task Settled_WhenWaiting_ReturnsWithPendingWait()
    {
        // Arrange
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);

        // Act
        var id = engine.Start(DurabilityScenario.Get("wait").Compile((_, _, body) => Task.FromResult(body())));
        await engine.WaitForSettledAsync(id).WaitAsync(Limit);

        // Assert
        Assert.False(engine.GetSnapshot(id)!.IsTerminal);
        Assert.NotEmpty(engine.ExportCheckpoint(id)!.PendingWaits);
    }

    /// <summary>Fork の展開のハンドラが子を作っている間は戻らず、終わったら合流待ちとして戻る。</summary>
    [Fact]
    public async Task Settled_WhileForkExpansionHandlerRuns_WaitsForHandler()
    {
        // Arrange
        var called = NewSignal();
        var expanded = NewSignal();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        engine.SetForkExpansionHandler(_ =>
        {
            called.TrySetResult();
            return expanded.Task;
        });
        var id = engine.Start(DurabilityScenario.Get("fork").Compile((_, _, body) => Task.FromResult(body())));
        await called.Task.WaitAsync(Limit);

        // Act
        var settled = engine.WaitForSettledAsync(id);
        await Task.Delay(StillWaiting);
        var returnedWhileExpanding = settled.IsCompleted;
        expanded.SetResult();
        await settled.WaitAsync(Limit);

        // Assert
        Assert.False(returnedWhileExpanding);
        Assert.Equal(ExecutionPhase.Parked, engine.ExportCheckpoint(id)!.Phase);
    }

    /// <summary>取り消しに応じない Action が残っていても、終端の待ちは戻り、Action の終わりの待ちは戻らない。</summary>
    [Fact]
    public async Task Cancel_WhenActionIgnoresCancellation_SettlesButIsNotIdle()
    {
        // Arrange
        using var held = new HeldLinear();
        var id = await held.StartAsync();
        var settled = held.Engine.WaitForSettledAsync(id);

        // Act
        await held.Engine.CancelAsync(id);
        await settled.WaitAsync(Limit);
        var idle = held.Engine.WaitForIdleAsync(id);
        await Task.Delay(StillWaiting);
        var idleWhileRunning = idle.IsCompleted;
        held.Release();
        await idle.WaitAsync(Limit);

        // Assert
        Assert.True(held.Engine.GetSnapshot(id)!.IsCancelled);
        Assert.False(idleWhileRunning);
    }

    /// <summary>打ち切りで、待っている側が戻る。続けて Unload しても同じ。</summary>
    /// <param name="unload">打ち切った後に Unload もするか。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Settled_WhenDiscarded_Returns(bool unload)
    {
        // Arrange
        using var held = new HeldLinear();
        var id = await held.StartAsync();
        var settled = held.Engine.WaitForSettledAsync(id);

        // Act
        held.Engine.Abort(id);
        if (unload)
            held.Engine.Unload(id);
        var exception = await Record.ExceptionAsync(() => settled.WaitAsync(Limit));

        // Assert
        Assert.Null(exception);
    }

    /// <summary>呼び出し元が待ちを取り消すと、実行には触れずに取り消しの例外で終わる。</summary>
    [Fact]
    public async Task Settled_WhenCallerCancels_ThrowsAndKeepsExecution()
    {
        // Arrange
        using var held = new HeldLinear();
        var id = await held.StartAsync();
        using var caller = new CancellationTokenSource();
        var settled = held.Engine.WaitForSettledAsync(id, caller.Token);

        // Act
        await caller.CancelAsync();
        var exception = await Record.ExceptionAsync(() => settled.WaitAsync(Limit));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(exception);
        Assert.False(held.Engine.GetSnapshot(id)!.IsTerminal);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>直列の定義の先頭の Action を、合図があるまで終わらせない。取り消しには応じない。</summary>
    private sealed class HeldLinear : IDisposable
    {
        private readonly TaskCompletionSource _started = NewSignal();
        private readonly TaskCompletionSource _release = NewSignal();

        public ExecutionEngine Engine { get; } = ExecutionEngineTestHarness.Create(maxParallelism: 1);

        public async Task<string> StartAsync()
        {
            var id = Engine.Start(DurabilityScenario.Get("linear").Compile(async (context, _, body) =>
            {
                if (context.StateName == "A")
                {
                    _started.TrySetResult();
                    await _release.Task;
                }

                return body();
            }));
            await _started.Task.WaitAsync(Limit);
            return id;
        }

        public void Release() => _release.TrySetResult();

        public void Dispose()
        {
            Release();
            Engine.Dispose();
        }
    }
}
