using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Statevia.Core.Application.Contracts;
using Statevia.Core.Application.Contracts.Services;
using Statevia.Core.Application.Services;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>
/// 実行の所有（<c>execution_runtime_checkpoints</c> の所有者・lease・世代）の排他と fencing を PostgreSQL で確かめるシナリオ。
/// </summary>
/// <remarks>
/// <para>所有の操作は世代か所有の条件を入れた 1 文の UPDATE なので、EF の InMemory ではなく PostgreSQL で確かめる。</para>
/// <para>同時の獲得は、先の獲得をコミットせずに後の獲得を別のタスクで走らせ、後の文が行ロックで待っていることを
/// <c>pg_stat_activity</c> で確かめてから先をコミットする。Worker と同じく READ COMMITTED のトランザクションを使う。</para>
/// <para>実行の行は DB へ直接入れ、work item を積まないので、プロセス内の Worker はこの実行に触れない。</para>
/// </remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class ExecutionOwnershipFencingScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
    : ScenarioTestBase(fixture, output)
{
    /// <summary>所有を解除した実行の、獲得前の世代。</summary>
    private const long ReleasedGeneration = 3;

    /// <summary>後の獲得が行ロックで待つようになるまで待つ上限。</summary>
    private static readonly TimeSpan LockWaitTimeout = TimeSpan.FromSeconds(10);

    private readonly PostgresExecutionCheckpointStore _store = new();

    /// <summary>所有を解除した実行を 2 つの Worker が同時に獲得すると、獲得できるのは先の 1 つだけで、後は失敗する。</summary>
    [SkippableFact]
    public async Task TryAcquireOwnership_WhenTwoWorkersRaceOnReleasedExecution_OnlyFirstSucceeds()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await SeedExecutionAsync(ownerWorkerId: null, leaseUntil: null, ReleasedGeneration);
        var leaseUntil = DateTime.UtcNow.AddMinutes(5);
        await using var first = await BeginReadCommittedAsync();
        await using var second = await BeginReadCommittedAsync();

        // Act
        var firstGeneration = await _store.TryAcquireOwnershipAsync(
            first, executionId, "worker-a", leaseUntil, seed: null, CancellationToken.None);
        var secondGeneration = await RaceAgainstUncommittedAsync(
            first,
            () => _store.TryAcquireOwnershipAsync(
                second, executionId, "worker-b", leaseUntil, seed: null, CancellationToken.None));
        await second.CommitAsync(CancellationToken.None);

        // Assert
        Assert.Equal(ReleasedGeneration + 1, firstGeneration?.OwnerGeneration);
        Assert.Null(secondGeneration);
        var row = await ReadCheckpointAsync(executionId);
        Assert.Equal(ReleasedGeneration + 1, row.OwnerGeneration);
        Assert.Equal("worker-a", row.OwnerWorkerId);
    }

    /// <summary>文書が無い実行を 2 つの Worker が同時に獲得すると、先の 1 つだけが世代 1 で文書を作り、後は失敗する。</summary>
    [SkippableFact]
    public async Task TryAcquireOwnership_WhenTwoWorkersRaceWithoutDocument_OnlyFirstCreatesIt()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await SeedExecutionAsync();
        var leaseUntil = DateTime.UtcNow.AddMinutes(5);
        await using var first = await BeginReadCommittedAsync();
        await using var second = await BeginReadCommittedAsync();

        // Act
        var firstGeneration = await _store.TryAcquireOwnershipAsync(
            first, executionId, "worker-a", leaseUntil, NewSeed(executionId), CancellationToken.None);
        var secondGeneration = await RaceAgainstUncommittedAsync(
            first,
            () => _store.TryAcquireOwnershipAsync(
                second, executionId, "worker-b", leaseUntil, NewSeed(executionId), CancellationToken.None));
        await second.CommitAsync(CancellationToken.None);

        // Assert
        Assert.Equal(1, firstGeneration?.OwnerGeneration);
        Assert.Null(secondGeneration);
        var row = await ReadCheckpointAsync(executionId);
        Assert.Equal(1, row.OwnerGeneration);
        Assert.Equal("worker-a", row.OwnerWorkerId);
    }

    /// <summary>他の Worker が lease 中の実行は獲得できない。</summary>
    [SkippableFact]
    public async Task TryAcquireOwnership_WhenOtherWorkerHoldsLease_ReturnsNull()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await SeedExecutionAsync("worker-a", DateTime.UtcNow.AddMinutes(5), ReleasedGeneration);

        // Act
        var generation = await AcquireAndCommitAsync(executionId, "worker-b");

        // Assert
        Assert.Null(generation);
        var row = await ReadCheckpointAsync(executionId);
        Assert.Equal("worker-a", row.OwnerWorkerId);
        Assert.Equal(ReleasedGeneration, row.OwnerGeneration);
    }

    /// <summary>lease の切れた所有は他の Worker が世代を上げて獲得でき、前の持ち主の世代での Checkpoint の保存は失敗する。</summary>
    [SkippableFact]
    public async Task TryAcquireOwnership_WhenLeaseExpired_TakesOverAndRejectsPreviousGeneration()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await SeedExecutionAsync("worker-a", DateTime.UtcNow.AddMinutes(-1), ReleasedGeneration);

        // Act
        var generation = await AcquireAndCommitAsync(executionId, "worker-b");
        var staleSaved = await WithCommittedUnitOfWorkAsync(uow => _store.TryUpsertRuntimeWithGenerationAsync(
            uow,
            new ExecutionCheckpointRuntimeUpsert(executionId, ReleasedGeneration, 1, """{"stale":true}""", 1, DateTime.UtcNow),
            CancellationToken.None));

        // Assert
        Assert.Equal(ReleasedGeneration + 1, generation);
        Assert.Equal(ExecutionCheckpointSaveResult.OwnershipLost, staleSaved);
        var row = await ReadCheckpointAsync(executionId);
        Assert.Equal("worker-b", row.OwnerWorkerId);
        Assert.Equal("{}", row.CheckpointJson);
    }

    /// <summary>同じ Worker の再獲得は世代を上げて成功し、先に獲得していた世代での所有の解除は失敗する。</summary>
    [SkippableFact]
    public async Task TryAcquireOwnership_WhenSameWorkerReacquires_PreviousGenerationCannotClear()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await SeedExecutionAsync("worker-a", DateTime.UtcNow.AddMinutes(5), ReleasedGeneration);

        // Act
        var generation = await AcquireAndCommitAsync(executionId, "worker-a");
        var staleCleared = await WithCommittedUnitOfWorkAsync(uow => _store.TryClearOwnershipAsync(
            uow, executionId, ReleasedGeneration, CancellationToken.None));

        // Assert
        Assert.Equal(ReleasedGeneration + 1, generation);
        Assert.False(staleCleared);
        var row = await ReadCheckpointAsync(executionId);
        Assert.Equal("worker-a", row.OwnerWorkerId);
    }

    /// <summary>回復が世代を上げた後は、前の持ち主の lease の延長・Checkpoint の保存・所有の解除がすべて失敗する。</summary>
    [SkippableFact]
    public async Task OwnershipWrites_AfterRecoveryBumpsGeneration_AreRejected()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await SeedExecutionAsync("worker-a", DateTime.UtcNow.AddMinutes(-1), ReleasedGeneration);
        await BumpGenerationLikeRecoveryAsync(executionId);

        // Act
        var renewed = await WithCommittedUnitOfWorkAsync(uow => _store.TryRenewOwnershipLeaseAsync(
            uow, executionId, ReleasedGeneration, DateTime.UtcNow.AddMinutes(5), CancellationToken.None));
        var saved = await WithCommittedUnitOfWorkAsync(uow => _store.TryUpsertRuntimeWithGenerationAsync(
            uow,
            new ExecutionCheckpointRuntimeUpsert(executionId, ReleasedGeneration, 1, """{"stale":true}""", 1, DateTime.UtcNow),
            CancellationToken.None));
        var cleared = await WithCommittedUnitOfWorkAsync(uow => _store.TryClearOwnershipAsync(
            uow, executionId, ReleasedGeneration, CancellationToken.None));

        // Assert
        Assert.False(renewed);
        Assert.Equal(ExecutionCheckpointSaveResult.OwnershipLost, saved);
        Assert.False(cleared);
        var row = await ReadCheckpointAsync(executionId);
        Assert.Null(row.OwnerWorkerId);
        Assert.Null(row.LeaseUntil);
        Assert.Equal(ReleasedGeneration + 1, row.OwnerGeneration);
        Assert.Equal("{}", row.CheckpointJson);
    }

    /// <summary>所有の行のロックは、世代が一致すれば成功し、値を変えない。</summary>
    [SkippableFact]
    public async Task TryLockOwnership_WhenGenerationMatches_LocksWithoutChangingRow()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var leaseUntil = DateTime.UtcNow.AddMinutes(5);
        var executionId = await SeedExecutionAsync("worker-a", leaseUntil, ReleasedGeneration);
        var before = await ReadCheckpointAsync(executionId);

        // Act
        var locked = await WithCommittedUnitOfWorkAsync(uow => _store.TryLockOwnershipAsync(
            uow, executionId, ReleasedGeneration, CancellationToken.None));

        // Assert
        Assert.Equal(ExecutionOwnershipLockResult.Held, locked);
        var after = await ReadCheckpointAsync(executionId);
        Assert.Equal(before.OwnerGeneration, after.OwnerGeneration);
        Assert.Equal(before.OwnerWorkerId, after.OwnerWorkerId);
        Assert.Equal(before.LeaseUntil, after.LeaseUntil);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
    }

    /// <summary>回復が世代を上げた後は、前の持ち主は所有の行をロックできず、別の世代と返す。</summary>
    [SkippableFact]
    public async Task TryLockOwnership_AfterRecoveryBumpsGeneration_ReturnsOtherGeneration()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await SeedExecutionAsync("worker-a", DateTime.UtcNow.AddMinutes(-1), ReleasedGeneration);
        await BumpGenerationLikeRecoveryAsync(executionId);

        // Act
        var locked = await WithCommittedUnitOfWorkAsync(uow => _store.TryLockOwnershipAsync(
            uow, executionId, ReleasedGeneration, CancellationToken.None));

        // Assert
        Assert.Equal(ExecutionOwnershipLockResult.OtherGeneration, locked);
    }

    /// <summary>
    /// 回復が世代を上げた後に、前の持ち主が開始前の Cancel を適用しようとすると所有の喪失で失敗し、
    /// 実行の状態・監査イベント・Checkpoint のどれも変わらない。
    /// </summary>
    [SkippableFact]
    public async Task CancelUnstarted_AfterRecoveryBumpsGeneration_IsRejectedWithoutWriting()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await SeedExecutionAsync("worker-a", DateTime.UtcNow.AddMinutes(-1), ReleasedGeneration);
        await BumpGenerationLikeRecoveryAsync(executionId);
        var before = await ReadCheckpointAsync(executionId);

        // Act
        await Assert.ThrowsAsync<ExecutionOwnershipLostException>(
            () => CancelAsOwnerAsync(executionId, "worker-a", ReleasedGeneration));

        // Assert
        var (status, eventTypes) = await ReadExecutionOutcomeAsync(executionId);
        Assert.Equal("Running", status);
        Assert.Empty(eventTypes);
        var after = await ReadCheckpointAsync(executionId);
        Assert.Equal(before.CheckpointJson, after.CheckpointJson);
        Assert.Equal(before.OwnerGeneration, after.OwnerGeneration);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
    }

    /// <summary>
    /// 世代が一致する持ち主の開始前の Cancel は、実行を Cancelled にし、WorkflowCancelled を書き、Checkpoint を消す
    /// （前の世代が拒否されるテストが、別の理由で書けていないのではないことを示す）。
    /// </summary>
    [SkippableFact]
    public async Task CancelUnstarted_WhenGenerationMatches_TerminatesExecution()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await SeedExecutionAsync("worker-a", DateTime.UtcNow.AddMinutes(5), ReleasedGeneration);

        // Act
        await CancelAsOwnerAsync(executionId, "worker-a", ReleasedGeneration);

        // Assert
        var (status, eventTypes) = await ReadExecutionOutcomeAsync(executionId);
        Assert.Equal("Cancelled", status);
        Assert.Equal(["WorkflowCancelled"], eventTypes);
        await using var db = CreateDbContext();
        Assert.False(await db.ExecutionCheckpoints.AnyAsync(x => x.ExecutionId == executionId));
    }

    /// <summary>
    /// 回復が世代を上げた後に、前の持ち主が復元の失敗を書こうとすると所有の喪失で失敗し、
    /// 所有の確認より前に書いた Failed もロールバックされて、実行の状態と Checkpoint が変わらない。
    /// </summary>
    [SkippableFact]
    public async Task EndUnrecoverable_AfterRecoveryBumpsGeneration_IsRolledBack()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await SeedExecutionAsync("worker-a", DateTime.UtcNow.AddMinutes(-1), ReleasedGeneration);
        await BumpGenerationLikeRecoveryAsync(executionId);
        var before = await ReadCheckpointAsync(executionId);

        // Act
        await Assert.ThrowsAsync<ExecutionOwnershipLostException>(
            () => EndUnrecoverableAsOwnerAsync(executionId, "worker-a", ReleasedGeneration));

        // Assert
        var (status, eventTypes) = await ReadExecutionOutcomeAsync(executionId);
        Assert.Equal("Running", status);
        Assert.Empty(eventTypes);
        var after = await ReadCheckpointAsync(executionId);
        Assert.Equal(before.CheckpointJson, after.CheckpointJson);
        Assert.Equal(before.OwnerGeneration, after.OwnerGeneration);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
    }

    /// <summary>世代が一致する持ち主の復元の失敗は、実行を Failed にし、Checkpoint を消す。</summary>
    [SkippableFact]
    public async Task EndUnrecoverable_WhenGenerationMatches_MarksFailed()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await SeedExecutionAsync("worker-a", DateTime.UtcNow.AddMinutes(5), ReleasedGeneration);

        // Act
        await EndUnrecoverableAsOwnerAsync(executionId, "worker-a", ReleasedGeneration);

        // Assert
        var (status, _) = await ReadExecutionOutcomeAsync(executionId);
        Assert.Equal("Failed", status);
        await using var db = CreateDbContext();
        Assert.False(await db.ExecutionCheckpoints.AnyAsync(x => x.ExecutionId == executionId));
    }

    /// <summary>
    /// Cancel で終端にした後に、終端の実行の work item（再開など）が所有を取って何もせずに手放すと、所有を取ったときの種
    /// （空の Checkpoint）は残らない。
    /// </summary>
    [SkippableFact]
    public async Task EndOwnedSession_AfterCancelTerminatedExecution_LeavesNoCheckpoint()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await SeedExecutionAsync("worker-a", DateTime.UtcNow.AddMinutes(5), ReleasedGeneration);
        await CancelAsOwnerAsync(executionId, "worker-a", ReleasedGeneration);

        // Act
        var (generation, seededDuringSession) = await RunOwnedSessionWithoutWritingAsync(executionId, "worker-b");

        // Assert
        var (status, _) = await ReadExecutionOutcomeAsync(executionId);
        Assert.Equal("Cancelled", status);
        Assert.NotNull(generation);
        Assert.True(seededDuringSession);
        await using var db = CreateDbContext();
        Assert.False(await db.ExecutionCheckpoints.AnyAsync(x => x.ExecutionId == executionId));
    }

    /// <summary>世代が一致すれば、Checkpoint の保存と lease の延長が 1 文で書かれる。</summary>
    [SkippableFact]
    public async Task TryUpsertRuntimeWithGeneration_WhenGenerationMatches_SavesCheckpointAndLease()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await SeedExecutionAsync("worker-a", DateTime.UtcNow.AddMinutes(1), ReleasedGeneration);
        var newLease = DateTime.UtcNow.AddMinutes(10);

        // Act
        var saved = await WithCommittedUnitOfWorkAsync(uow => _store.TryUpsertRuntimeWithGenerationAsync(
            uow,
            new ExecutionCheckpointRuntimeUpsert(executionId, ReleasedGeneration, 1, """{"fresh":true}""", 2, DateTime.UtcNow)
            {
                LeaseUntilUtc = newLease
            },
            CancellationToken.None));

        // Assert
        Assert.Equal(ExecutionCheckpointSaveResult.Saved, saved);
        var row = await ReadCheckpointAsync(executionId);
        Assert.Equal("""{"fresh":true}""", row.CheckpointJson);
        Assert.Equal(2, row.SchemaVersion);
        Assert.Equal(newLease, row.LeaseUntil!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(ReleasedGeneration, row.OwnerGeneration);
    }

    /// <summary>条件がすべて合うステップは、トランザクションを開かなくても、実行の状態と Checkpoint を一緒に書き、所有は変えない。</summary>
    [SkippableFact]
    public async Task TrySaveStep_WhenConditionsMatch_SavesStatusAndCheckpointWithoutTransaction()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await SeedExecutionAsync("worker-a", DateTime.UtcNow.AddMinutes(5), ReleasedGeneration);
        var savedAt = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        // Act
        bool saved;
        await using (var stepDb = CreateDbContext())
        await using (var uow = new CoreUnitOfWork(stepDb))
        {
            saved = await _store.TrySaveStepAsync(
                uow,
                NewStep(executionId, ScenarioTenantIds.DefaultTenantId, ReleasedGeneration, checkpointSeq: 1, savedAt),
                CancellationToken.None);
        }

        // Assert
        Assert.True(saved);
        var row = await ReadCheckpointAsync(executionId);
        Assert.Equal((StepJson, 1L, "worker-a", ReleasedGeneration), (row.CheckpointJson, row.CheckpointSeq, row.OwnerWorkerId, row.OwnerGeneration));
        await using var db = CreateDbContext();
        var execution = await db.Executions.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.ExecutionId == executionId);
        Assert.Equal(("Running", savedAt), (execution.Status, execution.UpdatedAt));
    }

    /// <summary>世代・連番・実行の状態・テナントのどれかが合わなければ、実行の状態も Checkpoint も書かない。</summary>
    /// <param name="mismatch">合わない条件。</param>
    [SkippableTheory]
    [InlineData("generation")]
    [InlineData("seq")]
    [InlineData("terminal")]
    [InlineData("tenant")]
    public async Task TrySaveStep_WhenConditionDiffers_WritesNothing(string mismatch)
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await SeedExecutionAsync("worker-a", DateTime.UtcNow.AddMinutes(5), ReleasedGeneration);
        if (mismatch == "terminal")
        {
            await using var seed = CreateDbContext();
            await seed.Executions.IgnoreQueryFilters()
                .Where(x => x.ExecutionId == executionId)
                .ExecuteUpdateAsync(x => x.SetProperty(e => e.Status, "Cancelled"));
        }

        var before = await ReadExecutionUpdateAsync(executionId);
        var step = NewStep(
            executionId,
            mismatch == "tenant" ? Guid.NewGuid() : ScenarioTenantIds.DefaultTenantId,
            mismatch == "generation" ? ReleasedGeneration - 1 : ReleasedGeneration,
            checkpointSeq: mismatch == "seq" ? 0 : 1,
            DateTime.UtcNow.AddHours(1));

        // Act
        var saved = await WithCommittedUnitOfWorkAsync(uow => _store.TrySaveStepAsync(uow, step, CancellationToken.None));

        // Assert
        Assert.False(saved);
        Assert.Equal(before, await ReadExecutionUpdateAsync(executionId));
        Assert.Equal("{}", (await ReadCheckpointAsync(executionId)).CheckpointJson);
    }

    /// <summary>別の Worker が所有を取る途中（未コミット）にステップを保存すると、終わるのを待ってから新しい世代で判定し、書かない。</summary>
    [SkippableFact]
    public async Task TrySaveStep_WhenTakeoverCommitsWhileWaiting_WritesNothing()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var executionId = await SeedExecutionAsync("worker-a", DateTime.UtcNow.AddMinutes(-1), ReleasedGeneration);
        await using var takeover = await BeginReadCommittedAsync();
        await using var step = await BeginReadCommittedAsync();
        await _store.TryAcquireOwnershipAsync(
            takeover, executionId, "worker-b", DateTime.UtcNow.AddMinutes(5), seed: null, CancellationToken.None);

        // Act
        var saved = await RaceAgainstUncommittedAsync(
            takeover,
            () => _store.TrySaveStepAsync(
                step,
                NewStep(executionId, ScenarioTenantIds.DefaultTenantId, ReleasedGeneration, checkpointSeq: 1, DateTime.UtcNow),
                CancellationToken.None));
        await step.CommitAsync(CancellationToken.None);

        // Assert
        Assert.False(saved);
        Assert.Equal("{}", (await ReadCheckpointAsync(executionId)).CheckpointJson);
    }

    private const string StepJson = """{"step":true}""";

    private static ExecutionStepSave NewStep(
        Guid executionId,
        Guid tenantId,
        long generation,
        long checkpointSeq,
        DateTime updatedAt) =>
        new(tenantId, new ExecutionCheckpointRuntimeUpsert(executionId, generation, checkpointSeq, StepJson, 2, updatedAt));

    private async Task<(string Status, DateTime UpdatedAt)> ReadExecutionUpdateAsync(Guid executionId)
    {
        await using var db = CreateDbContext();
        var row = await db.Executions.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.ExecutionId == executionId);
        return (row.Status, row.UpdatedAt);
    }

    /// <summary>
    /// 先のトランザクションをコミットせずに後の操作を走らせ、後の操作が行ロックで待ってから先をコミットし、後の結果を返す。
    /// </summary>
    private async Task<T> RaceAgainstUncommittedAsync<T>(ICoreUnitOfWork first, Func<Task<T>> second)
    {
        var secondTask = Task.Run(second);
        await WaitUntilBlockedOnLockAsync(secondTask);
        await first.CommitAsync(CancellationToken.None);
        return await secondTask;
    }

    /// <summary>テストのデータベースで、行ロックを待っている接続が現れるまで待つ。</summary>
    private async Task WaitUntilBlockedOnLockAsync(Task secondTask)
    {
        var deadline = DateTime.UtcNow + LockWaitTimeout;
        while (DateTime.UtcNow < deadline)
        {
            Assert.False(secondTask.IsCompleted, "後の操作が先のトランザクションを待たずに終わった。");
            await using var db = CreateDbContext();
            var waiting = await db.Database
                .SqlQuery<int>($"""
                    SELECT count(*)::int AS "Value"
                    FROM pg_stat_activity
                    WHERE datname = current_database() AND wait_event_type = 'Lock'
                    """)
                .SingleAsync();
            if (waiting > 0)
                return;

            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }

        Assert.Fail("後の操作が行ロックを待つ状態にならなかった。");
    }

    private async Task<long?> AcquireAndCommitAsync(Guid executionId, string workerId) =>
        (await WithCommittedUnitOfWorkAsync(uow => _store.TryAcquireOwnershipAsync(
            uow, executionId, workerId, DateTime.UtcNow.AddMinutes(5), seed: null, CancellationToken.None)))?.OwnerGeneration;

    private async Task<T> WithCommittedUnitOfWorkAsync<T>(Func<ICoreUnitOfWork, Task<T>> operation)
    {
        await using var uow = await BeginReadCommittedAsync();
        var result = await operation(uow);
        await uow.SaveChangesAsync(CancellationToken.None);
        await uow.CommitAsync(CancellationToken.None);
        return result;
    }

    /// <summary>UnitOfWork を作り、READ COMMITTED のトランザクションを始める。</summary>
    /// <remarks>DbContext の破棄は UnitOfWork の破棄が担う。</remarks>
    private async Task<ICoreUnitOfWork> BeginReadCommittedAsync()
    {
#pragma warning disable CA2000 // CoreUnitOfWork.DisposeAsync が DbContext を破棄する。
        var uow = new CoreUnitOfWork(CreateDbContext());
#pragma warning restore CA2000
        await uow.BeginTransactionAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        return uow;
    }

    /// <summary>回復（<c>EnqueueExpiredOwnershipRecoveriesAsync</c>）と同じく、世代を +1 して所有を解除する。work item は積まない。</summary>
    private async Task BumpGenerationLikeRecoveryAsync(Guid executionId)
    {
        await using var db = CreateDbContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE execution_runtime_checkpoints
            SET owner_worker_id = NULL,
                lease_until = NULL,
                owner_generation = owner_generation + 1,
                updated_at = now()
            WHERE execution_id = {executionId}
            """);
    }

    /// <summary>指定の Worker と世代の持ち主として、開始前の Cancel を適用する。</summary>
    private Task CancelAsOwnerAsync(Guid executionId, string workerId, long generation) =>
        RunAsOwnerAsync(
            executionId,
            workerId,
            generation,
            executions => executions.CancelAsync(
                executionId.ToString("D"),
                idempotencyKey: null,
                new CommandRequestContext("WORKER", "/internal/execution-work-items"),
                CancellationToken.None));

    /// <summary>指定の Worker と世代の持ち主として、開始前の恒久失敗を書く。</summary>
    private Task EndUnrecoverableAsOwnerAsync(Guid executionId, string workerId, long generation) =>
        RunAsOwnerAsync(
            executionId,
            workerId,
            generation,
            executions => executions.EndUnrecoverableAsync(executionId, NodeFailureCodes.ExecutionRestoreFailed, CancellationToken.None));

    /// <summary>
    /// API のプロセス内の所有の登録に、指定の Worker と世代を入れたうえで、Worker の文脈で実行の操作を呼ぶ。
    /// </summary>
    /// <remarks>所有を獲得する手順を通らないので、DB の世代が進んだことに気付いていない前の持ち主を作れる。</remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="workerId">持ち主のつもりの Worker の ID。</param>
    /// <param name="generation">持ち主が知っている世代。</param>
    /// <param name="operation">呼ぶ操作。</param>
    private async Task RunAsOwnerAsync(
        Guid executionId,
        string workerId,
        long generation,
        Func<IExecutionService, Task> operation)
    {
        using var scope = Fixture.Factory!.Services.CreateScope();
        var services = scope.ServiceProvider;
        var tracker = services.GetRequiredService<ExecutionOwnershipTracker>();
        tracker.Set(executionId, workerId, generation, checkpointSeq: 0);
        try
        {
            using var context = services.GetRequiredService<ITenantContextAccessor>().SetContext(new TenantContextState(
                ScenarioTenantIds.DefaultTenantId,
                "default",
                PrincipalId: null,
                TenantLifecycle.Active,
                new HashSet<string>(StringComparer.Ordinal) { WellKnownPermissionKeys.ExecutionsWrite }));
            await operation(services.GetRequiredService<IExecutionService>());
        }
        finally
        {
            tracker.Clear(executionId);
        }
    }

    /// <summary>
    /// Worker と同じく所有セッションを始め、実行の記録を書かずに終える（終端を見て何もしない work item と同じ）。
    /// </summary>
    /// <remarks>Worker と同じく、所有を手放すのはテナントの文脈を外した後にする（API のプロセスはテナントのクエリフィルタが有効）。</remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="workerId">所有を取る Worker の ID。</param>
    /// <returns>取った所有の世代と、セッションの間に Checkpoint の行があったか。</returns>
    private async Task<(long? Generation, bool SeededDuringSession)> RunOwnedSessionWithoutWritingAsync(
        Guid executionId,
        string workerId)
    {
        using var scope = Fixture.Factory!.Services.CreateScope();
        var services = scope.ServiceProvider;
        var executions = services.GetRequiredService<IExecutionService>();
        long? generation;
        using (services.GetRequiredService<ITenantContextAccessor>().SetContext(new TenantContextState(
                   ScenarioTenantIds.DefaultTenantId,
                   "default",
                   PrincipalId: null,
                   TenantLifecycle.Active,
                   new HashSet<string>(StringComparer.Ordinal) { WellKnownPermissionKeys.ExecutionsWrite })))
        {
            generation = await executions.BeginOwnedSessionAsync(
                executionId,
                workerId,
                TimeSpan.FromMinutes(5),
                CancellationToken.None);
        }

        bool seeded;
        await using (var db = CreateDbContext())
        {
            seeded = await db.ExecutionCheckpoints.AnyAsync(x => x.ExecutionId == executionId);
        }

        await executions.EndOwnedSessionAsync(executionId, CancellationToken.None);
        return (generation, seeded);
    }

    /// <summary>実行の状態と、書かれた監査イベントの種別を読む。</summary>
    private async Task<(string Status, IReadOnlyList<string> EventTypes)> ReadExecutionOutcomeAsync(Guid executionId)
    {
        await using var db = CreateDbContext();
        var status = await db.Executions
            .IgnoreQueryFilters()
            .Where(x => x.ExecutionId == executionId)
            .Select(x => x.Status)
            .SingleAsync();
        var eventTypes = await db.EventStore
            .IgnoreQueryFilters()
            .Where(x => x.ExecutionId == executionId)
            .OrderBy(x => x.Seq)
            .Select(x => x.Type)
            .ToListAsync();
        return (status, eventTypes);
    }

    private static ExecutionCheckpointDocument NewSeed(Guid executionId) =>
        new()
        {
            ExecutionId = executionId,
            CheckpointJson = "{}",
            SchemaVersion = 1,
            UpdatedAt = DateTime.UtcNow
        };

    /// <summary>定義・版・実行を入れる。世代を渡したときは、所有の行（Checkpoint は <c>{}</c>）も入れる。</summary>
    private async Task<Guid> SeedExecutionAsync(
        string? ownerWorkerId = null,
        DateTime? leaseUntil = null,
        long? ownerGeneration = null)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var tenantId = ScenarioTenantIds.DefaultTenantId;
        var now = DateTime.UtcNow;
        var projectId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        await using var db = CreateDbContext();
        db.Projects.Add(new ProjectRow
        {
            ProjectId = projectId,
            TenantId = tenantId,
            Slug = $"ownership-{suffix}",
            DisplayName = $"ownership-{suffix}",
            CreatedAt = now
        });
        db.Definitions.Add(new DefinitionRow
        {
            DefinitionId = definitionId,
            TenantId = tenantId,
            ProjectId = projectId,
            Slug = DefinitionSlug.FromName(definitionId, $"ownership-{suffix}"),
            Name = $"ownership-{suffix}",
            LatestVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        });
        db.DefinitionVersions.Add(new DefinitionVersionRow
        {
            DefinitionVersionId = versionId,
            DefinitionId = definitionId,
            Version = 1,
            SourceYaml = "x",
            CompiledJson = "{}",
            CreatedAt = now
        });
        db.Executions.Add(new ExecutionRow
        {
            ExecutionId = executionId,
            TenantId = tenantId,
            DefinitionId = definitionId,
            DefinitionVersionId = versionId,
            Status = "Running",
            StartedAt = now,
            UpdatedAt = now,
            CancelRequested = false,
        });
        if (ownerGeneration is { } generation)
        {
            db.ExecutionCheckpoints.Add(new ExecutionCheckpointDocument
            {
                ExecutionId = executionId,
                CheckpointJson = "{}",
                SchemaVersion = 1,
                UpdatedAt = now,
                OwnerWorkerId = ownerWorkerId,
                LeaseUntil = leaseUntil,
                OwnerGeneration = generation
            });
        }

        await db.SaveChangesAsync();
        return executionId;
    }

    private async Task<ExecutionCheckpointDocument> ReadCheckpointAsync(Guid executionId)
    {
        await using var db = CreateDbContext();
        return await db.ExecutionCheckpoints.AsNoTracking().SingleAsync(x => x.ExecutionId == executionId);
    }

    private CoreDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<CoreDbContext>().UseNpgsql(Fixture.ConnectionString).Options);
}
