using Microsoft.EntityFrameworkCore;

namespace Statevia.Infrastructure.Persistence.Repositories;

/// <summary><see cref="ICommandDedupRepository"/> の EF Core 実装。<c>command_dedup</c> を読み書きする。</summary>
internal sealed class CommandDedupRepository : ICommandDedupRepository
{
    /// <inheritdoc />
    public Task<CommandDedupRow?> FindValidAsync(
        ICoreUnitOfWork uow,
        string dedupKey,
        DateTime utcNow,
        CancellationToken ct) =>
        uow.GetDb().CommandDedup.AsNoTracking()
            .FirstOrDefaultAsync(x => x.DedupKey == dedupKey && x.ExpiresAt > utcNow, ct);

    /// <inheritdoc />
    public Task<CommandDedupRow?> FindValidConflictingRequestHashAsync(
        ICoreUnitOfWork uow,
        string tenantKey,
        string endpoint,
        string idempotencyKey,
        string requestHash,
        DateTime utcNow,
        CancellationToken ct)
    {
        var tenantPrefix = $"{tenantKey}|";
        return uow.GetDb().CommandDedup.AsNoTracking()
            .Where(x =>
                x.ExpiresAt > utcNow
                && x.Endpoint == endpoint
                && x.IdempotencyKey == idempotencyKey
                && x.DedupKey.StartsWith(tenantPrefix)
                && (x.RequestHash == null || x.RequestHash != requestHash))
            .FirstOrDefaultAsync(ct);
    }

    /// <inheritdoc />
    /// <remarks>期限切れの削除は、同じキーの要求が同時に来ても 1 つだけが通るように、更新ではなく削除と追加に分ける。</remarks>
    public async Task SaveAsync(ICoreUnitOfWork uow, CommandDedupRow row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        var db = uow.GetDb();
        await db.CommandDedup
            .Where(x => x.DedupKey == row.DedupKey && x.ExpiresAt <= row.CreatedAt)
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        db.CommandDedup.Add(row);
    }
}
