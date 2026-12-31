using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Statevia.Runtime.Services;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>期限切れの冪等キーの記録を消す定期処理の、回し方の単体テスト。</summary>
/// <remarks>実際の削除（期限切れだけが消えること、同時実行）は PostgreSQL のシナリオテストで確かめる。</remarks>
public sealed class CommandDedupPurgeHostedServiceTests
{
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    /// <summary>上限いっぱい消したときは待たずに続け、上限を下回ったら次の周期まで待つ。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenBatchFull_ContinuesUntilBatchIsPartial()
    {
        // Arrange
        var repository = new ScriptedDedupRepository(
            static () => CommandDedupPurgeHostedService.BatchLimit,
            static () => CommandDedupPurgeHostedService.BatchLimit,
            static () => 1);
        using var db = new SqliteTestDatabase();
        await using var provider = BuildProvider(db, repository);
        using var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(CancellationToken.None);
        await repository.ScriptFinished.WaitAsync(SignalTimeout);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        await sut.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(3, repository.Limits.Count);
        Assert.All(repository.Limits, static limit => Assert.Equal(CommandDedupPurgeHostedService.BatchLimit, limit));
    }

    /// <summary>削除が失敗しても定期処理は止まらず、すぐにはやり直さずに次の周期を待つ。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenDeleteThrows_KeepsRunningAndWaitsForNextPoll()
    {
        // Arrange
        var repository = new ScriptedDedupRepository(static () => throw new InvalidOperationException("delete failed"));
        using var db = new SqliteTestDatabase();
        await using var provider = BuildProvider(db, repository);
        using var sut = CreateSut(provider);

        // Act
        await sut.StartAsync(CancellationToken.None);
        await repository.ScriptFinished.WaitAsync(SignalTimeout);
        await Task.Delay(TimeSpan.FromMilliseconds(100));

        // Assert
        Assert.False(sut.ExecuteTask!.IsCompleted);
        Assert.Single(repository.Limits);
        await sut.StopAsync(CancellationToken.None);
    }

    private static ServiceProvider BuildProvider(SqliteTestDatabase db, ICommandDedupRepository repository)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ICoreTransactionExecutor>(
            new TestCoreTransactionExecutor(new TestCoreUnitOfWorkFactory(db.Factory)));
        services.AddSingleton(repository);
        return services.BuildServiceProvider();
    }

    private static CommandDedupPurgeHostedService CreateSut(ServiceProvider provider) =>
        new(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<CommandDedupPurgeHostedService>.Instance);

    /// <summary>削除の結果を順に返す <see cref="ICommandDedupRepository"/>。台本を使い切った後は 0 件を返す。</summary>
    private sealed class ScriptedDedupRepository(params Func<int>[] results) : ICommandDedupRepository
    {
        private readonly TaskCompletionSource _scriptFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ScriptFinished => _scriptFinished.Task;

        public List<int> Limits { get; } = [];

        public Task<int> DeleteExpiredAsync(ICoreUnitOfWork uow, DateTime utcNow, int limit, CancellationToken ct)
        {
            Limits.Add(limit);
            if (Limits.Count == results.Length)
                _scriptFinished.SetResult();
            return Task.FromResult(Limits.Count <= results.Length ? results[Limits.Count - 1]() : 0);
        }

        public Task<CommandDedupRow?> FindValidAsync(
            ICoreUnitOfWork uow, string dedupKey, DateTime utcNow, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<CommandDedupRow?> FindValidConflictingRequestHashAsync(
            ICoreUnitOfWork uow,
            string tenantKey,
            string endpoint,
            string idempotencyKey,
            string requestHash,
            DateTime utcNow,
            CancellationToken ct) => throw new NotSupportedException();

        public Task SaveAsync(ICoreUnitOfWork uow, CommandDedupRow row, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
