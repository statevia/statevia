using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Limits;

namespace Statevia.Core.Application.Services;

/// <summary>テナント内 Project の所属一覧・取得・作成・部分更新。</summary>
/// <remarks>
/// <para>一覧・取得は呼び出し元 Principal のメンバー行に限定する。未所属は 404。</para>
/// <para>作成は <c>projects.create</c>。作成者を <c>admin</c> で同一トランザクションに挿入する。</para>
/// <para>
/// 作成は、権限の確認のあと、slug の重複の確認より前に、テナントの Project の件数をテナント上限（ソフトリミット）の
/// <c>tenant.projects</c> と比べる。達していれば保存せず <see cref="TenantLimitExceededException"/> で拒否する。
/// 更新と所属の変更は件数を見ない。
/// </para>
/// <para>PATCH は <c>project.admin</c> のみ（tenant.admin は注入しない）。DELETE は提供しない。</para>
/// <para>
/// 作成・更新・所属の変更は、同じトランザクションで監査記録（<c>project.created</c> / <c>project.updated</c> /
/// <c>project.member_set</c> / <c>project.member_removed</c>）を書く。対象と Project ID はどちらも Project。
/// </para>
/// </remarks>
/// <param name="projects">projects / project_accesses 永続化。</param>
/// <param name="projectAuth">Project ロール認可。</param>
/// <param name="tenantContext">現在テナント・Principal。</param>
/// <param name="runtimeAuth">Runtime permission（作成時の <c>projects.create</c>）。</param>
/// <param name="idGenerator">Project UUID 生成。</param>
/// <param name="executor">コア DB トランザクション。</param>
/// <param name="tenantAdmin">テナント管理者判定（メンバー break-glass と全件一覧）。</param>
/// <param name="logger">メンバー変更のログ。</param>
/// <param name="auditContext">監査記録のテナント・Actor・相関 ID。</param>
/// <param name="auditWriter">監査記録を同じトランザクションに載せる。</param>
/// <param name="resourceLimits">作成件数とテナント上限の比較。</param>
[SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
internal sealed class ProjectService(
    IProjectRepository projects,
    IProjectAuthorizationService projectAuth,
    ITenantContextAccessor tenantContext,
    IRuntimePermissionAuthorization runtimeAuth,
    IIdGenerator idGenerator,
    ICoreTransactionExecutor executor,
    ITenantAdminAuthorization tenantAdmin,
    ILogger<ProjectService> logger,
    IAuditContext auditContext,
    IAuditRecordWriter auditWriter,
    TenantResourceLimitGuard resourceLimits) : IProjectService
{
    /// <inheritdoc />
    public Task<IReadOnlyList<ProjectResponse>> ListAsync(CancellationToken ct)
    {
        var tenantId = tenantContext.GetRequiredTenantId();
        var principalId = tenantContext.GetRequiredPrincipalId();

        return executor.ExecuteReadOnlyAsync(
            async (uow, innerCt) =>
            {
                var rows = await projects
                    .ListMembershipAsync(uow, tenantId, principalId, innerCt)
                    .ConfigureAwait(false);
                return (IReadOnlyList<ProjectResponse>)rows
                    .Select(row => ToResponse(row.Project, row.Role))
                    .ToList();
            },
            ct);
    }

    /// <inheritdoc />
    public Task<ProjectResponse> GetAsync(Guid projectId, CancellationToken ct)
    {
        var tenantId = tenantContext.GetRequiredTenantId();
        var principalId = tenantContext.GetRequiredPrincipalId();

        return executor.ExecuteReadOnlyAsync(
            async (uow, innerCt) =>
            {
                await projectAuth
                    .EnsureCanReadAsync(uow, tenantId, projectId, innerCt)
                    .ConfigureAwait(false);

                var project = await projects
                    .GetInTenantAsync(uow, tenantId, projectId, innerCt)
                    .ConfigureAwait(false);
                if (project is null)
                    throw new NotFoundException(ProjectAuthorizationMessages.ProjectNotFound);

                var role = await RequireEffectiveRoleAsync(uow, tenantId, principalId, projectId, innerCt)
                    .ConfigureAwait(false);
                return ToResponse(project, role);
            },
            ct);
    }

    /// <inheritdoc />
    public async Task<ProjectResponse> CreateAsync(CreateProjectRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await runtimeAuth
            .EnsurePermissionAsync(RuntimePermissionRequirements.ProjectsCreate, ct)
            .ConfigureAwait(false);

        var tenantId = tenantContext.GetRequiredTenantId();
        var principalId = tenantContext.GetRequiredPrincipalId();
        var slug = request.Slug.Trim();
        var displayName = request.DisplayName.Trim();
        var description = NormalizeOptionalText(request.Description ?? string.Empty);
        var projectId = idGenerator.NewSequentialGuid();
        var now = DateTime.UtcNow;

        return await executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                var projectCount = await projects
                    .CountInTenantAsync(uow, tenantId, innerCt)
                    .ConfigureAwait(false);
                resourceLimits.EnsureBelowLimit(tenantId, TenantLimitCatalog.TenantProjects, projectCount);

                if (await projects
                        .ExistsSlugInTenantAsync(uow, tenantId, slug, excludingProjectId: null, innerCt)
                        .ConfigureAwait(false))
                {
                    throw new ApiValidationException(
                        "slug must be unique in the tenant.",
                        new { field = "slug" });
                }

                var project = new ProjectRow
                {
                    ProjectId = projectId,
                    TenantId = tenantId,
                    Slug = slug,
                    DisplayName = displayName,
                    Description = description,
                    CreatedAt = now
                };
                await projects.AddAsync(uow, project, innerCt).ConfigureAwait(false);
                await projects
                    .GrantAccessAsync(uow, projectId, principalId, ProjectAccessRole.Admin, innerCt)
                    .ConfigureAwait(false);
                await AppendAuditAsync(
                        uow,
                        AuditOperations.ProjectCreated,
                        projectId,
                        new { slug, displayName },
                        innerCt)
                    .ConfigureAwait(false);

                return ToResponse(project, ProjectAccessRole.Admin);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<ProjectResponse> UpdateAsync(Guid projectId, UpdateProjectRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var tenantId = tenantContext.GetRequiredTenantId();
        var principalId = tenantContext.GetRequiredPrincipalId();

        return executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                await projectAuth
                    .EnsureCanAdminAsync(uow, tenantId, projectId, innerCt)
                    .ConfigureAwait(false);

                var project = await RequireProjectForUpdateAsync(uow, tenantId, projectId, innerCt)
                    .ConfigureAwait(false);
                var before = new ProjectAuditSnapshot(project.Slug, project.DisplayName, project.Description);
                await ApplyPartialUpdateAsync(uow, tenantId, project, request, innerCt)
                    .ConfigureAwait(false);
                await AppendAuditAsync(
                        uow,
                        AuditOperations.ProjectUpdated,
                        projectId,
                        new { changes = BuildUpdateChanges(before, project) },
                        innerCt)
                    .ConfigureAwait(false);
                var role = await RequireEffectiveRoleAsync(uow, tenantId, principalId, projectId, innerCt)
                    .ConfigureAwait(false);
                return ToResponse(project, role);
            },
            ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ProjectMemberResponse>> ListMembersAsync(Guid projectId, CancellationToken ct)
    {
        var tenantId = tenantContext.GetRequiredTenantId();
        return executor.ExecuteReadOnlyAsync(
            async (uow, innerCt) =>
            {
                await projectAuth
                    .EnsureCanManageMembersAsync(uow, tenantId, projectId, innerCt)
                    .ConfigureAwait(false);
                var members = await projects
                    .ListMemberDetailsAsync(uow, tenantId, projectId, innerCt)
                    .ConfigureAwait(false);
                return (IReadOnlyList<ProjectMemberResponse>)members
                    .Select(member => new ProjectMemberResponse
                    {
                        PrincipalId = member.PrincipalId,
                        DisplayName = member.DisplayName,
                        Kind = ToMemberKind(member.PrincipalType),
                        Role = ProjectAccessRolePolicy.ToStorageValue(member.Role),
                        CreatedAt = member.CreatedAt
                    })
                    .ToList();
            },
            ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ProjectGrantCandidateResponse>> ListGrantCandidatesAsync(
        Guid projectId,
        CancellationToken ct)
    {
        var tenantId = tenantContext.GetRequiredTenantId();
        return executor.ExecuteReadOnlyAsync(
            async (uow, innerCt) =>
            {
                await projectAuth
                    .EnsureCanManageMembersAsync(uow, tenantId, projectId, innerCt)
                    .ConfigureAwait(false);
                var candidates = await projects
                    .ListGrantCandidatesAsync(uow, tenantId, innerCt)
                    .ConfigureAwait(false);
                return (IReadOnlyList<ProjectGrantCandidateResponse>)candidates
                    .Select(candidate => new ProjectGrantCandidateResponse
                    {
                        PrincipalId = candidate.PrincipalId,
                        DisplayName = candidate.DisplayName,
                        Kind = ToMemberKind(candidate.PrincipalType)
                    })
                    .ToList();
            },
            ct);
    }

    /// <inheritdoc />
    public Task UpsertMemberAsync(
        Guid projectId,
        Guid principalId,
        UpsertProjectMemberRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var role = ParseStorageRole(request.Role);
        var tenantId = tenantContext.GetRequiredTenantId();
        var actorPrincipalId = tenantContext.GetRequiredPrincipalId();

        return executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                await projectAuth
                    .EnsureCanManageMembersAsync(uow, tenantId, projectId, innerCt)
                    .ConfigureAwait(false);
                var current = await projects
                    .GetAccessForUpdateAsync(uow, projectId, principalId, innerCt)
                    .ConfigureAwait(false);
                await EnsureCanChangeLastAdminAsync(
                        uow, actorPrincipalId, projectId, current, role, innerCt)
                    .ConfigureAwait(false);
                // 所属の行は追跡されていて、Upsert が同じインスタンスのロールを書き換えるので、先に読んでおく。
                var roleBefore = ToStorageRoleOrNull(current);
                await projects
                    .UpsertAccessAsync(uow, projectId, principalId, role, innerCt)
                    .ConfigureAwait(false);
                await AppendAuditAsync(
                        uow,
                        AuditOperations.ProjectMemberSet,
                        projectId,
                        new
                        {
                            principalId,
                            role = new AuditValueChange(roleBefore, ProjectAccessRolePolicy.ToStorageValue(role))
                        },
                        innerCt)
                    .ConfigureAwait(false);
                logger.ProjectMemberUpserted(
                    actorPrincipalId,
                    projectId,
                    principalId,
                    ProjectAccessRolePolicy.ToStorageValue(role));
            },
            ct);
    }

    /// <inheritdoc />
    public Task RemoveMemberAsync(Guid projectId, Guid principalId, CancellationToken ct)
    {
        var tenantId = tenantContext.GetRequiredTenantId();
        var actorPrincipalId = tenantContext.GetRequiredPrincipalId();

        return executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                await projectAuth
                    .EnsureCanManageMembersAsync(uow, tenantId, projectId, innerCt)
                    .ConfigureAwait(false);
                var current = await projects
                    .GetAccessForUpdateAsync(uow, projectId, principalId, innerCt)
                    .ConfigureAwait(false);
                await EnsureCanChangeLastAdminAsync(
                        uow, actorPrincipalId, projectId, current, nextRole: null, innerCt)
                    .ConfigureAwait(false);
                var removed = await projects
                    .RemoveAccessAsync(uow, projectId, principalId, innerCt)
                    .ConfigureAwait(false);
                if (!removed)
                    throw new NotFoundException(ProjectAuthorizationMessages.ProjectNotFound);

                await AppendAuditAsync(
                        uow,
                        AuditOperations.ProjectMemberRemoved,
                        projectId,
                        new { principalId, role = ToStorageRoleOrNull(current) },
                        innerCt)
                    .ConfigureAwait(false);

                logger.ProjectMemberRemoved(actorPrincipalId, projectId, principalId);
            },
            ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProjectResponse>> ListAllForTenantAdminAsync(CancellationToken ct)
    {
        var tenantId = tenantContext.GetRequiredTenantId();
        var principalId = tenantContext.GetRequiredPrincipalId();
        if (!await tenantAdmin.IsTenantAdminAsync(principalId, ct).ConfigureAwait(false))
            throw new ForbiddenException("Tenant administrator required.", ApiErrorCodes.Forbidden);

        return await executor.ExecuteReadOnlyAsync(
            async (uow, innerCt) =>
            {
                var projectsInTenant = await projects
                    .ListInTenantAsync(uow, tenantId, innerCt)
                    .ConfigureAwait(false);
                var membership = await projects
                    .ListMembershipAsync(uow, tenantId, principalId, innerCt)
                    .ConfigureAwait(false);
                var roles = membership.ToDictionary(row => row.Project.ProjectId, row => row.Role);
                return (IReadOnlyList<ProjectResponse>)projectsInTenant
                    .Select(project => ToResponse(
                        project,
                        roles.TryGetValue(project.ProjectId, out var role) ? role : null))
                    .ToList();
            },
            ct).ConfigureAwait(false);
    }

    private async Task<ProjectRow> RequireProjectForUpdateAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        Guid projectId,
        CancellationToken ct)
    {
        var project = await projects
            .GetInTenantForUpdateAsync(uow, tenantId, projectId, ct)
            .ConfigureAwait(false);
        return project
            ?? throw new NotFoundException(ProjectAuthorizationMessages.ProjectNotFound);
    }

    private async Task<ProjectAccessRole> RequireEffectiveRoleAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        Guid principalId,
        Guid projectId,
        CancellationToken ct)
    {
        var role = await projects
            .ResolveEffectiveRoleAsync(uow, tenantId, principalId, projectId, ct)
            .ConfigureAwait(false);
        return role
            ?? throw new NotFoundException(ProjectAuthorizationMessages.ProjectNotFound);
    }

    private async Task ApplyPartialUpdateAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        ProjectRow project,
        UpdateProjectRequest request,
        CancellationToken ct)
    {
        if (request.DisplayName is { } displayNameRaw)
            project.DisplayName = displayNameRaw.Trim();

        if (request.Description is { } descriptionRaw)
            project.Description = NormalizeOptionalText(descriptionRaw);

        if (request.Slug is { } slugRaw)
            await ApplySlugUpdateAsync(uow, tenantId, project, slugRaw, ct).ConfigureAwait(false);
    }

    private async Task ApplySlugUpdateAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        ProjectRow project,
        string slugRaw,
        CancellationToken ct)
    {
        var slug = slugRaw.Trim();
        if (await projects
                .ExistsSlugInTenantAsync(uow, tenantId, slug, project.ProjectId, ct)
                .ConfigureAwait(false))
        {
            throw new ApiValidationException(
                "slug must be unique in the tenant.",
                new { field = "slug" });
        }

        project.Slug = slug;
    }

    /// <summary>PATCH で値が変わった項目だけ前後を入れる。</summary>
    private static Dictionary<string, AuditValueChange> BuildUpdateChanges(ProjectAuditSnapshot before, ProjectRow after)
    {
        var changes = new Dictionary<string, AuditValueChange>(StringComparer.Ordinal);
        if (!string.Equals(before.Slug, after.Slug, StringComparison.Ordinal))
            changes["slug"] = new AuditValueChange(before.Slug, after.Slug);

        if (!string.Equals(before.DisplayName, after.DisplayName, StringComparison.Ordinal))
            changes["displayName"] = new AuditValueChange(before.DisplayName, after.DisplayName);

        if (!string.Equals(before.Description, after.Description, StringComparison.Ordinal))
            changes["description"] = new AuditValueChange(before.Description, after.Description);

        return changes;
    }

    /// <summary>所属のロールを保存の値にする。所属が無ければ null。</summary>
    private static string? ToStorageRoleOrNull(ProjectAccessRow? access) =>
        access is null ? null : ProjectAccessRolePolicy.ToStorageValue(access.Role);

    /// <summary>Project を対象にした監査記録を同じトランザクションに載せる。</summary>
    private async Task AppendAuditAsync(
        ICoreUnitOfWork uow,
        string operation,
        Guid projectId,
        object payload,
        CancellationToken ct)
    {
        var record = await auditContext
            .CreateRecordAsync(
                new AuditEntry(operation, AuditTargetKinds.Project, projectId.ToString("D"), payload, projectId),
                ct)
            .ConfigureAwait(false);
        auditWriter.Append(uow, record);
    }

    private static string? NormalizeOptionalText(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// 最後の admin を外す、または admin 以外へ下げる操作は tenant.admin だけが通す。
    /// </summary>
    /// <param name="uow">トランザクション。</param>
    /// <param name="actorPrincipalId">操作する Principal。</param>
    /// <param name="projectId">Project。</param>
    /// <param name="current">対象の今の所属（行ロック済み）。無ければ null。</param>
    /// <param name="nextRole">変更後のロール。外すときは null。</param>
    /// <param name="ct">キャンセル。</param>
    private async Task EnsureCanChangeLastAdminAsync(
        ICoreUnitOfWork uow,
        Guid actorPrincipalId,
        Guid projectId,
        ProjectAccessRow? current,
        ProjectAccessRole? nextRole,
        CancellationToken ct)
    {
        if (nextRole is ProjectAccessRole.Admin)
            return;

        if (current is not { Role: ProjectAccessRole.Admin })
            return;

        var adminCount = await projects
            .CountByRoleAsync(uow, projectId, ProjectAccessRole.Admin, ct)
            .ConfigureAwait(false);
        if (adminCount > 1)
            return;

        if (await tenantAdmin.IsTenantAdminAsync(actorPrincipalId, ct).ConfigureAwait(false))
            return;

        throw new ApiValidationException(
            "The last project admin can only be removed by a tenant administrator.",
            new { field = "principalId" });
    }

    /// <summary>画面の種別。Principal の種別だけで決め、API キーの有無では変えない。</summary>
    private static string ToMemberKind(PrincipalType principalType) => principalType switch
    {
        PrincipalType.User => "user",
        PrincipalType.ServiceAccount => "serviceAccount",
        PrincipalType.System => "system",
        _ => throw new ArgumentOutOfRangeException(nameof(principalType), principalType, null)
    };

    private static ProjectAccessRole ParseStorageRole(string role)
    {
        var normalized = role.Trim();
        var matched = Enum.GetValues<ProjectAccessRole>()
            .Select(candidate => new
            {
                candidate,
                storage = ProjectAccessRolePolicy.ToStorageValue(candidate)
            })
            .FirstOrDefault(pair => pair.storage.Equals(normalized, StringComparison.Ordinal));
        if (matched is null)
        {
            throw new ApiValidationException(
                "role must be reader, executor, publisher, or admin.",
                new { field = "role" });
        }

        return matched.candidate;
    }

    private static ProjectResponse ToResponse(ProjectRow project, ProjectAccessRole? role) =>
        new()
        {
            ProjectId = project.ProjectId,
            Slug = project.Slug,
            DisplayName = project.DisplayName,
            Description = project.Description,
            CreatedAt = project.CreatedAt,
            Role = role is { } value ? ProjectAccessRolePolicy.ToStorageValue(value) : null
        };

    /// <summary>PATCH 前の Project の値（監査記録の変更前）。</summary>
    /// <param name="Slug">slug。</param>
    /// <param name="DisplayName">表示名。</param>
    /// <param name="Description">説明。</param>
    private readonly record struct ProjectAuditSnapshot(string Slug, string DisplayName, string? Description);
}
