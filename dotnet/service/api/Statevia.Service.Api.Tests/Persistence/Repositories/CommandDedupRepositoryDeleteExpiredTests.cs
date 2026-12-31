using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Statevia.Infrastructure.Persistence;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Persistence.Repositories;

/// <summary>期限切れの冪等キーの記録の削除が、PostgreSQL へ発行するコマンドの単体テスト。</summary>
/// <remarks>
/// SQL は PostgreSQL 専用（<c>FOR UPDATE SKIP LOCKED</c>）なので、接続と実行を差し替えて発行の内容だけを確かめる。
/// 実際に期限切れだけが消えることと同時実行は、シナリオテスト（PostgreSQL）で確かめる。
/// </remarks>
public sealed class CommandDedupRepositoryDeleteExpiredTests
{
    /// <summary>現在時刻と件数の上限をパラメータで渡し、ロック中の記録を飛ばす SQL を発行して、消した件数を返す。</summary>
    [Fact]
    public async Task DeleteExpiredAsync_SendsParameterizedSkipLockedDelete_AndReturnsAffectedCount()
    {
        // Arrange
        var command = new RecordingCommandInterceptor(affectedCount: 7);
        await using var uow = CreateUnitOfWork(command);
        var now = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc);

        // Act
        var deleted = await new CommandDedupRepository().DeleteExpiredAsync(uow, now, 25, CancellationToken.None);

        // Assert
        Assert.Equal(7, deleted);
        Assert.Contains("FOR UPDATE SKIP LOCKED", Assert.Single(command.Texts), StringComparison.Ordinal);
        Assert.Equal([now, 25], command.ParameterValues);
    }

    /// <summary>件数の上限が 1 未満なら例外にし、SQL を発行しない。</summary>
    [Fact]
    public async Task DeleteExpiredAsync_WhenLimitIsZero_ThrowsWithoutSendingCommand()
    {
        // Arrange
        var command = new RecordingCommandInterceptor(affectedCount: 0);
        await using var uow = CreateUnitOfWork(command);

        // Act
        var act = () => new CommandDedupRepository().DeleteExpiredAsync(uow, DateTime.UtcNow, 0, CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(act);
        Assert.Empty(command.Texts);
    }

    private static CoreUnitOfWork CreateUnitOfWork(RecordingCommandInterceptor command) =>
        new(new CoreDbContext(new DbContextOptionsBuilder<CoreDbContext>()
            .UseNpgsql(TestConnectionStrings.HostStartupOnly)
            .AddInterceptors(new SuppressOpenInterceptor(), command)
            .Options));

    /// <summary>データベースへ接続せずに、接続を開いたことにする。</summary>
    private sealed class SuppressOpenInterceptor : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(InterceptionResult.Suppress());
    }

    /// <summary>コマンドを実行せずに内容を記録し、決めた件数を返す。</summary>
    private sealed class RecordingCommandInterceptor(int affectedCount) : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public List<object?> ParameterValues { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Texts.Add(command.CommandText);
            ParameterValues.AddRange(command.Parameters.Cast<DbParameter>().Select(static parameter => parameter.Value));
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(affectedCount));
        }
    }
}
