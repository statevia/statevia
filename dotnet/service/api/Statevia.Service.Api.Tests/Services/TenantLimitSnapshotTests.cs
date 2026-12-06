using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Infrastructure.Persistence;
using Statevia.Runtime.Services;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>
/// テナント上限のスナップショットが、評価を DB で待たせず、評価の有無に関わらず間隔ごとに読み直し、失敗しても直前の上書きを使い続けることを確かめる（要件 5）。
/// </summary>
public sealed class TenantLimitSnapshotTests
{
    private static readonly Guid TenantA = Guid.Parse("01800000-0000-7000-8000-00000000000a");
    private static readonly Guid TenantB = Guid.Parse("01800000-0000-7000-8000-00000000000b");

    private static readonly TenantLimitDeployment Deployment =
        TenantLimitDeployment.Create(null, null, null, 60, new TenantLimitCeilingOptions());

    /// <summary>テストの待ちの上限。ループが止まったときにテストが終わらなくならないため。</summary>
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    /// <summary>上書きは対象のテナントだけに効き、行の無いテナントはデプロイ既定になる。</summary>
    [Fact]
    public async Task Resolve_AfterLoad_AppliesOverrideOnlyToItsTenant()
    {
        // Arrange
        var reader = new StubReader();
        reader.Enqueue([new(TenantA, "sandbox.timeoutSeconds", 120m)]);
        using var snapshot = CreateSnapshot(reader, new ManualClock());
        await StartAndWaitFirstLoadAsync(snapshot);

        // Act
        var tenantA = snapshot.Resolve(TenantA, TenantLimitCatalog.SandboxTimeoutSeconds);
        var tenantB = snapshot.Resolve(TenantB, TenantLimitCatalog.SandboxTimeoutSeconds);

        // Assert
        Assert.Equal((120m, TenantLimitValueSource.Override), (tenantA.Value, tenantA.Source));
        Assert.Equal((60m, TenantLimitValueSource.DeploymentDefault), (tenantB.Value, tenantB.Source));
    }

    /// <summary>初回の読込が終わる前の評価は待たずに、上書き無しとしてデプロイ既定を返す。</summary>
    [Fact]
    public async Task Resolve_BeforeFirstLoadCompletes_ReturnsDeploymentDefaultWithoutWaiting()
    {
        // Arrange
        var reader = new StubReader();
        var pending = reader.EnqueuePending();
        using var snapshot = CreateSnapshot(reader, new ManualClock());
        var firstLoad = snapshot.NextRefreshCompleted;
        await snapshot.StartAsync(CancellationToken.None);

        // Act
        var resolution = snapshot.Resolve(TenantA, TenantLimitCatalog.SandboxTimeoutSeconds);

        // Assert
        Assert.Equal((60m, TenantLimitValueSource.DeploymentDefault), (resolution.Value, resolution.Source));
        pending.SetResult([]);
        await firstLoad.WaitAsync(WaitLimit);
    }

    /// <summary>評価は読み直しのきっかけにならず、間隔が来るまでは何度評価しても DB を 1 回しか読まない。</summary>
    [Fact]
    public async Task Resolve_BeforeInterval_DoesNotReadAgain()
    {
        // Arrange
        var reader = new StubReader();
        reader.Enqueue([new(TenantA, "sandbox.timeoutSeconds", 120m)]);
        var clock = new ManualClock();
        using var snapshot = CreateSnapshot(reader, clock);
        await StartAndWaitFirstLoadAsync(snapshot);

        // Act
        clock.Advance(TenantLimitSnapshot.RefreshInterval - TimeSpan.FromSeconds(1));
        var resolutions = await Task.WhenAll(Enumerable.Range(0, 32)
            .Select(_ => Task.Run(() => snapshot.Resolve(TenantA, TenantLimitCatalog.SandboxTimeoutSeconds))));

        // Assert
        Assert.All(resolutions, resolution => Assert.Equal(120m, resolution.Value));
        Assert.Equal(1, reader.CallCount);
    }

    /// <summary>評価が無くても間隔ごとに読み直し、読み直したあとの最初の評価が新しい上書きを返す。</summary>
    [Fact]
    public async Task Resolve_AfterIntervalWithoutEvaluation_ReturnsNewOverrideOnFirstEvaluation()
    {
        // Arrange
        var reader = new StubReader();
        reader.Enqueue([new(TenantA, "sandbox.timeoutSeconds", 120m)]);
        reader.Enqueue([new(TenantA, "sandbox.timeoutSeconds", 300m)]);
        var clock = new ManualClock();
        using var snapshot = CreateSnapshot(reader, clock);
        await StartAndWaitFirstLoadAsync(snapshot);
        var secondLoad = snapshot.NextRefreshCompleted;

        // Act
        clock.Advance(TenantLimitSnapshot.RefreshInterval);
        await secondLoad.WaitAsync(WaitLimit);
        var resolution = snapshot.Resolve(TenantA, TenantLimitCatalog.SandboxTimeoutSeconds);

        // Assert
        Assert.Equal(2, reader.CallCount);
        Assert.Equal((300m, TenantLimitValueSource.Override), (resolution.Value, resolution.Source));
    }

    /// <summary>再読込が失敗しても、直前に成功した上書きで評価し続ける。</summary>
    [Fact]
    public async Task Resolve_AfterRefreshFails_KeepsPreviousOverride()
    {
        // Arrange
        var reader = new StubReader();
        reader.Enqueue([new(TenantA, "sandbox.timeoutSeconds", 120m)]);
        reader.EnqueueFailure(new InvalidOperationException("database unavailable"));
        var clock = new ManualClock();
        using var snapshot = CreateSnapshot(reader, clock);
        await StartAndWaitFirstLoadAsync(snapshot);
        var failedLoad = snapshot.NextRefreshCompleted;
        clock.Advance(TenantLimitSnapshot.RefreshInterval);
        await failedLoad.WaitAsync(WaitLimit);

        // Act
        var resolution = snapshot.Resolve(TenantA, TenantLimitCatalog.SandboxTimeoutSeconds);

        // Assert
        Assert.Equal(2, reader.CallCount);
        Assert.Equal((120m, TenantLimitValueSource.Override), (resolution.Value, resolution.Source));
    }

    /// <summary>再読込が失敗したあとは、間隔が来るまで読みに行かず、間隔が来たら読み直す。</summary>
    [Fact]
    public async Task Loop_AfterRefreshFails_RetriesOnlyAfterInterval()
    {
        // Arrange
        var reader = new StubReader();
        reader.EnqueueFailure(new InvalidOperationException("database unavailable"));
        reader.Enqueue([new(TenantA, "sandbox.timeoutSeconds", 300m)]);
        var clock = new ManualClock();
        using var snapshot = CreateSnapshot(reader, clock);
        await StartAndWaitFirstLoadAsync(snapshot);
        var retry = snapshot.NextRefreshCompleted;

        // Act
        clock.Advance(TenantLimitSnapshot.RefreshInterval - TimeSpan.FromSeconds(1));
        var callsBeforeInterval = reader.CallCount;
        clock.Advance(TimeSpan.FromSeconds(1));
        await retry.WaitAsync(WaitLimit);

        // Assert
        Assert.Equal((1, 2), (callsBeforeInterval, reader.CallCount));
        Assert.Equal(300m, snapshot.Resolve(TenantA, TenantLimitCatalog.SandboxTimeoutSeconds).Value);
    }

    /// <summary>停止は保留中の再読込をキャンセルして終わり、そのキャンセルを再読込の失敗として記録しない。停止後は時計が進んでも読み直さない。</summary>
    [Fact]
    public async Task StopAsync_WhileRefreshPending_CancelsWithoutLoggingFailure()
    {
        // Arrange
        var reader = new StubReader();
        reader.EnqueueUntilCanceled();
        var logger = new WarningCountingLogger();
        var clock = new ManualClock();
        using var snapshot = new TenantLimitSnapshot(Deployment, reader, clock, logger);
        await snapshot.StartAsync(CancellationToken.None);
        await reader.FirstCallStarted.WaitAsync(WaitLimit);

        // Act
        await snapshot.StopAsync(CancellationToken.None).WaitAsync(WaitLimit);
        clock.Advance(TenantLimitSnapshot.RefreshInterval);
        var resolution = snapshot.Resolve(TenantA, TenantLimitCatalog.SandboxTimeoutSeconds);

        // Assert
        Assert.True(snapshot.ExecuteTask is { IsCompletedSuccessfully: true });
        Assert.Equal(0, logger.WarningCount);
        Assert.Equal(1, reader.CallCount);
        Assert.Equal(60m, resolution.Value);
    }

    /// <summary>間隔の待ちの途中で停止すると、待ちを打ち切ってループが終わる。</summary>
    [Fact]
    public async Task StopAsync_WhileWaitingInterval_EndsLoop()
    {
        // Arrange
        var reader = new StubReader();
        reader.Enqueue([]);
        using var snapshot = CreateSnapshot(reader, new ManualClock());
        await StartAndWaitFirstLoadAsync(snapshot);

        // Act
        await snapshot.StopAsync(CancellationToken.None).WaitAsync(WaitLimit);

        // Assert
        Assert.True(snapshot.ExecuteTask is { IsCompletedSuccessfully: true });
        Assert.Equal(1, reader.CallCount);
    }

    /// <summary>ホストが停止より先に破棄しても、停止は例外を出さずに終わる。</summary>
    [Fact]
    public async Task StopAsync_AfterDispose_CompletesWithoutThrowing()
    {
        // Arrange
        var reader = new StubReader();
        reader.EnqueueUntilCanceled();
        var snapshot = CreateSnapshot(reader, new ManualClock());
        await snapshot.StartAsync(CancellationToken.None);
        await reader.FirstCallStarted.WaitAsync(WaitLimit);
        snapshot.Dispose();

        // Act
        var exception = await Record.ExceptionAsync(() => snapshot.StopAsync(CancellationToken.None).WaitAsync(WaitLimit));

        // Assert
        Assert.Null(exception);
        Assert.True(snapshot.ExecuteTask is { IsCompletedSuccessfully: true });
    }

    /// <summary>本番の読み取りは、スコープごとの <c>IPlatformDataAccess</c> を通して全テナントの上書きを読む。</summary>
    [Fact]
    public async Task PlatformReader_ListAsync_ReadsAllTenantsThroughScopedPlatformDataAccess()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        await using (var write = database.Factory.CreateDbContext())
        {
            write.TenantLimitOverrides.Add(new TenantLimitOverrideRow
            {
                TenantId = TestTenantIds.DefaultTenantId,
                LimitKey = "sandbox.cpu",
                ValueNumeric = 1.5m,
                UpdatedAt = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc),
            });
            await write.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        services.AddScoped<IPlatformDataAccess>(_ => new PlatformDataAccess(database.Factory, new DefaultIdGenerator()));
        await using var provider = services.BuildServiceProvider();
        var reader = new PlatformTenantLimitOverrideReader(provider.GetRequiredService<IServiceScopeFactory>());

        // Act
        var overrides = await reader.ListAsync(CancellationToken.None);

        // Assert
        Assert.Equal([new TenantLimitOverride(TestTenantIds.DefaultTenantId, "sandbox.cpu", 1.5m)], overrides);
    }

    private static TenantLimitSnapshot CreateSnapshot(StubReader reader, ManualClock clock) =>
        new(Deployment, reader, clock, NullLogger<TenantLimitSnapshot>.Instance);

    /// <summary>ループを始め、初回の読込が終わって次の待ちが始まるまで待つ。</summary>
    private static async Task StartAndWaitFirstLoadAsync(TenantLimitSnapshot snapshot)
    {
        var firstLoad = snapshot.NextRefreshCompleted;
        await snapshot.StartAsync(CancellationToken.None);
        await firstLoad.WaitAsync(WaitLimit);
    }

    /// <summary>Warning 以上の記録を数えるロガー。</summary>
    private sealed class WarningCountingLogger : ILogger<TenantLimitSnapshot>
    {
        private int _warningCount;

        public int WarningCount => Volatile.Read(ref _warningCount);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                Interlocked.Increment(ref _warningCount);
        }
    }

    /// <summary>呼ばれた順に、用意した結果（成功・失敗・保留）を返す読み取り。</summary>
    private sealed class StubReader : ITenantLimitOverrideReader
    {
        private readonly Queue<Func<CancellationToken, Task<IReadOnlyList<TenantLimitOverride>>>> _results = new();
        private readonly TaskCompletionSource _firstCallStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

        /// <summary>最初の読み取りが呼ばれたら完了する。</summary>
        public Task FirstCallStarted => _firstCallStarted.Task;

        public void Enqueue(IReadOnlyList<TenantLimitOverride> rows) => _results.Enqueue(_ => Task.FromResult(rows));

        public void EnqueueFailure(Exception exception) =>
            _results.Enqueue(_ => Task.FromException<IReadOnlyList<TenantLimitOverride>>(exception));

        public void EnqueueUntilCanceled() =>
            _results.Enqueue(async cancellationToken =>
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return [];
            });

        public TaskCompletionSource<IReadOnlyList<TenantLimitOverride>> EnqueuePending()
        {
            var pending = new TaskCompletionSource<IReadOnlyList<TenantLimitOverride>>(TaskCreationOptions.RunContinuationsAsynchronously);
            _results.Enqueue(_ => pending.Task);
            return pending;
        }

        public Task<IReadOnlyList<TenantLimitOverride>> ListAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            Func<CancellationToken, Task<IReadOnlyList<TenantLimitOverride>>> next;
            lock (_results)
                next = _results.Dequeue();
            _firstCallStarted.TrySetResult();
            return next(cancellationToken);
        }
    }

    /// <summary>テストが進める時計。タイマーは時計を進めたときにだけ発火する（<see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)"/> の待ちに使う）。</summary>
    private sealed class ManualClock : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
                return _now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        /// <summary>時計を進め、期限の来たタイマーを発火する。</summary>
        public void Advance(TimeSpan duration)
        {
            ManualTimer[] due;
            lock (_lock)
            {
                _now += duration;
                due = [.. _timers.Where(timer => timer.DueAt <= _now)];
                _timers.RemoveAll(timer => timer.DueAt <= _now);
            }

            foreach (var timer in due)
                timer.Fire();
        }

        private void Schedule(ManualTimer timer, TimeSpan dueTime)
        {
            lock (_lock)
            {
                _timers.Remove(timer);
                if (dueTime == Timeout.InfiniteTimeSpan)
                    return;

                timer.DueAt = _now + dueTime;
                _timers.Add(timer);
            }
        }

        private void Unschedule(ManualTimer timer)
        {
            lock (_lock)
                _timers.Remove(timer);
        }

        /// <summary>1 回だけ発火するタイマー（周期は使わない）。</summary>
        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset DueAt { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                clock.Schedule(this, dueTime);
                return true;
            }

            public void Fire() => callback(state);

            public void Dispose() => clock.Unschedule(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
