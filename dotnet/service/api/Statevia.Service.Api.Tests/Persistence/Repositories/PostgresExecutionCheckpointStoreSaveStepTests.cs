using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Statevia.Infrastructure.Persistence;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Persistence.Repositories;

/// <summary>1 ステップの保存が、PostgreSQL へ発行するコマンドの単体テスト。</summary>
/// <remarks>
/// SQL は PostgreSQL 専用なので、接続と実行を差し替えて発行の内容だけを確かめる。
/// 条件に合わないときに何も書かないことは、シナリオテスト（PostgreSQL）で確かめる。
/// </remarks>
public sealed class PostgresExecutionCheckpointStoreSaveStepTests
{
    /// <summary>状態と Checkpoint を 1 文で書き、値をすべてパラメータで渡し、実行を 1 件更新できたときだけ保存できたと返す。</summary>
    /// <param name="affectedCount">更新した実行の件数。</param>
    /// <param name="expected">期待する戻り値。</param>
    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task TrySaveStepAsync_SendsSingleParameterizedStatement(int affectedCount, bool expected)
    {
        // Arrange
        var command = new RecordingCommandInterceptor(affectedCount);
        await using var uow = new CoreUnitOfWork(new CoreDbContext(new DbContextOptionsBuilder<CoreDbContext>()
            .UseNpgsql(TestConnectionStrings.HostStartupOnly)
            .AddInterceptors(new SuppressOpenInterceptor(), command)
            .Options));
        var executionId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var step = new ExecutionStepSave(
            tenantId,
            new ExecutionCheckpointRuntimeUpsert(executionId, 3, 7, """{"step":true}""", 2, DateTime.UtcNow));

        // Act
        var saved = await new PostgresExecutionCheckpointStore().TrySaveStepAsync(uow, step, CancellationToken.None);

        // Assert
        Assert.Equal(expected, saved);
        var text = Assert.Single(command.Texts);
        Assert.DoesNotContain(executionId.ToString(), text, StringComparison.Ordinal);
        Assert.DoesNotContain(step.Checkpoint.CheckpointJson, text, StringComparison.Ordinal);
        Assert.Contains(tenantId, command.ParameterValues);
        Assert.Contains(3L, command.ParameterValues);
        Assert.Contains(7L, command.ParameterValues);
    }

    /// <summary>復元の連続回数を 0 に戻すかどうかを、呼び出し側の指定どおりに渡す。</summary>
    /// <param name="resets">0 に戻すか。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrySaveStepAsync_PassesResetsRestoreCount(bool resets)
    {
        // Arrange
        var command = new RecordingCommandInterceptor(1);
        await using var uow = new CoreUnitOfWork(new CoreDbContext(new DbContextOptionsBuilder<CoreDbContext>()
            .UseNpgsql(TestConnectionStrings.HostStartupOnly)
            .AddInterceptors(new SuppressOpenInterceptor(), command)
            .Options));
        var step = new ExecutionStepSave(
            Guid.NewGuid(),
            new ExecutionCheckpointRuntimeUpsert(Guid.NewGuid(), 3, 7, "{}", 2, DateTime.UtcNow)
            {
                ResetsRestoreCount = resets
            });

        // Act
        await new PostgresExecutionCheckpointStore().TrySaveStepAsync(uow, step, CancellationToken.None);

        // Assert
        Assert.Contains("restore_count = CASE WHEN", Assert.Single(command.Texts), StringComparison.Ordinal);
        Assert.Equal(resets, Assert.Single(command.ParameterValues.OfType<bool>()));
    }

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
