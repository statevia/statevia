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
/// <para>Actor と対象の表示名は、1 ページ分の ID を名前の種類ごとにまとめて 1 クエリずつで引く（N+1 にしない）。</para>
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

        var displayNames = await LoadDisplayNamesAsync(db, tenantId, rows, cancellationToken).ConfigureAwait(false);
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
    /// ページ内の Actor と対象の表示名を、読んだ時点の値で引く。名前の種類ごとに 1 クエリで、ページ全体をまとめて引く（N+1 にしない）。
    /// 削除済み・無効の Principal も名前は返す（記録の読み手には誰だったかが要る）。行が消えた対象（削除したアクションバインディングなど）は引けない。
    /// </summary>
    private static async Task<IReadOnlyDictionary<DisplayNameKey, string>> LoadDisplayNamesAsync(
        CoreDbContext db,
        Guid tenantId,
        IReadOnlyList<AuditRecordRow> rows,
        CancellationToken cancellationToken)
    {
        var idsByKind = rows
            .SelectMany(row => new[] { ActorNameKey(row), TargetNameKey(row) })
            .OfType<DisplayNameKey>()
            .Distinct()
            .GroupBy(key => key.Kind, key => key.Id)
            .ToDictionary(group => group.Key, group => group.ToArray());

        var names = new Dictionary<DisplayNameKey, string>();
        foreach (var (kind, ids) in idsByKind)
        {
            var resolved = await LoadNamesOfKindAsync(db, tenantId, kind, ids, cancellationToken).ConfigureAwait(false);
            foreach (var (id, name) in resolved)
                names[new DisplayNameKey(kind, id)] = name;
        }

        return names;
    }

    /// <summary>名前の種類 1 つについて、ID から今の名前を引く。テナントで絞る。</summary>
    private static Task<Dictionary<Guid, string>> LoadNamesOfKindAsync(
        CoreDbContext db,
        Guid tenantId,
        DisplayNameKind kind,
        Guid[] ids,
        CancellationToken cancellationToken) =>
        kind switch
        {
            DisplayNameKind.Principal => db.Principals.AsNoTracking()
                .Where(principal => principal.TenantId == tenantId && ids.Contains(principal.PrincipalId))
                .ToDictionaryAsync(principal => principal.PrincipalId, principal => principal.DisplayName, cancellationToken),
            DisplayNameKind.User => (
                    from link in db.UserPrincipals.AsNoTracking()
                    join principal in db.Principals.AsNoTracking() on link.PrincipalId equals principal.PrincipalId
                    where principal.TenantId == tenantId && ids.Contains(link.UserId)
                    select new { link.UserId, principal.DisplayName })
                .ToDictionaryAsync(row => row.UserId, row => row.DisplayName, cancellationToken),
            DisplayNameKind.ApiKey => (
                    from key in db.ApiKeys.AsNoTracking()
                    join principal in db.Principals.AsNoTracking() on key.PrincipalId equals principal.PrincipalId
                    where key.TenantId == tenantId && ids.Contains(key.ApiKeyId)
                    select new { key.ApiKeyId, principal.DisplayName })
                .ToDictionaryAsync(row => row.ApiKeyId, row => row.DisplayName, cancellationToken),
            DisplayNameKind.Group => db.Groups.AsNoTracking()
                .Where(group => group.TenantId == tenantId && ids.Contains(group.GroupId))
                .ToDictionaryAsync(group => group.GroupId, group => group.Name, cancellationToken),
            DisplayNameKind.ServiceAccount => db.ServiceAccounts.AsNoTracking()
                .Where(account => account.TenantId == tenantId && ids.Contains(account.ServiceAccountId))
                .ToDictionaryAsync(account => account.ServiceAccountId, account => account.Name, cancellationToken),
            DisplayNameKind.ActionBinding => db.TenantActionBindings.AsNoTracking()
                .Where(binding => binding.TenantId == tenantId && ids.Contains(binding.BindingId))
                .ToDictionaryAsync(binding => binding.BindingId, binding => binding.Name, cancellationToken),
            DisplayNameKind.Project => db.Projects.AsNoTracking()
                .Where(project => project.TenantId == tenantId && ids.Contains(project.ProjectId))
                .ToDictionaryAsync(project => project.ProjectId, project => project.DisplayName, cancellationToken),
            DisplayNameKind.Schedule => db.ExecutionSchedules.AsNoTracking()
                .Where(schedule => schedule.TenantId == tenantId && ids.Contains(schedule.ScheduleId))
                .ToDictionaryAsync(schedule => schedule.ScheduleId, schedule => schedule.Name, cancellationToken),
            DisplayNameKind.Definition => db.Definitions.AsNoTracking()
                .Where(definition => definition.TenantId == tenantId && ids.Contains(definition.DefinitionId))
                .ToDictionaryAsync(definition => definition.DefinitionId, definition => definition.Name, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown display name kind."),
        };

    /// <summary>
    /// Actor の名前の引き先。user / service_account は Principal ID、scheduler はスケジュール ID。
    /// それ以外の種類と、ID が GUID として読めないときは引かない。
    /// </summary>
    private static DisplayNameKey? ActorNameKey(AuditRecordRow row) =>
        Guid.TryParse(row.ActorId, out var id)
            ? row.ActorKind switch
            {
                AuditActorKinds.User or AuditActorKinds.ServiceAccount => new DisplayNameKey(DisplayNameKind.Principal, id),
                AuditActorKinds.Scheduler => new DisplayNameKey(DisplayNameKind.Schedule, id),
                _ => null,
            }
            : null;

    /// <summary>
    /// 対象の名前の引き先。対象の ID は種類ごとの主キー（user はユーザー ID、service_account は ServiceAccount ID で、Principal ID ではない）。
    /// 名前を持たない種類（notification_smtp）と、ID が GUID として読めないときは引かない。
    /// </summary>
    private static DisplayNameKey? TargetNameKey(AuditRecordRow row)
    {
        if (!Guid.TryParse(row.TargetId, out var id))
            return null;

        DisplayNameKind? kind = row.TargetKind switch
        {
            AuditTargetKinds.User => DisplayNameKind.User,
            AuditTargetKinds.Group => DisplayNameKind.Group,
            AuditTargetKinds.ApiKey => DisplayNameKind.ApiKey,
            AuditTargetKinds.ServiceAccount => DisplayNameKind.ServiceAccount,
            AuditTargetKinds.ActionBinding => DisplayNameKind.ActionBinding,
            AuditTargetKinds.Project => DisplayNameKind.Project,
            AuditTargetKinds.Schedule => DisplayNameKind.Schedule,
            AuditTargetKinds.Definition => DisplayNameKind.Definition,
            _ => null,
        };
        return kind is { } resolved ? new DisplayNameKey(resolved, id) : null;
    }

    private static string? LookupName(IReadOnlyDictionary<DisplayNameKey, string> names, DisplayNameKey? key) =>
        key is { } resolved && names.TryGetValue(resolved, out var name) ? name : null;

    private static AuditRecordResponse ToResponse(AuditRecordRow row, IReadOnlyDictionary<DisplayNameKey, string> displayNames) =>
        new()
        {
            AuditRecordId = row.AuditRecordId,
            Seq = row.Seq,
            OccurredAt = DateTime.SpecifyKind(row.OccurredAt, DateTimeKind.Utc),
            ActorKind = row.ActorKind,
            ActorId = row.ActorId,
            ActorDisplayName = LookupName(displayNames, ActorNameKey(row)),
            CorrelationId = row.CorrelationId,
            Operation = row.Operation,
            TargetKind = row.TargetKind,
            TargetId = row.TargetId,
            TargetDisplayName = LookupName(displayNames, TargetNameKey(row)),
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

    /// <summary>表示名を引く先のテーブル。</summary>
    private enum DisplayNameKind
    {
        Principal,
        User,
        ApiKey,
        Group,
        ServiceAccount,
        ActionBinding,
        Project,
        Schedule,
        Definition,
    }

    /// <summary>表示名を引く先と ID の組。</summary>
    private readonly record struct DisplayNameKey(DisplayNameKind Kind, Guid Id);
}
