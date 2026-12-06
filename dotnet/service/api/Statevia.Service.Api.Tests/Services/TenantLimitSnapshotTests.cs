using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Infrastructure.Persistence;
using Statevia.Runtime.Services;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>
/// テナント上限のスナップショットが、評価を DB で待たせず、再読込を 1 本にまとめ、失敗しても直前の上書きを使い続けることを確かめる（要件 5）。
/// </summary>
public sealed class TenantLimitSnapshotTests
{
    private static readonly Guid TenantA = Guid.Parse("01800000-0000-7000-8000-00000000000a");
    private static readonly Guid TenantB = Guid.Parse("01800000-0000-7000-8000-00000000000b");

    private static readonly TenantLimitDeployment Deployment =
        TenantLimitDeployment.Create(null, null, null, 60, new TenantLimitCeilingOptions());

    /// <summary>期限内の評価は再読込を起こさず、DB を 1 回しか読まない。</summary>
    [Fact]
    public async Task Resolve_WithinRefreshInterval_DoesNotReadAgain()
    {
        // Arrange
        var reader = new StubReader();
        reader.Enqueue([new(TenantA, "sandbox.timeoutSeconds", 120m)]);
        var clock = new ManualClock();
        using var snapshot = CreateSnapshot(reader, clock);
        await snapshot.StartAsync(CancellationToken.None);
        await snapshot.RefreshTask;

        // Act
        clock.Advance(TimeSpan.FromSeconds(9));
        var resolutions = Enumerable.Range(0, 5)
            .Select(_ => snapshot.Resolve(TenantA, TenantLimitCatalog.SandboxTimeoutSeconds))
            .ToArray();

        // Assert
        Assert.All(resolutions, resolution => Assert.Equal(120m, resolution.Value));
        Assert.Equal(1, reader.CallCount);
    }

    /// <summary>上書きは対象のテナントだけに効き、行の無いテナントはデプロイ既定になる。</summary>
    [Fact]
    public async Task Resolve_AfterLoad_AppliesOverrideOnlyToItsTenant()
    {
        // Arrange
        var reader = new StubReader();
        reader.Enqueue([new(TenantA, "sandbox.timeoutSeconds", 120m)]);
        using var snapshot = CreateSnapshot(reader, new ManualClock());
        await snapshot.StartAsync(CancellationToken.None);
        await snapshot.RefreshTask;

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
        await snapshot.StartAsync(CancellationToken.None);

        // Act
        var resolution = snapshot.Resolve(TenantA, TenantLimitCatalog.SandboxTimeoutSeconds);

        // Assert
        Assert.Equal((60m, TenantLimitValueSource.DeploymentDefault), (resolution.Value, resolution.Source));
        pending.SetResult([]);
        await snapshot.RefreshTask;
    }

    /// <summary>期限切れを同時に見た評価が何本あっても、再読込は 1 本にまとまり、評価は現在の値で返る。</summary>
    [Fact]
    public async Task Resolve_WhenManyEvaluationsSeeExpiry_StartsSingleRefreshAndReturnsCurrentValue()
    {
        // Arrange
        var reader = new StubReader();
        reader.Enqueue([new(TenantA, "sandbox.timeoutSeconds", 120m)]);
        var pending = reader.EnqueuePending();
        var clock = new ManualClock();
        using var snapshot = CreateSnapshot(reader, clock);
        await snapshot.StartAsync(CancellationToken.None);
        await snapshot.RefreshTask;
        clock.Advance(TenantLimitSnapshot.RefreshInterval);

        // Act
        var resolutions = await Task.WhenAll(Enumerable.Range(0, 32)
            .Select(_ => Task.Run(() => snapshot.Resolve(TenantA, TenantLimitCatalog.SandboxTimeoutSeconds))));

        // Assert
        Assert.All(resolutions, resolution => Assert.Equal(120m, resolution.Value));
        pending.SetResult([new(TenantA, "sandbox.timeoutSeconds", 300m)]);
        await snapshot.RefreshTask;
        Assert.Equal(2, reader.CallCount);
        Assert.Equal(300m, snapshot.Resolve(TenantA, TenantLimitCatalog.SandboxTimeoutSeconds).Value);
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
        await snapshot.StartAsync(CancellationToken.None);
        await snapshot.RefreshTask;
        clock.Advance(TenantLimitSnapshot.RefreshInterval);
        snapshot.Resolve(TenantA, TenantLimitCatalog.SandboxTimeoutSeconds);
        await snapshot.RefreshTask;

        // Act
        var resolution = snapshot.Resolve(TenantA, TenantLimitCatalog.SandboxTimeoutSeconds);

        // Assert
        Assert.Equal(2, reader.CallCount);
        Assert.Equal((120m, TenantLimitValueSource.Override), (resolution.Value, resolution.Source));
    }

    /// <summary>再読込が失敗したあとも、次の期限までは読みに行かない。</summary>
    [Fact]
    public async Task Resolve_AfterRefreshFails_WaitsIntervalBeforeNextRead()
    {
        // Arrange
        var reader = new StubReader();
        reader.EnqueueFailure(new InvalidOperationException("database unavailable"));
        var clock = new ManualClock();
        using var snapshot = CreateSnapshot(reader, clock);
        await snapshot.StartAsync(CancellationToken.None);
        await snapshot.RefreshTask;

        // Act
        clock.Advance(TimeSpan.FromSeconds(5));
        var resolution = snapshot.Resolve(TenantA, TenantLimitCatalog.SandboxTimeoutSeconds);

        // Assert
        Assert.Equal(1, reader.CallCount);
        Assert.Equal(60m, resolution.Value);
    }

    /// <summary>停止は保留中の再読込をキャンセルして終わり、そのキャンセルを再読込の失敗として記録しない。停止後の評価は再読込を起こさない。</summary>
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

        // Act
        await snapshot.StopAsync(CancellationToken.None);
        clock.Advance(TenantLimitSnapshot.RefreshInterval);
        var resolution = snapshot.Resolve(TenantA, TenantLimitCatalog.SandboxTimeoutSeconds);

        // Assert
        Assert.True(snapshot.RefreshTask.IsCompletedSuccessfully);
        Assert.Equal(0, logger.WarningCount);
        Assert.Equal(1, reader.CallCount);
        Assert.Equal(60m, resolution.Value);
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
        snapshot.Dispose();

        // Act
        var exception = await Record.ExceptionAsync(() => snapshot.StopAsync(CancellationToken.None));

        // Assert
        Assert.Null(exception);
        Assert.True(snapshot.RefreshTask.IsCompletedSuccessfully);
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
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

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
            lock (_results)
                return _results.Dequeue()(cancellationToken);
        }
    }

    /// <summary>テストが進める時計。</summary>
    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

        public void Advance(TimeSpan duration) => _now += duration;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
