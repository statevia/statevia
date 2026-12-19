using System.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Statevia.Core.Application.Configuration;
using Statevia.Service.Api.Hosting;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Persistence;

/// <summary>ExecutionMutationPersistence の単体テスト。</summary>
public sealed class ExecutionMutationPersistenceTests
{
    private static readonly IOptions<EventDeliveryRetryOptions> RetryOptions = Options.Create(
        new EventDeliveryRetryOptions
        {
            MaxAttempts = 3,
            BaseDelayMs = 0,
            MaxDelayMs = 1,
            Jitter = false,
            MaxTotalBackoffMs = 10_000,
            SerializablePersistenceMaxAttempts = 3
        });

    /// <summary>成功時は apply → SaveChanges → Commit で完了する。</summary>
    [Fact]
    public async Task ExecuteSerializableWithRetryAsync_WhenApplySucceeds_CommitsOnce()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var dedup = new RecordingEventDeliveryDedup();
        var sut = CreateSut(sqlite, dedup);
        var applyCalls = 0;

        // Act
        await sut.ExecuteSerializableWithRetryAsync(
            TestTenantIds.T1TenantId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            (_, _) =>
            {
                applyCalls++;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        // Assert
        Assert.Equal(1, applyCalls);
        Assert.Equal(0, dedup.FailedStatusUpdates);
    }

    /// <summary>再試行可能な Serializable 競合は maxAttempts まで再実行する。</summary>
    [Fact]
    public async Task ExecuteSerializableWithRetryAsync_WhenSerializableConflictRetriesExhausted_MarksFailedAndThrows()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var dedup = new RecordingEventDeliveryDedup();
        var sut = CreateSut(sqlite, dedup);
        var applyCalls = 0;

        // Act
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() =>
            sut.ExecuteSerializableWithRetryAsync(
                TestTenantIds.T1TenantId,
                Guid.NewGuid(),
                Guid.NewGuid(),
                (_, _) =>
                {
                    applyCalls++;
                    var pg = new PostgresException(
                        messageText: "could not serialize access",
                        severity: "ERROR",
                        invariantSeverity: "ERROR",
                        sqlState: "40001");
                    throw new DbUpdateException("serialize conflict", pg);
                },
                CancellationToken.None));

        // Assert
        Assert.Equal(3, applyCalls);
        Assert.IsType<PostgresException>(ex.InnerException);
        Assert.True(dedup.FailedStatusUpdates >= 1);
    }

    /// <summary>
    /// コミットの直列化失敗は DbUpdateException に包まれずに PostgresException のまま届く。
    /// それも再試行し、2 回目で成功すれば Failed を付けずに完了する。
    /// </summary>
    [Fact]
    public async Task ExecuteSerializableWithRetryAsync_WhenBarePostgresSerializationFailure_RetriesAndSucceeds()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var dedup = new RecordingEventDeliveryDedup();
        var sut = CreateSut(sqlite, dedup);
        var applyCalls = 0;

        // Act
        await sut.ExecuteSerializableWithRetryAsync(
            TestTenantIds.T1TenantId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            (_, _) =>
            {
                applyCalls++;
                if (applyCalls == 1)
                    throw CreatePostgresException("40001");

                return Task.CompletedTask;
            },
            CancellationToken.None);

        // Assert
        Assert.Equal(2, applyCalls);
        Assert.Equal(0, dedup.FailedStatusUpdates);
    }

    /// <summary>
    /// 包まれていない直列化失敗・デッドロックが上限まで続くと、PostgresException のまま投げ、配送の記録に Failed を付ける。
    /// </summary>
    /// <param name="sqlState">競合の SQLSTATE。</param>
    [Theory]
    [InlineData("40001")]
    [InlineData("40P01")]
    public async Task ExecuteSerializableWithRetryAsync_WhenBarePostgresConflictRetriesExhausted_MarksFailedAndThrows(string sqlState)
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var dedup = new RecordingEventDeliveryDedup();
        var sut = CreateSut(sqlite, dedup);
        var applyCalls = 0;

        // Act
        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            sut.ExecuteSerializableWithRetryAsync(
                TestTenantIds.T1TenantId,
                Guid.NewGuid(),
                Guid.NewGuid(),
                (_, _) =>
                {
                    applyCalls++;
                    throw CreatePostgresException(sqlState);
                },
                CancellationToken.None));

        // Assert
        Assert.Equal(3, applyCalls);
        Assert.Equal(sqlState, ex.SqlState);
        Assert.True(dedup.FailedStatusUpdates >= 1);
    }

    /// <summary>競合ではない PostgresException は再試行せず、そのまま投げる。</summary>
    [Fact]
    public async Task ExecuteSerializableWithRetryAsync_WhenBarePostgresNonConflictFailure_DoesNotRetry()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var dedup = new RecordingEventDeliveryDedup();
        var sut = CreateSut(sqlite, dedup);
        var applyCalls = 0;

        // Act
        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            sut.ExecuteSerializableWithRetryAsync(
                TestTenantIds.T1TenantId,
                Guid.NewGuid(),
                Guid.NewGuid(),
                (_, _) =>
                {
                    applyCalls++;
                    throw CreatePostgresException("23503");
                },
                CancellationToken.None));

        // Assert
        Assert.Equal(1, applyCalls);
        Assert.Equal("23503", ex.SqlState);
    }

    /// <summary>タイムアウト系は再試行せず Failed を付けて再throw する。</summary>
    [Fact]
    public async Task ExecuteSerializableWithRetryAsync_WhenOperationCanceled_MarksFailedAndRethrows()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var dedup = new RecordingEventDeliveryDedup();
        var sut = CreateSut(sqlite, dedup);

        // Act
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.ExecuteSerializableWithRetryAsync(
                TestTenantIds.T1TenantId,
                Guid.NewGuid(),
                Guid.NewGuid(),
                (_, _) => throw new OperationCanceledException("cancelled in apply"),
                CancellationToken.None));

        // Assert
        Assert.True(dedup.FailedStatusUpdates >= 1);
    }

    /// <summary>呼び出し元のトークンが取り消されて記録を終えるときも、配送を FAILED にする（発火済みのトークンで補助の更新を書かない。要件2.5）。</summary>
    [Fact]
    public async Task ExecuteSerializableWithRetryAsync_WhenCallerTokenCancelled_MarksFailedAndRethrows()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        using var cts = new CancellationTokenSource();
        var dedup = new RecordingEventDeliveryDedup();
        var sut = CreateSut(sqlite, dedup);

        // Act
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.ExecuteSerializableWithRetryAsync(
                TestTenantIds.T1TenantId,
                Guid.NewGuid(),
                Guid.NewGuid(),
                async (_, token) =>
                {
                    await cts.CancelAsync();
                    token.ThrowIfCancellationRequested();
                },
                cts.Token));

        // Assert
        Assert.Equal(1, dedup.FailedStatusUpdates);
    }

    /// <summary>試行を始める前（トランザクションの開始）に取り消されていても、配送を RECEIVED のまま残さず FAILED にする（要件2.5）。</summary>
    [Fact]
    public async Task ExecuteSerializableWithRetryAsync_WhenCancelledBeforeTransactionBegins_MarksFailedAndRethrows()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var dedup = new RecordingEventDeliveryDedup();
        var sut = CreateSut(sqlite, dedup);

        // Act
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.ExecuteSerializableWithRetryAsync(
                TestTenantIds.T1TenantId,
                Guid.NewGuid(),
                Guid.NewGuid(),
                (_, _) => Task.CompletedTask,
                cts.Token));

        // Assert
        Assert.Equal(1, dedup.FailedStatusUpdates);
    }

    /// <summary>
    /// 直列化の衝突と呼び出し元の取り消しが重なっても、ロールバックを取り消し済みのトークンで待たず、配送を FAILED にする（要件2.5）。
    /// </summary>
    [Fact]
    public async Task ExecuteSerializableWithRetryAsync_WhenConflictAfterCallerCancelled_MarksFailedAndRethrows()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        using var cts = new CancellationTokenSource();
        var dedup = new RecordingEventDeliveryDedup();
        var sut = CreateSut(sqlite, dedup);

        // Act
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.ExecuteSerializableWithRetryAsync(
                TestTenantIds.T1TenantId,
                Guid.NewGuid(),
                Guid.NewGuid(),
                async (_, _) =>
                {
                    await cts.CancelAsync();
                    throw CreatePostgresException("40001");
                },
                cts.Token));

        // Assert
        Assert.Equal(1, dedup.FailedStatusUpdates);
    }

    /// <summary>直列化の再試行の待ちの間に取り消されても、配送を RECEIVED のまま残さず FAILED にする（要件2.5）。</summary>
    [Fact]
    public async Task ExecuteSerializableWithRetryAsync_WhenCancelledDuringRetryDelay_MarksFailedAndRethrows()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        using var cts = new CancellationTokenSource();
        var dedup = new RecordingEventDeliveryDedup();
        var sut = CreateSut(
            sqlite,
            dedup,
            Options.Create(new EventDeliveryRetryOptions
            {
                BaseDelayMs = 10_000,
                MaxDelayMs = 10_000,
                Jitter = false,
                MaxTotalBackoffMs = 60_000,
                SerializablePersistenceMaxAttempts = 3
            }));

        // Act
        var run = sut.ExecuteSerializableWithRetryAsync(
            TestTenantIds.T1TenantId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            (_, _) => throw CreatePostgresException("40001"),
            cts.Token);
        await Task.Delay(100);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        // Assert
        Assert.Equal(1, dedup.FailedStatusUpdates);
    }

    /// <summary>作業単位を作る段階で取り消されても、配送を RECEIVED のまま残さず FAILED にして取り消しを投げ直す（要件2.5）。</summary>
    [Fact]
    public async Task ExecuteSerializableWithRetryAsync_WhenUnitOfWorkCreationCancelled_MarksFailedAndRethrows()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var dedup = new RecordingEventDeliveryDedup();
        var factory = new ControlledUnitOfWorkFactory(new TestCoreUnitOfWorkFactory(sqlite.Factory))
        {
            ThrowWhenCancelled = true
        };
        var sut = CreateSut(factory, dedup);
        var applyCalls = 0;

        // Act
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.ExecuteSerializableWithRetryAsync(
                TestTenantIds.T1TenantId,
                Guid.NewGuid(),
                Guid.NewGuid(),
                (_, _) =>
                {
                    applyCalls++;
                    return Task.CompletedTask;
                },
                cts.Token));

        // Assert
        Assert.Equal(0, applyCalls);
        Assert.Equal(1, dedup.FailedStatusUpdates);
    }

    /// <summary>ロールバックが上限で打ち切られても、その取り消しを握り、元の取り消しを投げて配送を FAILED にする。</summary>
    [Fact]
    public async Task ExecuteSerializableWithRetryAsync_WhenRollbackCancelled_MarksFailedAndRethrowsOriginal()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var dedup = new RecordingEventDeliveryDedup();
        var factory = new ControlledUnitOfWorkFactory(new TestCoreUnitOfWorkFactory(sqlite.Factory))
        {
            RollbackException = new OperationCanceledException("rollback timed out")
        };
        var sut = CreateSut(factory, dedup);
        var original = new OperationCanceledException("apply cancelled");

        // Act
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.ExecuteSerializableWithRetryAsync(
                TestTenantIds.T1TenantId,
                Guid.NewGuid(),
                Guid.NewGuid(),
                (_, _) => throw original,
                CancellationToken.None));

        // Assert
        Assert.Same(original, thrown);
        Assert.Equal(1, factory.RollbackCalls);
        Assert.Equal(1, dedup.FailedStatusUpdates);
    }

    /// <summary>
    /// 直列化の衝突で再試行の待ちを入れた後、待ちの合計が上限に達したら、それ以上待たずに配送を FAILED にして打ち切る。
    /// </summary>
    [Fact]
    public async Task ExecuteSerializableWithRetryAsync_WhenBackoffBudgetExhausted_MarksFailedAndThrows()
    {
        // Arrange
        using var sqlite = new SqliteTestDatabase();
        var dedup = new RecordingEventDeliveryDedup();
        var sut = CreateSut(
            sqlite,
            dedup,
            Options.Create(new EventDeliveryRetryOptions
            {
                BaseDelayMs = 1,
                MaxDelayMs = 1,
                Jitter = false,
                MaxTotalBackoffMs = 1,
                SerializablePersistenceMaxAttempts = 3
            }));
        var applyCalls = 0;

        // Act
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.ExecuteSerializableWithRetryAsync(
                TestTenantIds.T1TenantId,
                Guid.NewGuid(),
                Guid.NewGuid(),
                (_, _) =>
                {
                    applyCalls++;
                    throw CreatePostgresException("40001");
                },
                CancellationToken.None));

        // Assert
        Assert.Equal(2, applyCalls);
        Assert.IsType<PostgresException>(thrown.InnerException);
        Assert.Equal(1, dedup.FailedStatusUpdates);
    }

    private static PostgresException CreatePostgresException(string sqlState) =>
        new(
            messageText: "postgres failure",
            severity: "ERROR",
            invariantSeverity: "ERROR",
            sqlState: sqlState);

    private static ExecutionMutationPersistence CreateSut(
        SqliteTestDatabase sqlite,
        IEventDeliveryDedupRepository dedup,
        IOptions<EventDeliveryRetryOptions>? retryOptions = null) =>
        CreateSut(new TestCoreUnitOfWorkFactory(sqlite.Factory), dedup, retryOptions);

    private static ExecutionMutationPersistence CreateSut(
        ICoreUnitOfWorkFactory unitOfWorkFactory,
        IEventDeliveryDedupRepository dedup,
        IOptions<EventDeliveryRetryOptions>? retryOptions = null)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items[RequestLogContext.TraceIdItemKey] = "trace-mutation";
        return new ExecutionMutationPersistence(
            unitOfWorkFactory,
            dedup,
            retryOptions ?? RetryOptions,
            new HttpContextAccessor { HttpContext = httpContext },
            NullLogger<ExecutionMutationPersistence>.Instance);
    }

    /// <summary>作業単位の作成とロールバックで、取り消しや例外を起こせる factory。</summary>
    /// <param name="inner">実際の作業単位を作る factory。</param>
    private sealed class ControlledUnitOfWorkFactory(ICoreUnitOfWorkFactory inner) : ICoreUnitOfWorkFactory
    {
        /// <summary>取り消し済みのトークンで作業単位を作ろうとしたら、取り消しを投げる。</summary>
        public bool ThrowWhenCancelled { get; init; }

        /// <summary>ロールバックで投げる例外。null なら実際にロールバックする。</summary>
        public Exception? RollbackException { get; init; }

        /// <summary>ロールバックが呼ばれた回数。</summary>
        public int RollbackCalls { get; private set; }

        public async Task<ICoreUnitOfWork> CreateAsync(CancellationToken cancellationToken = default)
        {
            if (ThrowWhenCancelled)
                cancellationToken.ThrowIfCancellationRequested();

            var unitOfWork = await inner.CreateAsync(cancellationToken).ConfigureAwait(false);
            return new ControlledUnitOfWork(unitOfWork, this);
        }

        private sealed class ControlledUnitOfWork(ICoreUnitOfWork inner, ControlledUnitOfWorkFactory owner) : ICoreUnitOfWork
        {
            public ICoreDatabase Db => inner.Db;

            public Task BeginTransactionAsync(IsolationLevel level, CancellationToken cancellationToken) =>
                inner.BeginTransactionAsync(level, cancellationToken);

            public Task<int> SaveChangesAsync(CancellationToken cancellationToken) =>
                inner.SaveChangesAsync(cancellationToken);

            public Task CommitAsync(CancellationToken cancellationToken) => inner.CommitAsync(cancellationToken);

            public Task RollbackAsync(CancellationToken cancellationToken)
            {
                owner.RollbackCalls++;
                return owner.RollbackException is { } exception
                    ? Task.FromException(exception)
                    : inner.RollbackAsync(cancellationToken);
            }

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    private sealed class RecordingEventDeliveryDedup : IEventDeliveryDedupRepository
    {
        public int FailedStatusUpdates { get; private set; }

        public Task AddReceivedAsync(
            ICoreUnitOfWork uow,
            EventDeliveryDedupRow row,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<EventDeliveryDedupRow?> FindAsync(
            ICoreUnitOfWork uow,
            Guid tenantId,
            Guid executionId,
            Guid clientEventId,
            CancellationToken cancellationToken) =>
            Task.FromResult<EventDeliveryDedupRow?>(null);

        public Task<bool> TryUpdateStatusAsync(
            ICoreUnitOfWork uow,
            Guid tenantId,
            Guid executionId,
            Guid clientEventId,
            EventDeliveryDedupStatusUpdate update,
            CancellationToken cancellationToken)
        {
            _ = uow;
            if (update.Status == EventDeliveryDedupStatuses.Failed)
                FailedStatusUpdates++;
            return Task.FromResult(true);
        }
    }
}
