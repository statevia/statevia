using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Statevia.Service.Api.Tests.Infrastructure;

/// <summary>冪等キーの記録をメモリに持つ <see cref="ICommandDedupRepository"/>。</summary>
internal sealed class InMemoryCommandDedupRepository : ICommandDedupRepository
{
    public List<CommandDedupRow> Rows { get; } = [];

    /// <summary>次の 1 回の読み取りだけ、記録を見つけない（確かめた直後に、別の Worker が先にコミットした場面）。</summary>
    public bool HideFromNextRead { get; set; }

    public Task<CommandDedupRow?> FindValidAsync(
        ICoreUnitOfWork uow, string dedupKey, DateTime utcNow, CancellationToken ct) =>
        Task.FromResult(TakeHidden()
            ? null
            : Rows.FirstOrDefault(row => row.DedupKey == dedupKey && row.ExpiresAt > utcNow));

    /// <summary>true のとき、保存が記録を残さずに一意制約違反になる（冪等キー以外の制約に当たった場面）。</summary>
    public bool ViolateOtherConstraint { get; set; }

    private bool TakeHidden()
    {
        var hidden = HideFromNextRead;
        HideFromNextRead = false;
        return hidden;
    }

    public Task<CommandDedupRow?> FindValidConflictingRequestHashAsync(
        ICoreUnitOfWork uow,
        string tenantKey,
        string endpoint,
        string idempotencyKey,
        string requestHash,
        DateTime utcNow,
        CancellationToken ct) => throw new NotSupportedException();

    public Task SaveAsync(ICoreUnitOfWork uow, CommandDedupRow row, CancellationToken ct)
    {
        Rows.RemoveAll(existing => existing.DedupKey == row.DedupKey && existing.ExpiresAt <= row.CreatedAt);
        if (ViolateOtherConstraint || Rows.Exists(existing => existing.DedupKey == row.DedupKey))
            throw new DbUpdateException("duplicate", new SqliteException("UNIQUE constraint failed", 19));

        Rows.Add(row);
        return Task.CompletedTask;
    }

    public Task<int> DeleteExpiredAsync(ICoreUnitOfWork uow, DateTime utcNow, int limit, CancellationToken ct) =>
        throw new NotSupportedException();
}
