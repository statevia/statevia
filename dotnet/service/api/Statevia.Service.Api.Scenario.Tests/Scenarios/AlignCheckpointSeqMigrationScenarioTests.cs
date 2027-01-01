using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>保存の連番を Engine の番号に揃えるマイグレーション（<c>AlignCheckpointSeqWithEngine</c>）を PostgreSQL で確かめるシナリオ。</summary>
/// <remarks>ほかのシナリオのデータを変えないように、同じコンテナに専用のデータベースを作り、1 つ前のマイグレーションから上げる。</remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class AlignCheckpointSeqMigrationScenarioTests : ScenarioTestBase
{
    private const string PreviousMigration = "AddCommandDedupExpiresAtIndex";
    private const string DatabaseName = "align_checkpoint_seq_migration";

    /// <summary>テストクラスを初期化する。</summary>
    /// <param name="fixture">PostgreSQL コンテナフィクスチャ。</param>
    /// <param name="output">xUnit テスト出力ヘルパー。</param>
    public AlignCheckpointSeqMigrationScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }

    /// <summary>保存の回数だった連番が Checkpoint の中の番号になり、種の行は 0、Checkpoint のある実行のグラフの反映済みの連番は 0 に戻る。</summary>
    [SkippableFact]
    public async Task Up_RewritesSaveCountsToEngineSequence()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var saved = Guid.NewGuid();
        var seed = Guid.NewGuid();
        var withoutCheckpoint = Guid.NewGuid();
        var options = await CreateDatabaseAsync();
        await using var context = new CoreDbContext(options);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration);

        // 利用者の値にある同じ名前の項目や、jsonb に変換できない文字を取り違えない。
        const string checkpointJson =
            """{"schemaVersion":2,"executionId":"x","checkpointSeq":7,"context":{"input":{"checkpointSeq":99,"text":"\u0000"}}}""";
        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync("SET session_replication_role = replica;");
        await InsertCheckpointAsync(context, saved, checkpointJson, saveCount: 50);
        await InsertCheckpointAsync(context, seed, "{}", saveCount: 0);
        await InsertGraphAsync(context, saved, projectedSeq: 50);
        await InsertGraphAsync(context, withoutCheckpoint, projectedSeq: 12);

        // Act
        await migrator.MigrateAsync();

        // Assert
        Assert.Equal(7, await ReadCheckpointSeqAsync(context, saved));
        Assert.Equal(0, await ReadCheckpointSeqAsync(context, seed));
        Assert.Equal(0, await ReadProjectedSeqAsync(context, saved));
        Assert.Equal(12, await ReadProjectedSeqAsync(context, withoutCheckpoint));
    }

    private async Task<DbContextOptions<CoreDbContext>> CreateDatabaseAsync()
    {
        await using (var connection = new NpgsqlConnection(Fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("CREATE DATABASE " + DatabaseName, connection);
            await command.ExecuteNonQueryAsync();
        }

        var connectionString = new NpgsqlConnectionStringBuilder(Fixture.ConnectionString) { Database = DatabaseName, Pooling = false };
        return new DbContextOptionsBuilder<CoreDbContext>().UseNpgsql(connectionString.ConnectionString).Options;
    }

    private static Task<int> InsertCheckpointAsync(CoreDbContext context, Guid executionId, string json, long saveCount) =>
        context.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO execution_runtime_checkpoints (execution_id, schema_version, checkpoint_json, updated_at, owner_generation, checkpoint_seq)
            VALUES ({executionId}, 2, {json}, now(), 1, {saveCount})
            """);

    private static Task<int> InsertGraphAsync(CoreDbContext context, Guid executionId, long projectedSeq) =>
        context.Database.ExecuteSqlAsync(
            $$"""
            INSERT INTO execution_graph_snapshots (execution_id, graph_json, updated_at, owner_generation, projected_seq)
            VALUES ({{executionId}}, '{}', now(), 1, {{projectedSeq}})
            """);

    private static Task<long> ReadCheckpointSeqAsync(CoreDbContext context, Guid executionId) =>
        context.Database
            .SqlQuery<long>($"SELECT checkpoint_seq AS \"Value\" FROM execution_runtime_checkpoints WHERE execution_id = {executionId}")
            .SingleAsync();

    private static Task<long> ReadProjectedSeqAsync(CoreDbContext context, Guid executionId) =>
        context.Database
            .SqlQuery<long>($"SELECT projected_seq AS \"Value\" FROM execution_graph_snapshots WHERE execution_id = {executionId}")
            .SingleAsync();
}
