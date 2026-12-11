using Microsoft.Extensions.Logging.Abstractions;
using Statevia.Runtime.Services;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>WorkerDrainCoordinator（Worker のドレインの上限時間と打ち切り）の単体テスト。</summary>
public sealed class WorkerDrainCoordinatorTests
{
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(5);

    /// <summary>上限時間の前に処理が終われば、打ち切りのトークンは発火しない。</summary>
    [Fact]
    public async Task DrainAsync_WhenWorkFinishesBeforeTimeout_DoesNotAbort()
    {
        // Arrange
        var time = new ManualTimeProvider();
        using var sut = new WorkerDrainCoordinator(DrainTimeout, time, NullLogger.Instance);
        var work = new TaskCompletionSource();
        var drain = sut.DrainAsync(work.Task, inFlightCount: 1, static () => []);

        // Act
        time.Advance(DrainTimeout - TimeSpan.FromSeconds(1));
        work.SetResult();
        await drain.WaitAsync(StepTimeout);

        // Assert
        Assert.False(sut.AbortToken.IsCancellationRequested);
    }

    /// <summary>上限時間を過ぎたら打ち切りのトークンが発火し、処理が抜けるまで戻らない。</summary>
    [Fact]
    public async Task DrainAsync_WhenTimeoutElapses_AbortsAndWaitsForWork()
    {
        // Arrange
        var time = new ManualTimeProvider();
        using var sut = new WorkerDrainCoordinator(DrainTimeout, time, NullLogger.Instance);
        var work = new TaskCompletionSource();
        var aborted = new TaskCompletionSource();
        using var registration = sut.AbortToken.Register(aborted.SetResult);
        var drain = sut.DrainAsync(work.Task, inFlightCount: 1, static () => []);

        // Act
        time.Advance(DrainTimeout);
        await aborted.Task.WaitAsync(StepTimeout);
        var returnedBeforeWork = drain.IsCompleted;
        work.SetResult();
        await drain.WaitAsync(StepTimeout);

        // Assert
        Assert.False(returnedBeforeWork);
    }

    /// <summary>上限時間が 0 なら、待たずに打ち切る。</summary>
    [Fact]
    public async Task DrainAsync_WhenTimeoutZero_AbortsImmediately()
    {
        // Arrange
        using var sut = new WorkerDrainCoordinator(TimeSpan.Zero, new ManualTimeProvider(), NullLogger.Instance);
        var work = new TaskCompletionSource();
        using var registration = sut.AbortToken.Register(work.SetResult);

        // Act
        await sut.DrainAsync(work.Task, inFlightCount: 1, static () => []).WaitAsync(StepTimeout);

        // Assert
        Assert.True(sut.AbortToken.IsCancellationRequested);
    }

    /// <summary>処理中の work item が無ければ、上限時間が 0 でも打ち切らずに戻る。</summary>
    [Fact]
    public async Task DrainAsync_WhenNothingInFlight_ReturnsWithoutAbort()
    {
        // Arrange
        using var sut = new WorkerDrainCoordinator(TimeSpan.Zero, new ManualTimeProvider(), NullLogger.Instance);

        // Act
        await sut.DrainAsync(Task.CompletedTask, inFlightCount: 0, static () => []).WaitAsync(StepTimeout);

        // Assert
        Assert.False(sut.AbortToken.IsCancellationRequested);
    }

    /// <summary>手で時刻を進める時計。期限の来たタイマーは <see cref="Advance"/> の中で発火する。</summary>
    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, _ticks + dueTime.Ticks);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan amount)
        {
            _ticks += amount.Ticks;
            foreach (var timer in _timers.ToList())
                timer.FireIfDue(_ticks);
        }

        private sealed class ManualTimer(TimerCallback callback, object? state, long dueTicks) : ITimer
        {
            private bool _done;

            public void FireIfDue(long nowTicks)
            {
                if (_done || nowTicks < dueTicks)
                    return;
                _done = true;
                callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => !_done;

            public void Dispose() => _done = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
