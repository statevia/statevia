using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Infrastructure;
using Statevia.Core.Application.Limits;
using Statevia.Core.Engine.Definition.Validation;

namespace Statevia.Core.Application.Services;

/// <summary>ワークフロー定義の登録・更新・一覧・取得・検証。</summary>
/// <remarks>
/// <para>作成は <c>projectId</c> 必須。<c>default</c> へは落とさない。Publisher 以上を <see cref="IProjectAuthorizationService"/> で要求する。</para>
/// <para>一覧の project 可視性は Repository の DB フィルタ（Reader）に委譲する。任意の <c>projectId</c> はその中でさらに絞る。取得と一覧は、所属のあと実行リソース許可でさらに絞る。空の許可は所属の範囲を狭めない。</para>
/// <para>
/// 作成と復元は、Project の認可のあと、テナントの論理削除していない定義の件数をテナント上限（ソフトリミット）の
/// <c>tenant.definitions</c> と比べる。達していれば保存せず <see cref="TenantLimitExceededException"/> で拒否する。
/// 作成は表示用 ID の採番より前、復元は削除済みの確認のあと slug の重複の確認より前に比べる。版の公開と削除は件数を見ない。
/// </para>
/// <para><see cref="ValidateAsync"/> は catalog へ保存せず、create / publish と同じコンパイル写像だけを使う。</para>
/// <para>
/// 作成・版の公開・削除・復元は、同じトランザクションで監査記録（<c>definition.created</c> /
/// <c>definition.version_published</c> / <c>definition.deleted</c> / <c>definition.restored</c>）を書く。
/// 定義 YAML の本体は残さず、版番号と版 ID だけを残す。既に削除済みの削除（冪等成功）は変更が無いので書かない。
/// </para>
/// </remarks>
internal sealed class DefinitionService : IDefinitionService
{
    private readonly IDisplayIdService _displayIds;
    private readonly IDisplayIdWriteService _displayIdWrites;
    private readonly IDefinitionCompilerService _compiler;
    private readonly IDefinitionRepository _definitions;
    private readonly IProjectRepository _projects;
    private readonly IProjectAuthorizationService _projectAuth;
    private readonly ITenantContextAccessor _tenantContext;
    private readonly IRuntimePermissionAuthorization _runtimeAuth;
    private readonly IIdGenerator _idGenerator;
    private readonly ICoreTransactionExecutor _executor;
    private readonly PrincipalResourceGrantAuthorization _resourceGrants;
    private readonly IExecutionSummaryRepository _executionSummaries;
    private readonly IAuditContext _auditContext;
    private readonly IAuditRecordWriter _auditWriter;
    private readonly TenantResourceLimitGuard _resourceLimits;

    /// <summary>新しいインスタンスを初期化する。</summary>
    /// <param name="displayIds">表示用 ID の解決と採番に使うサービス。<see cref="IDisplayIdWriteService"/> も実装していること。</param>
    /// <param name="compiler">定義の YAML をコンパイル・検証するサービス。</param>
    /// <param name="definitions">定義のリポジトリ。</param>
    /// <param name="projects">プロジェクトのリポジトリ。</param>
    /// <param name="projectAuth">プロジェクトへのアクセスを認可するサービス。</param>
    /// <param name="tenantContext">現在のテナント文脈。</param>
    /// <param name="runtimeAuth">権限キーで認可するポート。</param>
    /// <param name="idGenerator">ID を採番するジェネレーター。</param>
    /// <param name="executor">トランザクションの実行器。</param>
    /// <param name="resourceGrants">Principal のリソース許可を評価する認可。</param>
    /// <param name="executionSummaries">一覧に付ける最後の実行の読み取り。</param>
    /// <param name="auditContext">監査記録のテナント・Actor・相関 ID。</param>
    /// <param name="auditWriter">監査記録を同じトランザクションに載せる。</param>
    /// <param name="resourceLimits">作成件数とテナント上限の比較。</param>
    /// <exception cref="InvalidOperationException"><paramref name="displayIds"/> が <see cref="IDisplayIdWriteService"/> を実装していないとき。</exception>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell",
        "S107:Methods should not have too many parameters",
        Justification = "DI による明示的コンストラクタ注入。")]
    public DefinitionService(
        IDisplayIdService displayIds,
        IDefinitionCompilerService compiler,
        IDefinitionRepository definitions,
        IProjectRepository projects,
        IProjectAuthorizationService projectAuth,
        ITenantContextAccessor tenantContext,
        IRuntimePermissionAuthorization runtimeAuth,
        IIdGenerator idGenerator,
        ICoreTransactionExecutor executor,
        PrincipalResourceGrantAuthorization resourceGrants,
        IExecutionSummaryRepository executionSummaries,
        IAuditContext auditContext,
        IAuditRecordWriter auditWriter,
        TenantResourceLimitGuard resourceLimits)
    {
        _displayIds = displayIds;
        _displayIdWrites = displayIds as IDisplayIdWriteService
            ?? throw new InvalidOperationException("IDisplayIdService must implement IDisplayIdWriteService.");
        _compiler = compiler;
        _definitions = definitions;
        _projects = projects;
        _projectAuth = projectAuth;
        _tenantContext = tenantContext;
        _runtimeAuth = runtimeAuth;
        _idGenerator = idGenerator;
        _executor = executor;
        _resourceGrants = resourceGrants;
        _executionSummaries = executionSummaries;
        _auditContext = auditContext;
        _auditWriter = auditWriter;
        _resourceLimits = resourceLimits;
    }

    /// <inheritdoc />
    public async Task<DefinitionResponse> CreateAsync(CreateDefinitionRequest request, CancellationToken ct)
    {
        await EnsureDefinitionsWriteAsync(ct).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(request);

        var projectId = request.ProjectId!.Value;
        var tenantId = _tenantContext.GetRequiredTenantId();
        var compiledJson = CompileOrThrow(request.Name, request.Yaml, tenantId).CompiledJson;
        var id = _idGenerator.NewSequentialGuid();
        var versionId = _idGenerator.NewSequentialGuid();

        return await _executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                var project = await _projects
                    .GetInTenantAsync(uow, tenantId, projectId, innerCt)
                    .ConfigureAwait(false);
                if (project is null)
                    throw new NotFoundException(ProjectAuthorizationMessages.ProjectNotFound);

                await _projectAuth
                    .EnsureCanPublishAsync(uow, tenantId, project.ProjectId, innerCt)
                    .ConfigureAwait(false);
                await EnsureBelowDefinitionLimitAsync(uow, tenantId, innerCt).ConfigureAwait(false);

                var displayId = await _displayIdWrites
                    .AllocateAsync(uow, DisplayIdResourceTypes.Definition, id, innerCt)
                    .ConfigureAwait(false);

                var now = DateTime.UtcNow;
                var definition = new DefinitionRow
                {
                    DefinitionId = id,
                    TenantId = tenantId,
                    ProjectId = project.ProjectId,
                    Slug = DefinitionSlug.FromName(id, request.Name),
                    Name = request.Name,
                    LatestVersion = 1,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                var version = new DefinitionVersionRow
                {
                    DefinitionVersionId = versionId,
                    DefinitionId = id,
                    Version = 1,
                    SourceYaml = request.Yaml,
                    CompiledJson = compiledJson,
                    CreatedAt = now
                };
                await _definitions.AddWithInitialVersionAsync(uow, definition, version, innerCt).ConfigureAwait(false);
                await AppendAuditAsync(
                        uow,
                        AuditOperations.DefinitionCreated,
                        id,
                        project.ProjectId,
                        new { name = request.Name, version = 1, definitionVersionId = versionId },
                        innerCt)
                    .ConfigureAwait(false);

                return new DefinitionResponse
                {
                    DisplayId = displayId,
                    ResourceId = id,
                    Name = request.Name,
                    ProjectId = project.ProjectId,
                    LatestVersion = 1,
                    CreatedAt = now,
                    UpdatedAt = now
                };
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ValidateDefinitionResponse> ValidateAsync(
        ValidateDefinitionRequest request,
        CancellationToken ct)
    {
        await EnsureDefinitionsWriteAsync(ct).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(request);

        var tenantId = _tenantContext.GetRequiredTenantId();
        var requestName = string.IsNullOrWhiteSpace(request.Name) ? string.Empty : request.Name.Trim();
        var compiledName = CompileOrThrow(requestName, request.Yaml, tenantId).CompiledName;
        var effectiveName = requestName.Length > 0
            ? requestName
            : compiledName.Trim();
        if (effectiveName.Length == 0)
        {
            throw new ApiValidationException(
                DefinitionValidationMessages.ValidationFailed,
                new[] { new { message = "Definition name is required.", field = "name" } });
        }

        return new ValidateDefinitionResponse
        {
            Valid = true,
            Name = effectiveName
        };
    }

    /// <inheritdoc />
    /// <remarks>最後の実行は、定義のページを取った後に 1 回の読み取りでまとめて取る（N+1 にしない）。ページが空なら読まない。</remarks>
    public async Task<PagedResult<DefinitionListItemResponse>> ListPagedAsync(
        DefinitionListPageQuery query,
        CancellationToken ct)
    {
        await EnsureDefinitionsReadAsync(ct).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(query);

        var tenantId = _tenantContext.GetRequiredTenantId();
        var principalId = _tenantContext.GetRequiredPrincipalId();

        return await _executor.ExecuteReadOnlyAsync(
            async (uow, innerCt) =>
            {
                var (total, pairs) = await _definitions
                    .ListWithDisplayIdsPageAsync(uow, tenantId, principalId, query, innerCt)
                    .ConfigureAwait(false);
                var definitionIds = pairs.ConvertAll(p => p.Detail.Definition.DefinitionId);
                var latestExecutions = await _executionSummaries
                    .ListLatestRootByDefinitionIdsAsync(uow, tenantId, definitionIds, innerCt)
                    .ConfigureAwait(false);
                var items = pairs.ConvertAll(p => ToListItem(
                    p.Detail,
                    p.DisplayId,
                    query.IncludeDeleted,
                    latestExecutions.GetValueOrDefault(p.Detail.Definition.DefinitionId)));

                return new PagedResult<DefinitionListItemResponse>
                {
                    Items = items,
                    TotalCount = total,
                    Offset = query.Page.Offset,
                    Limit = query.Page.Limit,
                    HasMore = query.Page.Offset + items.Count < total
                };
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>定義を取得する。所属のあと、実行リソース許可を評価する。</summary>
    /// <param name="idOrUuid">表示 ID または定義 UUID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>YAML を含む定義。</returns>
    /// <exception cref="NotFoundException">定義が無い、または Project 未所属のとき。</exception>
    /// <exception cref="ForbiddenException">許可集合に含まれないとき。コードは <c>RESOURCE_GRANT_DENIED</c>。</exception>
    public async Task<DefinitionResponse> GetAsync(string idOrUuid, CancellationToken ct)
    {
        await EnsureDefinitionsReadAsync(ct).ConfigureAwait(false);

        var uuid = await _displayIds.ResolveAsync(DisplayIdResourceTypes.Definition, idOrUuid, ct).ConfigureAwait(false);
        if (uuid is null)
            throw new NotFoundException(DefinitionValidationMessages.NotFound);

        var tenantId = _tenantContext.GetRequiredTenantId();
        return await _executor.ExecuteReadOnlyAsync(
            async (uow, innerCt) =>
            {
                var detail = await _definitions
                    .GetLatestForApiAsync(uow, tenantId, uuid.Value, innerCt)
                    .ConfigureAwait(false);
                if (detail is null)
                    throw new NotFoundException(DefinitionValidationMessages.NotFound);

                await _projectAuth
                    .EnsureCanReadAsync(uow, tenantId, detail.Definition.ProjectId, innerCt)
                    .ConfigureAwait(false);
                await _resourceGrants
                    .EnsureAsync(detail.Definition.ProjectId, detail.Definition.DefinitionId, innerCt)
                    .ConfigureAwait(false);

                var displayId = await _displayIds.GetDisplayIdAsync(DisplayIdResourceTypes.Definition, idOrUuid, innerCt)
                    .ConfigureAwait(false);
                return ToResponse(detail, displayId, includeYaml: true);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<DefinitionResponse> UpdateAsync(
        string idOrUuid,
        UpdateDefinitionRequest request,
        CancellationToken ct)
    {
        await EnsureDefinitionsWriteAsync(ct).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(request);

        var uuid = await _displayIds.ResolveAsync(DisplayIdResourceTypes.Definition, idOrUuid, ct).ConfigureAwait(false);
        if (uuid is null)
            throw new NotFoundException(DefinitionValidationMessages.NotFound);

        var tenantId = _tenantContext.GetRequiredTenantId();
        var compiledJson = CompileOrThrow(request.Name, request.Yaml, tenantId).CompiledJson;
        var newVersionId = _idGenerator.NewSequentialGuid();

        return await _executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                var active = await RequireActiveDefinitionAsync(uow, tenantId, uuid.Value, innerCt).ConfigureAwait(false);
                await _projectAuth
                    .EnsureCanPublishAsync(uow, tenantId, active.ProjectId, innerCt)
                    .ConfigureAwait(false);

                var detail = await _definitions
                    .PublishVersionAsync(
                        uow,
                        new DefinitionVersionPublishCommand(
                            tenantId,
                            uuid.Value,
                            request.Name,
                            request.Yaml,
                            compiledJson,
                            newVersionId),
                        innerCt)
                    .ConfigureAwait(false);
                if (detail is null)
                    throw new NotFoundException(DefinitionValidationMessages.NotFound);

                await AppendAuditAsync(
                        uow,
                        AuditOperations.DefinitionVersionPublished,
                        uuid.Value,
                        active.ProjectId,
                        new
                        {
                            name = detail.Definition.Name,
                            version = detail.Version.Version,
                            definitionVersionId = detail.Version.DefinitionVersionId
                        },
                        innerCt)
                    .ConfigureAwait(false);

                var displayId = await _displayIds.GetDisplayIdAsync(DisplayIdResourceTypes.Definition, idOrUuid, innerCt)
                    .ConfigureAwait(false);
                return ToResponse(detail, displayId, includeYaml: true);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string idOrUuid, CancellationToken ct)
    {
        await EnsureDefinitionsWriteAsync(ct).ConfigureAwait(false);

        var uuid = await _displayIds.ResolveAsync(DisplayIdResourceTypes.Definition, idOrUuid, ct).ConfigureAwait(false);
        if (uuid is null)
            throw new NotFoundException(DefinitionValidationMessages.NotFound);

        var tenantId = _tenantContext.GetRequiredTenantId();
        var deletedAt = DateTime.UtcNow;

        var outcome = await _executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                var projectId = await EnsureCanPublishOnDefinitionAsync(uow, tenantId, uuid.Value, innerCt)
                    .ConfigureAwait(false);
                var deleteOutcome = await _definitions.SoftDeleteAsync(uow, tenantId, uuid.Value, deletedAt, innerCt)
                    .ConfigureAwait(false);
                if (deleteOutcome == DefinitionSoftDeleteOutcome.Deleted)
                {
                    await AppendAuditAsync(uow, AuditOperations.DefinitionDeleted, uuid.Value, projectId, payload: null, innerCt)
                        .ConfigureAwait(false);
                }

                return deleteOutcome;
            },
            ct).ConfigureAwait(false);

        if (outcome == DefinitionSoftDeleteOutcome.NotFound)
            throw new NotFoundException(DefinitionValidationMessages.NotFound);
    }

    /// <inheritdoc />
    public async Task<DefinitionResponse> RestoreAsync(string idOrUuid, CancellationToken ct)
    {
        await EnsureDefinitionsWriteAsync(ct).ConfigureAwait(false);

        var uuid = await _displayIds.ResolveAsync(DisplayIdResourceTypes.Definition, idOrUuid, ct).ConfigureAwait(false);
        if (uuid is null)
            throw new NotFoundException(DefinitionValidationMessages.NotFound);

        var tenantId = _tenantContext.GetRequiredTenantId();

        try
        {
            // SaveChanges は ExecuteReadCommittedAsync 内でコールバック後に走るため、
            // slug 部分 UNIQUE 違反の DbUpdateException はここで捕捉する。
            return await _executor.ExecuteReadCommittedAsync(
                async (uow, innerCt) =>
                {
                    var projectId = await EnsureCanPublishOnDefinitionAsync(uow, tenantId, uuid.Value, innerCt)
                        .ConfigureAwait(false);

                    var deleted = await RequireDeletedDefinitionAsync(uow, tenantId, uuid.Value, innerCt)
                        .ConfigureAwait(false);
                    await EnsureBelowDefinitionLimitAsync(uow, tenantId, innerCt).ConfigureAwait(false);

                    if (await _definitions.ExistsActiveSlugInProjectAsync(
                            uow,
                            deleted.ProjectId,
                            deleted.Slug,
                            deleted.DefinitionId,
                            innerCt).ConfigureAwait(false))
                    {
                        throw new ApiValidationException(
                            DefinitionValidationMessages.SlugConflict,
                            new[] { new { message = DefinitionValidationMessages.SlugConflict, field = "slug" } });
                    }

                    // RestoreAsync は追跡エンティティから詳細を返す（SaveChanges 前の AsNoTracking 再取得は不可）。
                    var detail = await _definitions.RestoreAsync(uow, tenantId, uuid.Value, innerCt)
                        .ConfigureAwait(false);
                    if (detail is null)
                        throw new NotFoundException(DefinitionValidationMessages.NotFound);

                    await AppendAuditAsync(
                            uow,
                            AuditOperations.DefinitionRestored,
                            uuid.Value,
                            projectId,
                            new { name = detail.Definition.Name },
                            innerCt)
                        .ConfigureAwait(false);

                    var displayId = await _displayIds
                        .GetDisplayIdAsync(DisplayIdResourceTypes.Definition, idOrUuid, innerCt)
                        .ConfigureAwait(false);
                    return ToResponse(detail, displayId, includeYaml: true);
                },
                ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (EventDeliveryRetryPolicy.IsUniqueConstraintViolation(ex))
        {
            throw new ApiValidationException(
                DefinitionValidationMessages.SlugConflict,
                new[] { new { message = DefinitionValidationMessages.SlugConflict, field = "slug" } },
                ex);
        }
    }

    private async Task<DefinitionRow> RequireActiveDefinitionAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        Guid definitionId,
        CancellationToken ct)
    {
        var definition = await _definitions.GetLatestForMutationAsync(uow, tenantId, definitionId, ct)
            .ConfigureAwait(false);
        if (definition is null)
            throw new NotFoundException(DefinitionValidationMessages.NotFound);

        return definition;
    }

    /// <summary>definition の project に Publisher 以上を要求する。論理削除済みも含む。無ければ NotFound。</summary>
    /// <summary>定義の Project で publisher 以上を求める。論理削除済みの定義も所属 Project で判定する。</summary>
    /// <returns>定義が属する Project ID。</returns>
    private async Task<Guid> EnsureCanPublishOnDefinitionAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        Guid definitionId,
        CancellationToken ct)
    {
        var projectId = await _definitions.ResolveProjectIdAsync(uow, tenantId, definitionId, ct)
            .ConfigureAwait(false);
        if (projectId is null)
        {
            var deleted = await _definitions.GetDeletedCatalogEntryAsync(uow, tenantId, definitionId, ct)
                .ConfigureAwait(false);
            projectId = deleted?.ProjectId;
        }

        if (projectId is null)
            throw new NotFoundException(DefinitionValidationMessages.NotFound);

        await _projectAuth.EnsureCanPublishAsync(uow, tenantId, projectId.Value, ct).ConfigureAwait(false);
        return projectId.Value;
    }

    /// <summary>テナントの論理削除していない定義の件数が、<c>tenant.definitions</c> の実効値より少ないことを要求する。</summary>
    /// <exception cref="TenantLimitExceededException">件数が実効値以上のとき。</exception>
    private async Task EnsureBelowDefinitionLimitAsync(ICoreUnitOfWork uow, Guid tenantId, CancellationToken ct)
    {
        var definitionCount = await _definitions.CountActiveInTenantAsync(uow, tenantId, ct).ConfigureAwait(false);
        _resourceLimits.EnsureBelowLimit(tenantId, TenantLimitCatalog.TenantDefinitions, definitionCount);
    }

    /// <summary>定義を対象にした監査記録を同じトランザクションに載せる。</summary>
    private async Task AppendAuditAsync(
        ICoreUnitOfWork uow,
        string operation,
        Guid definitionId,
        Guid projectId,
        object? payload,
        CancellationToken ct)
    {
        var record = await _auditContext
            .CreateRecordAsync(
                new AuditEntry(operation, AuditTargetKinds.Definition, definitionId.ToString("D"), payload, projectId),
                ct)
            .ConfigureAwait(false);
        _auditWriter.Append(uow, record);
    }

    private async Task<DefinitionRow> RequireDeletedDefinitionAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        Guid definitionId,
        CancellationToken ct)
    {
        var definition = await _definitions.GetDeletedCatalogEntryAsync(uow, tenantId, definitionId, ct)
            .ConfigureAwait(false);
        if (definition is null)
        {
            var active = await _definitions.GetLatestForMutationAsync(uow, tenantId, definitionId, ct)
                .ConfigureAwait(false);
            if (active is not null)
                throw new StateConflictException(DefinitionValidationMessages.NotDeleted);

            throw new NotFoundException(DefinitionValidationMessages.NotFound);
        }

        return definition;
    }

    private Task EnsureDefinitionsReadAsync(CancellationToken ct) =>
        _runtimeAuth.EnsurePermissionAsync(RuntimePermissionRequirements.DefinitionsRead, ct);

    private Task EnsureDefinitionsWriteAsync(CancellationToken ct) =>
        _runtimeAuth.EnsurePermissionAsync(RuntimePermissionRequirements.DefinitionsWrite, ct);

    /// <summary>create / publish / validate 共通のコンパイルと 422 写像。</summary>
    /// <param name="name">コンパイラへ渡す定義名。未指定は空文字。</param>
    /// <param name="yaml">定義 YAML。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <returns>コンパイル結果の名前と JSON。</returns>
    /// <exception cref="ApiValidationException">コンパイルまたはスキーマ検証の失敗。</exception>
    private (string CompiledName, string CompiledJson) CompileOrThrow(string name, string yaml, Guid tenantId)
    {
        try
        {
            var (compiled, compiledJson) = _compiler.ValidateAndCompile(name, yaml, tenantId);
            return (compiled.Name, compiledJson);
        }
        catch (ActionInputSchemaValidationException ex)
        {
            throw new ApiValidationException(
                DefinitionValidationMessages.ValidationFailed,
                MapActionInputValidationDetails(ex),
                ex);
        }
        catch (DefinitionValidationException ex)
        {
            throw new ApiValidationException(
                DefinitionValidationMessages.ValidationFailed,
                MapDefinitionValidationDetails(ex),
                ex);
        }
        catch (ArgumentException ex)
        {
            throw new ApiValidationException(DefinitionValidationMessages.ValidationFailed, new[]
            {
                new { message = ex.Message, field = "yaml" }
            }, ex);
        }
    }

    /// <summary>input schema の検証エラーを 422 details へ写す。件数の上限で省いたときは、末尾にその旨を 1 件足す。</summary>
    /// <param name="ex">input schema の検証例外。</param>
    /// <returns>details 配列。</returns>
    private static object[] MapActionInputValidationDetails(ActionInputSchemaValidationException ex) =>
        ex.Errors
            .Select(error => (object)new
            {
                message = error.Message,
                field = "yaml",
                state = error.State,
                actionId = error.ActionId,
                jsonPath = error.JsonPath,
            })
            .Concat(ex.IsTruncated ? [ToDetail(DefinitionValidator.TruncationNotice)] : [])
            .ToArray();

    /// <summary>Engine 検証のルール単位 <c>code</c> を 422 details へ写す。</summary>
    /// <param name="ex">定義検証例外。</param>
    /// <returns>details 配列。</returns>
    private static object[] MapDefinitionValidationDetails(DefinitionValidationException ex) =>
        ex.Issues
            .Select(ToDetail)
            .ToArray();

    private static object ToDetail(ValidationIssue issue) =>
        new
        {
            code = issue.RuleId,
            message = issue.Message,
            field = "yaml",
            state = issue.StateName,
        };

    private static DefinitionListItemResponse ToListItem(
        DefinitionDetail detail,
        string? displayId,
        bool includeDeletedAt,
        LatestRootExecution? latestExecution) =>
        new()
        {
            DisplayId = displayId ?? detail.Definition.DefinitionId.ToString(),
            ResourceId = detail.Definition.DefinitionId,
            Name = detail.Definition.Name,
            ProjectId = detail.Definition.ProjectId,
            LatestVersion = detail.Definition.LatestVersion,
            CreatedAt = detail.Definition.CreatedAt,
            UpdatedAt = detail.Definition.UpdatedAt,
            DeletedAt = includeDeletedAt ? detail.Definition.DeletedAt : null,
            LastExecution = latestExecution is null
                ? null
                : new DefinitionLastExecutionResponse
                {
                    DisplayId = latestExecution.DisplayId ?? latestExecution.ExecutionId.ToString(),
                    Status = ExecutionStatusMapper.ToContract(latestExecution.Status),
                    StartedAt = latestExecution.StartedAt,
                    UpdatedAt = latestExecution.UpdatedAt,
                    Waiting = latestExecution.Waiting
                }
        };

    private static DefinitionResponse ToResponse(
        DefinitionDetail detail,
        string? displayId,
        bool includeYaml = false) =>
        new()
        {
            DisplayId = displayId ?? detail.Definition.DefinitionId.ToString(),
            ResourceId = detail.Definition.DefinitionId,
            Name = detail.Definition.Name,
            ProjectId = detail.Definition.ProjectId,
            LatestVersion = detail.Definition.LatestVersion,
            CreatedAt = detail.Definition.CreatedAt,
            UpdatedAt = detail.Definition.UpdatedAt,
            Yaml = includeYaml ? detail.Version.SourceYaml : null
        };
}
