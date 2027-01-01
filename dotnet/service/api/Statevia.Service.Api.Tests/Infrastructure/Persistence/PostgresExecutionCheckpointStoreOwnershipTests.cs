using Microsoft.EntityFrameworkCore;
using Statevia.Infrastructure.Persistence;
using Statevia.Infrastructure.Persistence.Repositories;

namespace Statevia.Service.Api.Tests.Infrastructure.Persistence;

/// <summary>
/// 実行チェックポイント文書ストアの所有の操作（獲得・ロック・lease の延長・世代つき保存・解除）が、
/// 世代と所有の条件を満たすときだけ 1 件を更新し、満たさないときは何も変えないことの検証。
/// あわせて、保存の連番（<c>checkpoint_seq</c>）が中身の保存でだけ Engine の連番に変わり、所有の操作では変わらないことを確かめる。
/// </summary>
/// <remarks>
/// SQLite で動かす。文書の初回作成（<c>INSERT … ON CONFLICT DO NOTHING</c>）は、Guid のパラメーターの書き方が
/// EF Core の列の書き方と SQLite で一致しないので、ここでは扱わずシナリオテスト（PostgreSQL）で確かめる。
/// </remarks>
public sealed class PostgresExecutionCheckpointStoreOwnershipTests
{
    private const string WorkerId = "worker-1";
    private const string OtherWorkerId = "worker-2";

    /// <summary>文書が無く初回の文書も渡さないときは、獲得できず null を返す。</summary>
    [Fact]
    public async Task TryAcquireOwnershipAsync_WhenDocumentMissingAndNoSeed_ReturnsNull()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedExecutionAsync(db, executionId);
        var store = new PostgresExecutionCheckpointStore();
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        var generation = await store.TryAcquireOwnershipAsync(
            uow, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), seed: null, CancellationToken.None);

        // Assert
        Assert.Null(generation);
    }

    /// <summary>未所有の文書は獲得でき、世代が 1 つ上がって所有者と lease が入る。</summary>
    [Fact]
    public async Task TryAcquireOwnershipAsync_WhenUnowned_IncrementsGenerationAndSetsOwner()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(db, executionId, ownerWorkerId: null, leaseUntil: null, ownerGeneration: 1);
        var store = new PostgresExecutionCheckpointStore();
        var leaseUntil = DateTime.UtcNow.AddMinutes(1);
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        var generation = await store.TryAcquireOwnershipAsync(
            uow, executionId, WorkerId, leaseUntil, seed: null, CancellationToken.None);

        // Assert
        Assert.Equal(2, generation?.OwnerGeneration);
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Equal(WorkerId, document.OwnerWorkerId);
        Assert.Equal(leaseUntil, document.LeaseUntil);
        Assert.Equal(2, document.OwnerGeneration);
    }

    /// <summary>他の Worker が有効な lease で持っているときは獲得できず、世代も所有者も変わらない。</summary>
    [Fact]
    public async Task TryAcquireOwnershipAsync_WhenOtherWorkerHoldsValidLease_ReturnsNullAndKeepsOwner()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(
            db, executionId, OtherWorkerId, DateTime.UtcNow.AddMinutes(5), ownerGeneration: 3);
        var store = new PostgresExecutionCheckpointStore();
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        var generation = await store.TryAcquireOwnershipAsync(
            uow, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), seed: null, CancellationToken.None);

        // Assert
        Assert.Null(generation);
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Equal(OtherWorkerId, document.OwnerWorkerId);
        Assert.Equal(3, document.OwnerGeneration);
    }

    /// <summary>他の Worker の lease が切れているときは獲得でき、世代が 1 つ上がる。</summary>
    [Fact]
    public async Task TryAcquireOwnershipAsync_WhenOtherWorkerLeaseExpired_TakesOverWithNextGeneration()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(
            db, executionId, OtherWorkerId, DateTime.UtcNow.AddMinutes(-1), ownerGeneration: 3);
        var store = new PostgresExecutionCheckpointStore();
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        var generation = await store.TryAcquireOwnershipAsync(
            uow, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), seed: null, CancellationToken.None);

        // Assert
        Assert.Equal(4, generation?.OwnerGeneration);
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Equal(WorkerId, document.OwnerWorkerId);
    }

    /// <summary>世代が一致すればロックでき、一致しなければ別の世代と返す。</summary>
    /// <param name="ownerGeneration">控えた世代。</param>
    /// <param name="expected">期待する結果。</param>
    [Theory]
    [InlineData(2L, ExecutionOwnershipLockResult.Held)]
    [InlineData(1L, ExecutionOwnershipLockResult.OtherGeneration)]
    public async Task TryLockOwnershipAsync_ReturnsWhetherGenerationMatches(long ownerGeneration, ExecutionOwnershipLockResult expected)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(db, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), ownerGeneration: 2);
        var store = new PostgresExecutionCheckpointStore();
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        var locked = await store.TryLockOwnershipAsync(uow, executionId, ownerGeneration, CancellationToken.None);

        // Assert
        Assert.Equal(expected, locked);
    }

    /// <summary>所有の行が無ければ、行が無いと返す（終端の後始末で消えた場合と、所有を失った場合を、呼び出し元が実行の状態で分ける）。</summary>
    [Fact]
    public async Task TryLockOwnershipAsync_WhenRowMissing_ReturnsMissing()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var store = new PostgresExecutionCheckpointStore();
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        var locked = await store.TryLockOwnershipAsync(uow, Guid.NewGuid(), 1, CancellationToken.None);

        // Assert
        Assert.Equal(ExecutionOwnershipLockResult.Missing, locked);
    }

    /// <summary>世代が一致すれば lease を延ばす。</summary>
    [Fact]
    public async Task TryRenewOwnershipLeaseAsync_WhenGenerationMatches_ExtendsLease()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(db, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), ownerGeneration: 2);
        var store = new PostgresExecutionCheckpointStore();
        var renewedLeaseUntil = DateTime.UtcNow.AddMinutes(10);
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        var renewed = await store.TryRenewOwnershipLeaseAsync(
            uow, executionId, ownerGeneration: 2, renewedLeaseUntil, CancellationToken.None);

        // Assert
        Assert.True(renewed);
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Equal(renewedLeaseUntil, document.LeaseUntil);
    }

    /// <summary>世代が古ければ lease を延ばさず false を返す。</summary>
    [Fact]
    public async Task TryRenewOwnershipLeaseAsync_WhenGenerationStale_ReturnsFalseAndKeepsLease()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        var leaseUntil = DateTime.UtcNow.AddMinutes(1);
        await SeedCheckpointAsync(db, executionId, WorkerId, leaseUntil, ownerGeneration: 2);
        var store = new PostgresExecutionCheckpointStore();
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        var renewed = await store.TryRenewOwnershipLeaseAsync(
            uow, executionId, ownerGeneration: 1, DateTime.UtcNow.AddMinutes(10), CancellationToken.None);

        // Assert
        Assert.False(renewed);
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Equal(leaseUntil, document.LeaseUntil);
    }

    /// <summary>世代が一致すれば Checkpoint と lease を保存する。</summary>
    [Fact]
    public async Task TryUpsertRuntimeWithGenerationAsync_WhenGenerationMatches_SavesCheckpointAndLease()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(db, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), ownerGeneration: 2);
        var store = new PostgresExecutionCheckpointStore();
        var leaseUntil = DateTime.UtcNow.AddMinutes(10);
        var upsert = new ExecutionCheckpointRuntimeUpsert(
            executionId, OwnerGeneration: 2, CheckpointSeq: 5, """{"v":2}""", SchemaVersion: 3, DateTime.UtcNow, leaseUntil);
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        var saved = await store.TryUpsertRuntimeWithGenerationAsync(uow, upsert, CancellationToken.None);

        // Assert
        Assert.Equal(ExecutionCheckpointSaveResult.Saved, saved);
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Equal("""{"v":2}""", document.CheckpointJson);
        Assert.Equal(3, document.SchemaVersion);
        Assert.Equal(leaseUntil, document.LeaseUntil);
    }

    /// <summary>lease を渡さずに保存したときは、今の lease を残す。</summary>
    [Fact]
    public async Task TryUpsertRuntimeWithGenerationAsync_WhenLeaseOmitted_KeepsCurrentLease()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        var leaseUntil = DateTime.UtcNow.AddMinutes(1);
        await SeedCheckpointAsync(db, executionId, WorkerId, leaseUntil, ownerGeneration: 2);
        var store = new PostgresExecutionCheckpointStore();
        var upsert = new ExecutionCheckpointRuntimeUpsert(
            executionId, OwnerGeneration: 2, CheckpointSeq: 5, """{"v":2}""", SchemaVersion: 1, DateTime.UtcNow);
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        var saved = await store.TryUpsertRuntimeWithGenerationAsync(uow, upsert, CancellationToken.None);

        // Assert
        Assert.Equal(ExecutionCheckpointSaveResult.Saved, saved);
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Equal(leaseUntil, document.LeaseUntil);
    }

    /// <summary>世代が古ければ保存せず false を返し、Checkpoint は前のまま残る。</summary>
    [Fact]
    public async Task TryUpsertRuntimeWithGenerationAsync_WhenGenerationStale_ReturnsFalseAndKeepsCheckpoint()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(db, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), ownerGeneration: 2);
        var store = new PostgresExecutionCheckpointStore();
        var upsert = new ExecutionCheckpointRuntimeUpsert(
            executionId, OwnerGeneration: 1, CheckpointSeq: 5, """{"v":2}""", SchemaVersion: 1, DateTime.UtcNow);
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        var saved = await store.TryUpsertRuntimeWithGenerationAsync(uow, upsert, CancellationToken.None);

        // Assert
        Assert.Equal(ExecutionCheckpointSaveResult.OwnershipLost, saved);
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Equal("{}", document.CheckpointJson);
    }

    /// <summary>実行が終端でなく世代が一致すれば、所有者と lease を消し、世代と Checkpoint は残す。</summary>
    [Fact]
    public async Task TryClearOwnershipAsync_WhenGenerationMatches_ClearsOwnerAndKeepsGeneration()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(db, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), ownerGeneration: 2);
        var store = new PostgresExecutionCheckpointStore();
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        var cleared = await store.TryClearOwnershipAsync(uow, executionId, ownerGeneration: 2, CancellationToken.None);

        // Assert
        Assert.True(cleared);
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Null(document.OwnerWorkerId);
        Assert.Null(document.LeaseUntil);
        Assert.Equal(2, document.OwnerGeneration);
    }

    /// <summary>世代が古ければ所有を消さず false を返す。</summary>
    [Fact]
    public async Task TryClearOwnershipAsync_WhenGenerationStale_ReturnsFalseAndKeepsOwner()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(db, executionId, OtherWorkerId, DateTime.UtcNow.AddMinutes(1), ownerGeneration: 3);
        var store = new PostgresExecutionCheckpointStore();
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        var cleared = await store.TryClearOwnershipAsync(uow, executionId, ownerGeneration: 2, CancellationToken.None);

        // Assert
        Assert.False(cleared);
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Equal(OtherWorkerId, document.OwnerWorkerId);
    }

    /// <summary>実行が終端で世代が一致すれば、Checkpoint の行ごと消して true を返す（所有の種を空の Checkpoint として残さない）。</summary>
    [Theory]
    [InlineData("Completed")]
    [InlineData("Failed")]
    [InlineData("Cancelled")]
    public async Task TryClearOwnershipAsync_WhenExecutionTerminalAndGenerationMatches_DeletesCheckpoint(string terminalStatus)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(
            db,
            executionId,
            WorkerId,
            DateTime.UtcNow.AddMinutes(1),
            ownerGeneration: 2,
            executionStatus: terminalStatus);
        var store = new PostgresExecutionCheckpointStore();
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        var cleared = await store.TryClearOwnershipAsync(uow, executionId, ownerGeneration: 2, CancellationToken.None);

        // Assert
        Assert.True(cleared);
        await using var read = db.Factory.CreateDbContext();
        Assert.False(await read.ExecutionCheckpoints.AnyAsync(x => x.ExecutionId == executionId));
    }

    /// <summary>
    /// テナントのクエリフィルタが有効で、テナントの文脈が無いとき（Worker の work item の後片付け）も、終端の実行の行を消す。
    /// </summary>
    [Fact]
    public async Task TryClearOwnershipAsync_WhenQueryFilterEnabledWithoutTenantContext_DeletesTerminalCheckpoint()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(
            db,
            executionId,
            WorkerId,
            DateTime.UtcNow.AddMinutes(1),
            ownerGeneration: 2,
            executionStatus: "Cancelled");
        var store = new PostgresExecutionCheckpointStore();
        await using var uow = new CoreUnitOfWork(new CoreDbContext(
            db.Options,
            NullTenantContextAccessor.Instance,
            Statevia.Core.Application.Contracts.Security.EnabledTenantQueryFilterOptions.Instance));

        // Act
        var cleared = await store.TryClearOwnershipAsync(uow, executionId, ownerGeneration: 2, CancellationToken.None);

        // Assert
        Assert.True(cleared);
        await using var read = db.Factory.CreateDbContext();
        Assert.False(await read.ExecutionCheckpoints.AnyAsync(x => x.ExecutionId == executionId));
    }

    /// <summary>
    /// 消す文が終端でない状態を読んだ後、持ち主を外す文の前に別のトランザクションが終端をコミットしても（同じ持ち主のローカルの Cancel など）、
    /// 持ち主を外すだけで終えず、行を消す。
    /// </summary>
    [Fact]
    public async Task TryClearOwnershipAsync_WhenExecutionTurnsTerminalBetweenStatements_DeletesCheckpoint()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(db, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), ownerGeneration: 2);
        var store = new PostgresExecutionCheckpointStore();
        var options = new DbContextOptionsBuilder<CoreDbContext>(db.Options)
            .AddInterceptors(new TerminateBeforeOwnerClearInterceptor(executionId))
            .Options;
        await using var uow = new CoreUnitOfWork(new CoreDbContext(
            options,
            NullTenantContextAccessor.Instance,
            Statevia.Core.Application.Contracts.Security.DisabledTenantQueryFilterOptions.Instance));

        // Act
        var cleared = await store.TryClearOwnershipAsync(uow, executionId, ownerGeneration: 2, CancellationToken.None);

        // Assert
        Assert.True(cleared);
        await using var read = db.Factory.CreateDbContext();
        Assert.False(await read.ExecutionCheckpoints.AnyAsync(x => x.ExecutionId == executionId));
    }

    /// <summary>実行が終端でも世代が古ければ、行を消さず所有も変えずに false を返す。</summary>
    [Fact]
    public async Task TryClearOwnershipAsync_WhenExecutionTerminalAndGenerationStale_KeepsCheckpoint()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(
            db,
            executionId,
            OtherWorkerId,
            DateTime.UtcNow.AddMinutes(1),
            ownerGeneration: 3,
            executionStatus: "Completed");
        var store = new PostgresExecutionCheckpointStore();
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        var cleared = await store.TryClearOwnershipAsync(uow, executionId, ownerGeneration: 2, CancellationToken.None);

        // Assert
        Assert.False(cleared);
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Equal(OtherWorkerId, document.OwnerWorkerId);
        Assert.Equal(3, document.OwnerGeneration);
    }

    /// <summary>世代が一致して新しい断面を保存したときは、Engine の連番がそのまま入る。</summary>
    [Fact]
    public async Task TryUpsertRuntimeWithGenerationAsync_WhenGenerationMatches_StoresEngineCheckpointSeq()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(
            db, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), ownerGeneration: 2, checkpointSeq: 4);
        var store = new PostgresExecutionCheckpointStore();
        var upsert = new ExecutionCheckpointRuntimeUpsert(
            executionId, OwnerGeneration: 2, CheckpointSeq: 5, """{"v":2}""", SchemaVersion: 1, DateTime.UtcNow);
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        await store.TryUpsertRuntimeWithGenerationAsync(uow, upsert, CancellationToken.None);

        // Assert
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Equal(5, document.CheckpointSeq);
    }

    /// <summary>世代が古くて保存しなかったときは、保存の連番も変わらない。</summary>
    [Fact]
    public async Task TryUpsertRuntimeWithGenerationAsync_WhenGenerationStale_KeepsCheckpointSeq()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(
            db, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), ownerGeneration: 2, checkpointSeq: 4);
        var store = new PostgresExecutionCheckpointStore();
        var upsert = new ExecutionCheckpointRuntimeUpsert(
            executionId, OwnerGeneration: 1, CheckpointSeq: 5, """{"v":2}""", SchemaVersion: 1, DateTime.UtcNow);
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        await store.TryUpsertRuntimeWithGenerationAsync(uow, upsert, CancellationToken.None);

        // Assert
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Equal(4, document.CheckpointSeq);
    }

    /// <summary>所有は持っているが、同じか新しい連番の断面が保存済みなら、書かずに「保存済み」を返す。</summary>
    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public async Task TryUpsertRuntimeWithGenerationAsync_WhenSeqNotNewer_ReturnsAlreadySavedAndKeepsCheckpoint(long storedSeq)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(
            db, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), ownerGeneration: 2, checkpointSeq: storedSeq);
        var store = new PostgresExecutionCheckpointStore();
        var upsert = new ExecutionCheckpointRuntimeUpsert(
            executionId, OwnerGeneration: 2, CheckpointSeq: 5, """{"v":2}""", SchemaVersion: 1, DateTime.UtcNow);
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        var saved = await store.TryUpsertRuntimeWithGenerationAsync(uow, upsert, CancellationToken.None);

        // Assert
        Assert.Equal(ExecutionCheckpointSaveResult.AlreadySaved, saved);
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Equal("{}", document.CheckpointJson);
        Assert.Equal(storedSeq, document.CheckpointSeq);
    }

    /// <summary>復元の連続回数は、所有の世代が一致するときだけ 1 増える。</summary>
    /// <param name="ownerGeneration">数えるときに渡す世代（保存済みは 2）。</param>
    /// <param name="expected">返す回数。世代が合わなければ null。</param>
    [Theory]
    [InlineData(2, 2)]
    [InlineData(1, null)]
    public async Task TryCountRestoreAsync_CountsOnlyWithCurrentGeneration(long ownerGeneration, int? expected)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(
            db, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), ownerGeneration: 2, checkpointSeq: 4);
        var store = new PostgresExecutionCheckpointStore();
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());
        await store.TryCountRestoreAsync(uow, executionId, ownerGeneration: 2, CancellationToken.None);

        // Act
        var count = await store.TryCountRestoreAsync(uow, executionId, ownerGeneration, CancellationToken.None);

        // Assert
        Assert.Equal(expected, count);
        Assert.Equal(expected ?? 1, (await ReadCheckpointAsync(db, executionId)).RestoreCount);
    }

    /// <summary>復元の連続回数は、進んだ断面の保存だけが 0 に戻す。</summary>
    /// <param name="resets">進んだ断面か。</param>
    /// <param name="expected">保存した後の回数。</param>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task TryUpsertRuntimeWithGenerationAsync_ResetsRestoreCountOnlyOnProgress(bool resets, int expected)
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(
            db, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), ownerGeneration: 2, checkpointSeq: 4);
        var store = new PostgresExecutionCheckpointStore();
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());
        await store.TryCountRestoreAsync(uow, executionId, ownerGeneration: 2, CancellationToken.None);
        var upsert = new ExecutionCheckpointRuntimeUpsert(
            executionId, OwnerGeneration: 2, CheckpointSeq: 5, """{"v":2}""", SchemaVersion: 1, DateTime.UtcNow)
        {
            ResetsRestoreCount = resets
        };

        // Act
        await store.TryUpsertRuntimeWithGenerationAsync(uow, upsert, CancellationToken.None);

        // Assert
        Assert.Equal(expected, (await ReadCheckpointAsync(db, executionId)).RestoreCount);
    }

    /// <summary>所有の獲得は世代を上げるが、保存の連番は変えない。</summary>
    [Fact]
    public async Task TryAcquireOwnershipAsync_WhenUnowned_KeepsCheckpointSeq()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(db, executionId, ownerWorkerId: null, leaseUntil: null, ownerGeneration: 1, checkpointSeq: 4);
        var store = new PostgresExecutionCheckpointStore();
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        await store.TryAcquireOwnershipAsync(
            uow, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), seed: null, CancellationToken.None);

        // Assert
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Equal(4, document.CheckpointSeq);
    }

    /// <summary>lease の延長では、保存の連番も更新日時も変わらない（更新日時が進むと、動いている実行の投影の遅れを追いつきが拾えない）。</summary>
    [Fact]
    public async Task TryRenewOwnershipLeaseAsync_WhenGenerationMatches_KeepsCheckpointSeqAndUpdatedAt()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(
            db, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), ownerGeneration: 2, checkpointSeq: 4);
        var updatedAt = (await ReadCheckpointAsync(db, executionId)).UpdatedAt;
        var store = new PostgresExecutionCheckpointStore();
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        await store.TryRenewOwnershipLeaseAsync(
            uow, executionId, ownerGeneration: 2, DateTime.UtcNow.AddMinutes(10), CancellationToken.None);

        // Assert
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Equal((4L, updatedAt), (document.CheckpointSeq, document.UpdatedAt));
    }

    /// <summary>終端でない実行の所有の解放では、保存の連番は変わらない。</summary>
    [Fact]
    public async Task TryClearOwnershipAsync_WhenExecutionRunning_KeepsCheckpointSeq()
    {
        // Arrange
        using var db = new SqliteTestDatabase();
        var executionId = Guid.NewGuid();
        await SeedCheckpointAsync(
            db, executionId, WorkerId, DateTime.UtcNow.AddMinutes(1), ownerGeneration: 2, checkpointSeq: 4);
        var store = new PostgresExecutionCheckpointStore();
        await using var uow = new CoreUnitOfWork(db.Factory.CreateDbContext());

        // Act
        await store.TryClearOwnershipAsync(uow, executionId, ownerGeneration: 2, CancellationToken.None);

        // Assert
        var document = await ReadCheckpointAsync(db, executionId);
        Assert.Null(document.OwnerWorkerId);
        Assert.Equal(4, document.CheckpointSeq);
    }

    /// <summary>所有の列を指定して、親の実行と Checkpoint の文書を入れる。</summary>
    private static async Task SeedCheckpointAsync(
        SqliteTestDatabase db,
        Guid executionId,
        string? ownerWorkerId,
        DateTime? leaseUntil,
        long ownerGeneration,
        string executionStatus = "Running",
        long checkpointSeq = 0)
    {
        await SeedExecutionAsync(db, executionId, executionStatus);
        await using var seed = db.Factory.CreateDbContext();
        seed.ExecutionCheckpoints.Add(new ExecutionCheckpointDocument
        {
            ExecutionId = executionId,
            CheckpointJson = "{}",
            SchemaVersion = 1,
            UpdatedAt = DateTime.UtcNow,
            OwnerWorkerId = ownerWorkerId,
            LeaseUntil = leaseUntil,
            OwnerGeneration = ownerGeneration,
            CheckpointSeq = checkpointSeq
        });
        await seed.SaveChangesAsync();
    }

    /// <summary>別の DbContext で Checkpoint の文書を読み直す（追跡中の値ではなく保存された値を見るため）。</summary>
    private static async Task<ExecutionCheckpointDocument> ReadCheckpointAsync(SqliteTestDatabase db, Guid executionId)
    {
        await using var read = db.Factory.CreateDbContext();
        return await read.ExecutionCheckpoints.AsNoTracking().SingleAsync(x => x.ExecutionId == executionId);
    }

    /// <summary>SQLite の execution_runtime_checkpoints の FK を満たすため、親の実行を入れる。</summary>
    private static async Task SeedExecutionAsync(SqliteTestDatabase db, Guid executionId, string status = "Running")
    {
        var definitionId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var seed = db.Factory.CreateDbContext();
        ProjectTestData.AddDefaultProject(seed, TestTenantIds.DefaultTenantId, "default", projectId);
        DefinitionTestData.AddDefinitionWithVersion(
            seed,
            TestTenantIds.DefaultTenantId,
            definitionId,
            "wf-checkpoint-ownership",
            projectId,
            versionId: versionId);
        seed.Executions.Add(new ExecutionRow
        {
            ExecutionId = executionId,
            TenantId = TestTenantIds.DefaultTenantId,
            DefinitionId = definitionId,
            DefinitionVersionId = versionId,
            Status = status,
            StartedAt = now,
            UpdatedAt = now,
            CancelRequested = false,
        });
        await seed.SaveChangesAsync();
    }

    /// <summary>
    /// Checkpoint の持ち主を外す UPDATE の直前に、同じ接続で実行の状態を <c>Cancelled</c> にする。
    /// 消す文と持ち主を外す文の間に、別のトランザクションが終端をコミットした並びを作る。
    /// </summary>
    private sealed class TerminateBeforeOwnerClearInterceptor(Guid executionId) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("execution_runtime_checkpoints", StringComparison.Ordinal))
            {
                await using var terminate = command.Connection!.CreateCommand();
                terminate.Transaction = command.Transaction;
                terminate.CommandText = "UPDATE executions SET status = 'Cancelled' WHERE execution_id = $id";
                var parameter = terminate.CreateParameter();
                parameter.ParameterName = "$id";
                parameter.Value = executionId.ToString().ToUpperInvariant();
                terminate.Parameters.Add(parameter);
                await terminate.ExecuteNonQueryAsync(cancellationToken);
            }

            return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
