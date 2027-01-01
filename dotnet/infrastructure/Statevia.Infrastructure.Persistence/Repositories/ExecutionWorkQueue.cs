using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data;

namespace Statevia.Infrastructure.Persistence.Repositories;

/// <summary>PostgreSQL の行ロックを使用する永続実行ワークキュー。</summary>
/// <remarks>
/// 単独 DbContext で即コミットする API と、呼び出し側 <see cref="ICoreUnitOfWork"/> に参加する API を提供する。
/// Fork 子展開など原子性が必要な経路は後者を使う。
/// 所有 miss の <see cref="ReleaseWithoutCountingAttemptAsync"/> は claim 加算分の attempts を戻す。
/// 空の <see cref="ClaimAsync"/> は EXISTS のみで、UPDATE トランザクションを開かない。
/// </remarks>
internal sealed class ExecutionWorkQueue(IDbContextFactory<CoreDbContext> dbFactory) : IExecutionWorkQueue
{
    /// <inheritdoc />
    public Task EnqueueAsync(ExecutionWorkItemRow item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        return EnqueueManyAsync([item], ct);
    }

    /// <inheritdoc />
    public Task EnqueueAsync(ICoreUnitOfWork uow, ExecutionWorkItemRow item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        return EnqueueManyAsync(uow, [item], ct);
    }

    /// <inheritdoc />
    public async Task EnqueueManyAsync(IReadOnlyList<ExecutionWorkItemRow> items, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
            return;

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.ExecutionWorkItems.AddRange(items);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task EnqueueManyAsync(ICoreUnitOfWork uow, IReadOnlyList<ExecutionWorkItemRow> items, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(uow);
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
            return Task.CompletedTask;

        uow.GetDb().ExecutionWorkItems.AddRange(items);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ExecutionWorkItemRow>> ClaimAsync(
        string leaseOwner,
        DateTime utcNow,
        TimeSpan leaseDuration,
        int limit,
        IReadOnlyList<string>? kinds,
        CancellationToken ct) =>
        ClaimCoreAsync(leaseOwner, utcNow, leaseDuration, limit, kinds, executionIds: [], ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ExecutionWorkItemRow>> ClaimForExecutionsAsync(
        string leaseOwner,
        DateTime utcNow,
        TimeSpan leaseDuration,
        int limit,
        IReadOnlyList<string>? kinds,
        IReadOnlyCollection<Guid> executionIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(executionIds);

        // 共通処理は空を「絞らない」と読むので、ここで必ず戻る。
        if (executionIds.Count == 0)
            return [];

        return await ClaimCoreAsync(leaseOwner, utcNow, leaseDuration, limit, kinds, [.. executionIds], ct)
            .ConfigureAwait(false);
    }

    /// <summary>取得の共通処理。<paramref name="executionIds"/> が空なら実行で絞らない。</summary>
    private async Task<IReadOnlyList<ExecutionWorkItemRow>> ClaimCoreAsync(
        string leaseOwner,
        DateTime utcNow,
        TimeSpan leaseDuration,
        int limit,
        IReadOnlyList<string>? kinds,
        IReadOnlyList<Guid> executionIds,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        if (!await HasClaimableWorkAsync(db, leaseOwner, utcNow, kinds, executionIds, ct).ConfigureAwait(false))
            return [];

        var leaseUntil = utcNow.Add(leaseDuration);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
            .ConfigureAwait(false);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = BuildClaimSql(command, kinds, executionIds);
        AddParameter(command, "utcNow", utcNow);
        AddParameter(command, "limit", limit);
        AddParameter(command, "leaseOwner", leaseOwner);
        AddParameter(command, "leaseUntil", leaseUntil);

        var items = new List<ExecutionWorkItemRow>();
        // Npgsql は同一接続で Reader 開放中の Commit を拒否する（OperationInProgress）。
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            var leaseOwnerOrdinal = reader.GetOrdinal("lease_owner");
            var leaseUntilOrdinal = reader.GetOrdinal("lease_until");
            var actorKindOrdinal = reader.GetOrdinal("actor_kind");
            var actorIdOrdinal = reader.GetOrdinal("actor_id");
            var correlationIdOrdinal = reader.GetOrdinal("correlation_id");
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                items.Add(new ExecutionWorkItemRow
                {
                    WorkItemId = reader.GetGuid(reader.GetOrdinal("work_item_id")),
                    ExecutionId = reader.GetGuid(reader.GetOrdinal("execution_id")),
                    Kind = reader.GetString(reader.GetOrdinal("kind")),
                    Payload = reader.GetString(reader.GetOrdinal("payload")),
                    AvailableAt = reader.GetDateTime(reader.GetOrdinal("available_at")),
                    LeaseOwner = await reader.IsDBNullAsync(leaseOwnerOrdinal, ct).ConfigureAwait(false)
                        ? null
                        : reader.GetString(leaseOwnerOrdinal),
                    LeaseUntil = await reader.IsDBNullAsync(leaseUntilOrdinal, ct).ConfigureAwait(false)
                        ? null
                        : reader.GetDateTime(leaseUntilOrdinal),
                    Attempts = reader.GetInt32(reader.GetOrdinal("attempts")),
                    CreatedAt = reader.GetDateTime(reader.GetOrdinal("created_at")),
                    ActorKind = await reader.IsDBNullAsync(actorKindOrdinal, ct).ConfigureAwait(false)
                        ? null
                        : reader.GetString(actorKindOrdinal),
                    ActorId = await reader.IsDBNullAsync(actorIdOrdinal, ct).ConfigureAwait(false)
                        ? null
                        : reader.GetString(actorIdOrdinal),
                    CorrelationId = await reader.IsDBNullAsync(correlationIdOrdinal, ct).ConfigureAwait(false)
                        ? null
                        : reader.GetString(correlationIdOrdinal)
                });
            }
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return items;
    }

    /// <inheritdoc />
    public async Task<bool> RenewLeaseAsync(
        Guid workItemId,
        string leaseOwner,
        DateTime utcNow,
        TimeSpan leaseDuration,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);

        var leaseUntil = utcNow.Add(leaseDuration);
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var updated = await db.ExecutionWorkItems
            .Where(item => item.WorkItemId == workItemId && item.LeaseOwner == leaseOwner)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(item => item.LeaseUntil, leaseUntil),
                ct)
            .ConfigureAwait(false);
        return updated > 0;
    }

    /// <inheritdoc />
    public async Task CompleteAsync(Guid workItemId, string leaseOwner, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.ExecutionWorkItems
            .Where(item => item.WorkItemId == workItemId && item.LeaseOwner == leaseOwner)
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task CompleteIncompleteStartItemsAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(uow);
        var items = await uow.GetDb().ExecutionWorkItems
            .Where(item => item.ExecutionId == executionId && item.Kind == ExecutionWorkItemKinds.Start)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (items.Count == 0)
            return;

        uow.GetDb().ExecutionWorkItems.RemoveRange(items);
    }

    /// <inheritdoc />
    public Task ReleaseAsync(Guid workItemId, string leaseOwner, DateTime availableAt, CancellationToken ct) =>
        ReleaseCoreAsync(workItemId, leaseOwner, availableAt, decrementAttempts: false, ct);

    /// <summary>lease 解放の共通更新。所有 miss のときだけ attempts を 1 戻す。</summary>
    private async Task ReleaseCoreAsync(
        Guid workItemId,
        string leaseOwner,
        DateTime availableAt,
        bool decrementAttempts,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var query = db.ExecutionWorkItems.Where(item => item.WorkItemId == workItemId && item.LeaseOwner == leaseOwner);
        if (decrementAttempts)
        {
            await query
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(item => item.LeaseOwner, (string?)null)
                        .SetProperty(item => item.LeaseUntil, (DateTime?)null)
                        .SetProperty(item => item.AvailableAt, availableAt)
                        .SetProperty(item => item.Attempts, item => item.Attempts - 1),
                    ct)
                .ConfigureAwait(false);
            return;
        }

        await query
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.LeaseOwner, (string?)null)
                    .SetProperty(item => item.LeaseUntil, (DateTime?)null)
                    .SetProperty(item => item.AvailableAt, availableAt),
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task ReleaseWithoutCountingAttemptAsync(
        Guid workItemId,
        string leaseOwner,
        DateTime availableAt,
        CancellationToken ct) =>
        ReleaseCoreAsync(workItemId, leaseOwner, availableAt, decrementAttempts: true, ct);

    /// <inheritdoc />
    public async Task<int> EnqueueExpiredOwnershipRecoveriesAsync(
        DateTime nowUtc,
        int limit,
        CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        // mode=recovery の固定 JSON（camelCase）。C# 側で組み立ててパラメーター化する。
        const string recoveryPayload = """{"mode":"recovery"}""";

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
            .ConfigureAwait(false);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = """
            WITH expired AS (
                SELECT execution_id
                FROM execution_runtime_checkpoints
                WHERE owner_worker_id IS NOT NULL
                  AND lease_until IS NOT NULL
                  AND lease_until < @nowUtc
                ORDER BY lease_until, execution_id
                FOR UPDATE SKIP LOCKED
                LIMIT @limit
            ),
            bumped AS (
                UPDATE execution_runtime_checkpoints AS checkpoint
                SET owner_worker_id = NULL,
                    lease_until = NULL,
                    owner_generation = checkpoint.owner_generation + 1,
                    updated_at = @nowUtc
                FROM expired
                WHERE checkpoint.execution_id = expired.execution_id
                RETURNING checkpoint.execution_id
            ),
            inserted AS (
                INSERT INTO execution_work_items (
                    work_item_id,
                    execution_id,
                    kind,
                    payload,
                    available_at,
                    attempts,
                    created_at)
                SELECT gen_random_uuid(),
                       bumped.execution_id,
                       'Resume',
                       CAST(@payload AS jsonb),
                       @nowUtc,
                       0,
                       @nowUtc
                FROM bumped
                RETURNING execution_id
            )
            SELECT COUNT(*)::int
            FROM inserted;
            """;
        AddParameter(command, "nowUtc", nowUtc);
        AddParameter(command, "limit", limit);
        AddParameter(command, "payload", recoveryPayload);

        var scalar = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        var count = scalar is int value
            ? value
            : Convert.ToInt32(scalar, System.Globalization.CultureInfo.InvariantCulture);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return count;
    }

    /// <inheritdoc />
    public async Task<int> EnqueueExpiredDelayWaitResumesAsync(
        DateTime nowUtc,
        int limit,
        CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        // wait_kind は EF の string 変換と一致させる。eventName はプラットフォーム固定。
        const string delayWaitKind = nameof(ExecutionWaitKind.DelayWait);
        var eventName = ExecutionWaitEventNames.DelayCompleted;

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
            .ConfigureAwait(false);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = """
            WITH expired AS (
                SELECT execution_id, node_id
                FROM execution_waits
                WHERE wait_kind = @waitKind
                  AND expires_at IS NOT NULL
                  AND expires_at <= @nowUtc
                ORDER BY expires_at, execution_id, node_id
                FOR UPDATE SKIP LOCKED
                LIMIT @limit
            ),
            deleted AS (
                DELETE FROM execution_waits AS wait
                USING expired
                WHERE wait.execution_id = expired.execution_id
                  AND wait.node_id = expired.node_id
                RETURNING wait.execution_id, wait.node_id
            ),
            inserted AS (
                INSERT INTO execution_work_items (
                    work_item_id,
                    execution_id,
                    kind,
                    payload,
                    available_at,
                    attempts,
                    created_at)
                SELECT gen_random_uuid(),
                       deleted.execution_id,
                       'Resume',
                       jsonb_build_object(
                           'mode', 'event',
                           'nodeId', deleted.node_id,
                           'eventName', @eventName),
                       @nowUtc,
                       0,
                       @nowUtc
                FROM deleted
                RETURNING execution_id
            )
            SELECT COUNT(*)::int
            FROM inserted;
            """;
        AddParameter(command, "nowUtc", nowUtc);
        AddParameter(command, "limit", limit);
        AddParameter(command, "waitKind", delayWaitKind);
        AddParameter(command, "eventName", eventName);

        var scalar = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        var count = scalar is int value
            ? value
            : Convert.ToInt32(scalar, System.Globalization.CultureInfo.InvariantCulture);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return count;
    }

    /// <summary>
    /// 取得対象が 1 件でもあるか。書き込みトランザクションは開かない。
    /// </summary>
    /// <remarks>
    /// <c>FOR UPDATE</c> は付けない。真の直後に他 Worker が取るレースでは、後続 UPDATE が 0 行になり得る。
    /// </remarks>
    private static async Task<bool> HasClaimableWorkAsync(
        CoreDbContext db,
        string leaseOwner,
        DateTime utcNow,
        IReadOnlyList<string>? kinds,
        IReadOnlyList<Guid> executionIds,
        CancellationToken ct)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = BuildClaimableExistsSql(command, kinds, executionIds);
        AddParameter(command, "leaseOwner", leaseOwner);
        AddParameter(command, "utcNow", utcNow);
        var scalar = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return IsSqlTrue(scalar);
    }

    /// <summary>kind 許可リストがあるときだけ IN 句を足す。プレースホルダ名はインデックスのみ。</summary>
    private static string BuildKindFilterSql(IDbCommand command, IReadOnlyList<string>? kinds)
    {
        if (kinds is not { Count: > 0 })
            return string.Empty;

        var placeholders = new string[kinds.Count];
        for (var i = 0; i < kinds.Count; i++)
        {
            var name = "kind" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            placeholders[i] = "@" + name;
            AddParameter(command, name, kinds[i]);
        }

        return " AND kind IN (" + string.Join(", ", placeholders) + ")";
    }

    /// <summary>実行 ID の指定があるときだけ IN 句を足す。プレースホルダ名はインデックスのみ。</summary>
    private static string BuildExecutionFilterSql(IDbCommand command, IReadOnlyList<Guid> executionIds)
    {
        if (executionIds.Count == 0)
            return string.Empty;

        var placeholders = new string[executionIds.Count];
        for (var i = 0; i < executionIds.Count; i++)
        {
            var name = "executionId" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            placeholders[i] = "@" + name;
            AddParameter(command, name, executionIds[i]);
        }

        return " AND execution_id IN (" + string.Join(", ", placeholders) + ")";
    }

    /// <summary>ほかの Worker が有効な lease で所有している実行の再開を除く条件。</summary>
    /// <remarks>
    /// 再開を適用できるのは所有している Worker だけなので、ほかの Worker が取ると、戻すまでの間、所有者が取る機会を遅らせる。
    /// lease が切れれば、どの Worker も取れる。
    /// </remarks>
    private const string ResumeOwnedElsewhereFilterSql = $"""
         AND (kind <> '{ExecutionWorkItemKinds.Resume}' OR NOT EXISTS (
                SELECT 1
                FROM execution_runtime_checkpoints AS owned
                WHERE owned.execution_id = execution_work_items.execution_id
                  AND owned.owner_worker_id <> @leaseOwner
                  AND owned.lease_until > @utcNow))
        """;

    /// <summary>空 Claim 判定用。FOR UPDATE は付けない。</summary>
    private static string BuildClaimableExistsSql(
        IDbCommand command,
        IReadOnlyList<string>? kinds,
        IReadOnlyList<Guid> executionIds)
    {
        var filter = BuildKindFilterSql(command, kinds) + BuildExecutionFilterSql(command, executionIds) + ResumeOwnedElsewhereFilterSql;
        return """
            SELECT EXISTS (
                SELECT 1
                FROM execution_work_items
                WHERE available_at <= @utcNow
                  AND (lease_until IS NULL OR lease_until <= @utcNow)
            """ + filter + """
            )
            """;
    }

    /// <summary>取得（lease の設定）の SQL。kind と実行 ID の指定があるときだけ条件を足す。</summary>
    private static string BuildClaimSql(
        IDbCommand command,
        IReadOnlyList<string>? kinds,
        IReadOnlyList<Guid> executionIds)
    {
        var filter = BuildKindFilterSql(command, kinds) + BuildExecutionFilterSql(command, executionIds) + ResumeOwnedElsewhereFilterSql;
        return """
            WITH candidates AS (
                SELECT work_item_id
                FROM execution_work_items
                WHERE available_at <= @utcNow
                  AND (lease_until IS NULL OR lease_until <= @utcNow)
            """ + filter + """
                ORDER BY available_at, created_at, work_item_id
                FOR UPDATE SKIP LOCKED
                LIMIT @limit
            )
            UPDATE execution_work_items AS item
            SET lease_owner = @leaseOwner,
                lease_until = @leaseUntil,
                attempts = item.attempts + 1
            FROM candidates
            WHERE item.work_item_id = candidates.work_item_id
            RETURNING item.*;
            """;
    }

    /// <summary>PostgreSQL の bool と SQLite の 0/1 を真偽にそろえる。</summary>
    private static bool IsSqlTrue(object? scalar) =>
        scalar switch
        {
            null => false,
            System.DBNull => false,
            bool value => value,
            byte or sbyte or short or ushort or int or uint or long or ulong =>
                Convert.ToInt64(scalar, System.Globalization.CultureInfo.InvariantCulture) != 0,
            _ => Convert.ToBoolean(scalar, System.Globalization.CultureInfo.InvariantCulture)
        };

    /// <summary>DB コマンドへ値を安全にパラメーター追加する。</summary>
    private static void AddParameter(IDbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
