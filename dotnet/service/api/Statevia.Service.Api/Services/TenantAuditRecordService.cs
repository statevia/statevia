using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Infrastructure.Persistence;
using Statevia.Service.Api.Contracts;
using Statevia.Service.Api.Contracts.Admin;

namespace Statevia.Service.Api.Services;

/// <summary>自テナントの監査記録（<c>audit_records</c>）をテナント管理者に読ませる。</summary>
/// <remarks>
/// <para>読めるのはテナント管理者だけで、外れたら 403（<c>FORBIDDEN</c>）。テナントは呼び出し元のテナント文脈で決め、引数では受けない。</para>
/// <para>並びは <c>seq</c> の降順だけ。<c>seq</c> はコミット順と一致しないため、同時に書かれた記録が一瞬欠けることがある。取りこぼし無く順に読む用途は監査投影が受け持つ。</para>
/// <para>読み取りは監査しない（監査記録を書かない）。</para>
/// </remarks>
public interface ITenantAuditRecordService
{
    /// <summary>自テナントの監査記録を、絞り込み条件で <c>seq</c> の降順にページで返す。</summary>
    /// <param name="callerPrincipalId">呼び出し元の Principal。</param>
    /// <param name="filter">検証済みの絞り込み条件。</param>
    /// <param name="page">ページ。</param>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>監査記録のページ。</returns>
    /// <exception cref="ForbiddenException">テナント管理者でないとき。</exception>
    Task<PagedResult<AuditRecordResponse>> ListAsync(
        Guid callerPrincipalId,
        AuditRecordListFilter filter,
        PageQuery page,
        CancellationToken cancellationToken);
}

/// <summary><see cref="ITenantAuditRecordService"/> の実装。</summary>
/// <remarks>
/// <para>テナントの query filter に加えて、テナント ID を明示の条件にも入れる（query filter が無効な構成でもテナントを跨がない）。</para>
/// <para>Actor の表示名は 1 ページ分の user / service_account の ID をまとめて、<c>principals</c> から 1 クエリで引く（N+1 にしない）。</para>
/// </remarks>
/// <param name="dbFactory">テナントフィルタ付きの DbContext。</param>
/// <param name="tenantContext">呼び出しテナント。</param>
/// <param name="tenantAdminAuthorization">テナント管理者判定。</param>
internal sealed class TenantAuditRecordService(
    IDbContextFactory<CoreDbContext> dbFactory,
    ITenantContextAccessor tenantContext,
    ITenantAdminAuthorization tenantAdminAuthorization) : ITenantAuditRecordService
{
    /// <inheritdoc />
    public async Task<PagedResult<AuditRecordResponse>> ListAsync(
        Guid callerPrincipalId,
        AuditRecordListFilter filter,
        PageQuery page,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(page);

        var tenantId = RequireTenantId();
        if (!await tenantAdminAuthorization.IsTenantAdminAsync(callerPrincipalId, cancellationToken).ConfigureAwait(false))
            throw new ForbiddenException("Tenant administrator required.", ApiErrorCodes.Forbidden);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = ApplyFilter(db.AuditRecords.AsNoTracking().Where(row => row.TenantId == tenantId), filter);

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var rows = await query
            .OrderByDescending(row => row.Seq)
            .Skip(page.Offset)
            .Take(page.Limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var displayNames = await LoadActorDisplayNamesAsync(db, tenantId, rows, cancellationToken).ConfigureAwait(false);
        return new PagedResult<AuditRecordResponse>
        {
            Items = rows.Select(row => ToResponse(row, displayNames)).ToArray(),
            TotalCount = totalCount,
            Offset = page.Offset,
            Limit = page.Limit,
            HasMore = page.Offset + rows.Count < totalCount,
        };
    }

    private static IQueryable<AuditRecordRow> ApplyFilter(IQueryable<AuditRecordRow> query, AuditRecordListFilter filter)
    {
        if (filter.Operations.Count > 0)
        {
            var operations = filter.Operations.ToArray();
            query = query.Where(row => operations.Contains(row.Operation));
        }

        if (filter.ActorId is { } actorId)
            query = query.Where(row => row.ActorId == actorId);
        if (filter.TargetKind is { } targetKind)
            query = query.Where(row => row.TargetKind == targetKind);
        if (filter.TargetId is { } targetId)
            query = query.Where(row => row.TargetId == targetId);
        if (filter.ProjectId is { } projectId)
            query = query.Where(row => row.ProjectId == projectId);
        if (filter.CorrelationId is { } correlationId)
            query = query.Where(row => row.CorrelationId == correlationId);
        if (filter.OccurredFrom is { } occurredFrom)
            query = query.Where(row => row.OccurredAt >= occurredFrom);
        if (filter.OccurredTo is { } occurredTo)
            query = query.Where(row => row.OccurredAt < occurredTo);
        return query;
    }

    /// <summary>
    /// ページ内の user / service_account の Actor の表示名を引く。ID が GUID として読めないものは引かない。
    /// 削除済み・無効の Principal も名前は返す（記録の読み手には誰だったかが要る）。
    /// </summary>
    private static async Task<IReadOnlyDictionary<Guid, string>> LoadActorDisplayNamesAsync(
        CoreDbContext db,
        Guid tenantId,
        IReadOnlyList<AuditRecordRow> rows,
        CancellationToken cancellationToken)
    {
        var principalIds = rows
            .Select(TryGetPrincipalId)
            .OfType<Guid>()
            .Distinct()
            .ToArray();
        if (principalIds.Length == 0)
            return new Dictionary<Guid, string>();

        return await db.Principals
            .AsNoTracking()
            .Where(principal => principal.TenantId == tenantId && principalIds.Contains(principal.PrincipalId))
            .ToDictionaryAsync(principal => principal.PrincipalId, principal => principal.DisplayName, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Actor が Principal（user / service_account）で、ID が GUID として読めるときだけ Principal ID を返す。</summary>
    private static Guid? TryGetPrincipalId(AuditRecordRow row) =>
        row.ActorKind switch
        {
            AuditActorKinds.User or AuditActorKinds.ServiceAccount when Guid.TryParse(row.ActorId, out var principalId) => principalId,
            _ => null,
        };

    private static AuditRecordResponse ToResponse(AuditRecordRow row, IReadOnlyDictionary<Guid, string> displayNames) =>
        new()
        {
            AuditRecordId = row.AuditRecordId,
            Seq = row.Seq,
            OccurredAt = DateTime.SpecifyKind(row.OccurredAt, DateTimeKind.Utc),
            ActorKind = row.ActorKind,
            ActorId = row.ActorId,
            ActorDisplayName = TryGetPrincipalId(row) is { } principalId && displayNames.TryGetValue(principalId, out var displayName)
                ? displayName
                : null,
            CorrelationId = row.CorrelationId,
            Operation = row.Operation,
            TargetKind = row.TargetKind,
            TargetId = row.TargetId,
            ProjectId = row.ProjectId,
            Payload = ParsePayload(row.PayloadJson),
            SchemaVersion = row.SchemaVersion,
        };

    private static JsonElement? ParsePayload(string? payloadJson)
    {
        if (payloadJson is null)
            return null;

        using var document = JsonDocument.Parse(payloadJson);
        return document.RootElement.Clone();
    }

    private Guid RequireTenantId() =>
        tenantContext.IsResolved && tenantContext.TenantId is { } tenantId
            ? tenantId
            : throw new UnauthorizedException("Authentication required.", ApiErrorCodes.Unauthorized);
}
