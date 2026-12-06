using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Infrastructure.Persistence;
using Statevia.Service.Api.Contracts.Admin;

namespace Statevia.Service.Api.Services;

/// <summary>Principal リソース許可の読取と、昇格を拒んだ一括置換。</summary>
/// <remarks>
/// <para><see cref="TenantAdministrationService"/> がテナント管理者と対象 Principal を確認したあとで呼ぶ。</para>
/// <para>他テナントや未登録の project / 定義は 404。</para>
/// <para>
/// 許可を付ける対象 Principal が executor 以上で所属していない project とその定義は 422 で保存しない。
/// 実行は所属と許可の両方を要求するため、所属の外へ付けた許可は何も通さない行になるからである。
/// 操作する管理者自身の所属は問わない（未所属の project にも付けられる）。
/// </para>
/// <para>
/// 件数の上限は、呼び出しテナントのテナント上限の実効値（<see cref="TenantLimitCatalog.PrincipalGrantProjects"/> / <see cref="TenantLimitCatalog.PrincipalGrantDefinitions"/>）で、Principal ごとに数える。
/// 超えた置換は保存しない。空配列は件数上限に関わらず受け付ける。上限を下げても保存済みの許可は消さず、次の置換で超えていれば拒否する。
/// 実効値はプロセス内のスナップショット（<see cref="ITenantLimitResolver"/>）から読む。上書きを変えてから約 30 秒（スナップショットの再読込の間隔と読み直しの時間）が過ぎれば、DB が応答している限り、次の置換から新しい上限で判定する。
/// </para>
/// </remarks>
/// <param name="dbFactory">定義のテナント一致を見るためのコンテキスト。</param>
/// <param name="grants">許可の正本。</param>
/// <param name="projects">project の存在と、対象 Principal の所属ロールの参照。</param>
/// <param name="executor">認可読み取りのトランザクション。</param>
/// <param name="auditContext">置き換えの監査記録の組み立て。</param>
/// <param name="limits">許可件数のテナント上限の実効値。</param>
internal sealed class PrincipalResourceGrantAdminService(
    IDbContextFactory<CoreDbContext> dbFactory,
    IPrincipalResourceGrantStore grants,
    IProjectRepository projects,
    ICoreTransactionExecutor executor,
    IAuditContext auditContext,
    ITenantLimitResolver limits)
{
    /// <summary>当該 Principal の許可を種別ごとに返す。</summary>
    /// <param name="principalId">対象 Principal。</param>
    /// <param name="cancellationToken">キャンセル。</param>
    /// <returns>行が無い種別は空配列。</returns>
    public async Task<PrincipalResourceGrantsDto> GetAsync(
        Guid principalId,
        CancellationToken cancellationToken)
    {
        var rows = await grants.ListAsync(principalId, cancellationToken).ConfigureAwait(false);
        return ToDto(rows);
    }

    /// <summary>両種別を検証してから一括置換し、置換後を返す。</summary>
    /// <param name="tenantId">呼び出しテナント。</param>
    /// <param name="principalId">対象 Principal。</param>
    /// <param name="request">残す ID。空配列はその種別を消す。</param>
    /// <param name="auditTarget">監査記録の対象（ユーザーか ServiceAccount と、その ID）。</param>
    /// <param name="cancellationToken">キャンセル。</param>
    /// <returns>置換後の許可。</returns>
    /// <remarks>置き換えの前後の ID を監査記録に残し、置き換えと同じトランザクションで書く。</remarks>
    /// <exception cref="ApiValidationException">配列の省略、空 GUID、テナントの実効件数の超過、対象 Principal が executor 未満。</exception>
    /// <exception cref="NotFoundException">project または定義が当該テナントに無いとき。</exception>
    public async Task<PrincipalResourceGrantsDto> ReplaceAsync(
        Guid tenantId,
        Guid principalId,
        ReplacePrincipalResourceGrantsRequest request,
        ResourceGrantAuditTarget auditTarget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(auditTarget);
        var projectIds = Normalize(request.ProjectIds, "projectIds", ResolveMaxCount(tenantId, TenantLimitCatalog.PrincipalGrantProjects));
        var definitionIds = Normalize(request.DefinitionIds, "definitionIds", ResolveMaxCount(tenantId, TenantLimitCatalog.PrincipalGrantDefinitions));

        foreach (var projectId in projectIds)
            await EnsureProjectExecutableAsync(tenantId, principalId, projectId, cancellationToken).ConfigureAwait(false);

        await EnsureDefinitionsExecutableAsync(tenantId, principalId, definitionIds, cancellationToken).ConfigureAwait(false);
        var before = await GetAsync(principalId, cancellationToken).ConfigureAwait(false);
        var auditRecord = await auditContext
            .CreateRecordAsync(
                new AuditEntry(
                    AuditOperations.ResourceGrantsReplaced,
                    auditTarget.TargetKind,
                    auditTarget.SubjectId.ToString("D"),
                    new
                    {
                        principalId,
                        projectIds = new AuditValueChange(before.ProjectIds, projectIds),
                        definitionIds = new AuditValueChange(before.DefinitionIds, definitionIds)
                    }),
                cancellationToken)
            .ConfigureAwait(false);
        await grants.ReplaceAsync(principalId, projectIds, definitionIds, auditRecord, cancellationToken).ConfigureAwait(false);
        return await GetAsync(principalId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>許可件数のキーの、テナントの実効値を件数として返す。</summary>
    /// <remarks>許可件数のキーは整数の種類で、上書きは CLI が整数だけを通すので、実効値は整数になる。デプロイ既定が必ずある（無ければコード絶対天井）ので、実効値が無いのは実装の誤り。</remarks>
    private int ResolveMaxCount(Guid tenantId, TenantLimitKey key) =>
        limits.Resolve(tenantId, key).Value is { } value
            ? decimal.ToInt32(value)
            : throw new InvalidOperationException($"{key.Name} has no effective value.");

    /// <summary>空 GUID を拒み、重複を除いた件数が上限以内であることを要求する。</summary>
    private static Guid[] Normalize(IReadOnlyList<Guid>? ids, string fieldName, int maxCount)
    {
        if (ids is null)
            throw new ApiValidationException($"{fieldName} is required.");
        if (ids.Contains(Guid.Empty))
            throw new ApiValidationException($"{fieldName} must not contain an empty id.");

        var distinct = ids.Distinct().ToArray();
        if (distinct.Length > maxCount)
            throw new ApiValidationException($"{fieldName} exceeds the limit of {maxCount}.");
        return distinct;
    }

    /// <summary>当該テナントの未削除定義だけを受け、対象 Principal が各定義の project で executor 以上であることを要求する。</summary>
    private async Task EnsureDefinitionsExecutableAsync(
        Guid tenantId,
        Guid principalId,
        Guid[] definitionIds,
        CancellationToken cancellationToken)
    {
        if (definitionIds.Length == 0)
            return;

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.Definitions
            .AsNoTracking()
            .Where(row => definitionIds.Contains(row.DefinitionId) && row.TenantId == tenantId && row.DeletedAt == null)
            .Select(row => new { row.DefinitionId, row.ProjectId })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var foundIds = rows.Select(row => row.DefinitionId).ToHashSet();
        if (definitionIds.Any(id => !foundIds.Contains(id)))
            throw new NotFoundException("Definition not found.");

        foreach (var projectId in rows.Select(row => row.ProjectId).Distinct())
            await EnsureProjectExecutableAsync(tenantId, principalId, projectId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>未登録と他テナントは 404。対象 Principal が未所属または executor 未満なら 422。</summary>
    /// <param name="tenantId">呼び出しテナント。</param>
    /// <param name="principalId">許可を付ける対象 Principal。操作する管理者ではない。</param>
    /// <param name="projectId">検証する project。</param>
    /// <param name="cancellationToken">キャンセル。</param>
    private Task EnsureProjectExecutableAsync(
        Guid tenantId,
        Guid principalId,
        Guid projectId,
        CancellationToken cancellationToken) =>
        executor.ExecuteReadOnlyAsync(
            async (uow, innerCt) =>
            {
                if (!await projects.ExistsInTenantAsync(uow, tenantId, projectId, innerCt).ConfigureAwait(false))
                    throw new NotFoundException("Project not found.");

                var role = await projects
                    .ResolveEffectiveRoleAsync(uow, tenantId, principalId, projectId, innerCt)
                    .ConfigureAwait(false);
                if (role is not { } effectiveRole
                    || !ProjectAccessRolePolicy.MeetsMinimum(effectiveRole, ProjectAccessRole.Executor))
                    throw new ApiValidationException($"Project {projectId:D} is not executable for this principal.");
            },
            cancellationToken);

    private static PrincipalResourceGrantsDto ToDto(IReadOnlyList<PrincipalResourceGrantRow> rows) =>
        new()
        {
            ProjectIds = rows
                .Where(row => row.ResourceKind == PrincipalResourceGrantKinds.Project)
                .Select(row => row.ResourceId)
                .ToArray(),
            DefinitionIds = rows
                .Where(row => row.ResourceKind == PrincipalResourceGrantKinds.Definition)
                .Select(row => row.ResourceId)
                .ToArray()
        };
}

/// <summary>実行リソース許可の置き換えを監査記録に残すときの対象。</summary>
/// <param name="TargetKind"><see cref="AuditTargetKinds.User"/> か <see cref="AuditTargetKinds.ServiceAccount"/>。</param>
/// <param name="SubjectId">ユーザー ID か ServiceAccount ID（Principal ID ではない）。</param>
internal sealed record ResourceGrantAuditTarget(string TargetKind, Guid SubjectId);
