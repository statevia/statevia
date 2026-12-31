using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>期限切れの冪等キーの記録（<c>command_dedup</c>）の小分けの削除を PostgreSQL で確かめるシナリオ。</summary>
/// <remarks>
/// <para>削除の SQL は <c>FOR UPDATE SKIP LOCKED</c> を使うので、SQLite ではなく PostgreSQL で確かめる。</para>
/// <para>ほかのシナリオの記録は有効（24 時間）なので、削除の対象はこのクラスが足した期限切れの記録だけになる。各テストは最初に、前のテストが残した記録を消す。</para>
/// </remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class CommandDedupPurgeScenarioTests : ScenarioTestBase
{
    private const string KeyPrefix = "purge-scenario|";

    /// <summary>テストクラスを初期化する。</summary>
    /// <param name="fixture">PostgreSQL コンテナフィクスチャ。</param>
    /// <param name="output">xUnit テスト出力ヘルパー。</param>
    public CommandDedupPurgeScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }

    /// <summary>期限ちょうどと期限切れの記録だけが消え、有効な記録は残る。</summary>
    [SkippableFact]
    public async Task DeleteExpired_DeletesOnlyExpiredRecords()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var now = UtcNowInMicroseconds();
        await ResetAsync(
            NewRow("expired", now.AddHours(-1)),
            NewRow("just-expired", now),
            NewRow("valid", now.AddMilliseconds(1)),
            NewRow("fresh", now.AddHours(24)));

        // Act
        var deleted = await DeleteExpiredAsync(now, limit: 100);

        // Assert
        Assert.Equal(2, deleted);
        Assert.Equal(["fresh", "valid"], await ReadNamesAsync());
    }

    /// <summary>1 回に消すのは上限の件数までで、期限の古い記録から消す。</summary>
    [SkippableFact]
    public async Task DeleteExpired_WhenMoreThanLimit_DeletesOldestUpToLimit()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var now = UtcNowInMicroseconds();
        await ResetAsync(
            NewRow("newest", now.AddHours(-1)),
            NewRow("oldest", now.AddHours(-3)),
            NewRow("middle", now.AddHours(-2)));

        // Act
        var deleted = await DeleteExpiredAsync(now, limit: 2);

        // Assert
        Assert.Equal(2, deleted);
        Assert.Equal(["newest"], await ReadNamesAsync());
    }

    /// <summary>ほかのプロセスが削除中（未コミット）の記録は、待たずに飛ばして残りを消す。</summary>
    [SkippableFact]
    public async Task DeleteExpired_WhenOtherTransactionHoldsRecords_SkipsThemWithoutWaiting()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var now = UtcNowInMicroseconds();
        await ResetAsync(
            NewRow("a", now.AddHours(-4)),
            NewRow("b", now.AddHours(-3)),
            NewRow("c", now.AddHours(-2)),
            NewRow("valid", now.AddHours(1)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Act
        var (first, second) = await ExecuteAsync(async (outer, repository, ct) =>
        {
            var firstCount = await repository.DeleteExpiredAsync(outer, now, 2, ct);
            var secondCount = await DeleteExpiredAsync(now, limit: 100, ct);
            return (firstCount, secondCount);
        }, timeout.Token);

        // Assert
        Assert.Equal(2, first);
        Assert.Equal(1, second);
        Assert.Equal(["valid"], await ReadNamesAsync());
    }

    /// <summary>複数のプロセスが並んで消しても、デッドロックせず、同じ記録を二重に数えず、有効な記録は残る。</summary>
    [SkippableFact]
    public async Task DeleteExpired_WhenRunConcurrently_DeletesEachExpiredRecordOnce()
    {
        // Arrange
        SkipIfDockerUnavailable();
        const int expiredCount = 500;
        const int batchLimit = 20;
        var now = UtcNowInMicroseconds();
        await ResetAsync(
        [
            .. Enumerable.Range(1, expiredCount).Select(index => NewRow($"expired-{index}", now.AddSeconds(-index))),
            NewRow("valid", now.AddHours(1))
        ]);

        // Act
        var counts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => DrainAsync(now, batchLimit)));

        // Assert
        Assert.Equal(expiredCount, counts.Sum());
        Assert.Equal(["valid"], await ReadNamesAsync());
    }

    /// <summary>期限切れのキーの使い直しと削除が重なっても、新しい記録は残る。</summary>
    [SkippableFact]
    public async Task DeleteExpired_WhenSameKeyIsBeingReused_KeepsNewRecord()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var now = UtcNowInMicroseconds();
        await ResetAsync(NewRow("reused", now.AddHours(-1)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Act
        var deletedWhileReusing = await ExecuteAsync(async (outer, repository, ct) =>
        {
            await repository.SaveAsync(outer, NewRow("reused", now.AddHours(24)), ct);
            return await DeleteExpiredAsync(now, limit: 100, ct);
        }, timeout.Token);
        var deletedAfterReuse = await DeleteExpiredAsync(now, limit: 100);

        // Assert
        Assert.Equal(0, deletedWhileReusing);
        Assert.Equal(0, deletedAfterReuse);
        Assert.Equal(["reused"], await ReadNamesAsync());
    }

    /// <summary>消すものが無くなるまで削除をくり返し、消した件数の合計を返す。</summary>
    private async Task<int> DrainAsync(DateTime now, int limit)
    {
        var total = 0;
        int count;
        do
        {
            count = await DeleteExpiredAsync(now, limit);
            total += count;
        }
        while (count > 0);

        return total;
    }

    private Task<int> DeleteExpiredAsync(DateTime now, int limit, CancellationToken cancellationToken = default) =>
        ExecuteAsync((uow, repository, ct) => repository.DeleteExpiredAsync(uow, now, limit, ct), cancellationToken);

    /// <summary>専用の scope と接続で 1 トランザクションを実行する（別のプロセスの代わり）。</summary>
    private async Task<T> ExecuteAsync<T>(
        Func<ICoreUnitOfWork, ICommandDedupRepository, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken)
    {
        await using var scope = Fixture.Factory!.Services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<ICommandDedupRepository>();
        return await scope.ServiceProvider.GetRequiredService<ICoreTransactionExecutor>()
            .ExecuteReadCommittedAsync((uow, ct) => work(uow, repository, ct), cancellationToken);
    }

    private async Task ResetAsync(params CommandDedupRow[] rows)
    {
        await using var db = CreateDb();
        await db.CommandDedup.Where(row => row.DedupKey.StartsWith(KeyPrefix)).ExecuteDeleteAsync();
        db.CommandDedup.AddRange(rows);
        await db.SaveChangesAsync();
    }

    /// <summary>残っている記録の名前を、名前の順に返す。</summary>
    private async Task<IReadOnlyList<string>> ReadNamesAsync()
    {
        await using var db = CreateDb();
        var names = await db.CommandDedup
            .Where(row => row.DedupKey.StartsWith(KeyPrefix))
            .Select(row => row.IdempotencyKey)
            .ToListAsync();
        return [.. names.Order(StringComparer.Ordinal)];
    }

    private CoreDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<CoreDbContext>().UseNpgsql(Fixture.ConnectionString).Options);

    /// <summary>PostgreSQL の timestamptz と同じマイクロ秒の精度にそろえた現在時刻。期限ちょうどの境界を確かめるため。</summary>
    private static DateTime UtcNowInMicroseconds()
    {
        var now = DateTime.UtcNow;
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
    }

    private static CommandDedupRow NewRow(string name, DateTime expiresAt) => new()
    {
        DedupKey = KeyPrefix + name,
        Endpoint = "POST /v1/executions",
        IdempotencyKey = name,
        StatusCode = 201,
        ResponseBody = "{}",
        CreatedAt = expiresAt.AddHours(-24),
        ExpiresAt = expiresAt
    };
}
