using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Limits;
using Statevia.Core.Application.Scheduling;
using System.Text.Json;

namespace Statevia.Core.Application.Services;

/// <summary>定期実行スケジュールの CRUD。定義 YAML は変更せず、SA も発行しない。</summary>
/// <remarks>
/// <para>読み取りは <c>executions.read</c> と、定義の Project での reader 以上の所属と実行リソース許可。所属外は不在と同じ 404。</para>
/// <para>書き込みは <c>executions.write</c> と、定義の Project での executor 以上。既存のスケジュールは、定義が論理削除されていても所属 Project で判定する。</para>
/// <para>
/// 保存後のスケジュールが有効な作成・更新と手動実行では、発火準備検査（定義が未削除、run-as が有効な ServiceAccount、
/// run-as の <c>executions.write</c>、run-as の所属、run-as の実行リソース許可）を行う。無効化と削除は run-as と定義の状態で止めない。
/// </para>
/// <para>他テナントの ID は 404。run-as は同一テナントの Active な ServiceAccount のみ。</para>
/// <para>
/// 作成は、認可・run-as の検査・名前の重複の確認・cron とタイムゾーンの検証のあと、保存の前に、テナントの削除していない定期実行の件数を
/// テナント上限（ソフトリミット）の <c>tenant.schedules</c> と比べる。達していれば保存せず
/// <see cref="TenantLimitExceededException"/> で拒否する。無効にした定期実行は数え、システムの定期実行は数えない。
/// 更新・無効化・削除・手動実行は件数を見ない。
/// </para>
/// <para>
/// 作成・更新・削除は、同じ保存で監査記録（<c>schedule.created</c> / <c>schedule.updated</c> / <c>schedule.deleted</c>）を書く。
/// 開始 input の本体は残さず、変えたときに名前だけを <c>changedFields</c> に残す。手動実行の記録は
/// <see cref="IExecutionScheduleDispatchService"/> が枠結果と同じトランザクションで書く。
/// </para>
/// </remarks>
/// <param name="schedules">スケジュールの永続化。</param>
/// <param name="authorization">実行認可。</param>
/// <param name="definitions">定義 ID / 版ピン解決。</param>
/// <param name="principals">run-as 検証。</param>
/// <param name="tenantContext">呼び出しテナント。</param>
/// <param name="ids">スケジュール ID 生成。</param>
/// <param name="dispatch">手動実行の Start。cron の next は更新しない。</param>
/// <param name="auditContext">監査記録のテナント・Actor・相関 ID。</param>
/// <param name="resourceLimits">作成件数とテナント上限の比較。</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
internal sealed class ExecutionScheduleService(
    IExecutionScheduleRepository schedules,
    ExecutionAuthorizationGuard authorization,
    ExecutionScheduleDefinitionResolver definitions,
    IPrincipalDataAccess principals,
    ITenantContextAccessor tenantContext,
    IIdGenerator ids,
    IExecutionScheduleDispatchService dispatch,
    IAuditContext auditContext,
    TenantResourceLimitGuard resourceLimits) : IExecutionScheduleService
{
    private const string ScheduleNotFound = "Schedule not found";
    private const string RunAsInvalid = "runAsPrincipalId must be an active ServiceAccount in the tenant.";
    private const string RunAsMissingPermission = "runAsPrincipalId must have the executions.write permission.";

    /// <summary>
    /// 422 の <c>details.reason</c>。所属の不足と同じ <c>field</c> になるため、直し方を分ける画面が機械的に読む値。
    /// </summary>
    private const string RunAsMissingPermissionReason = "missingExecutionsWrite";

    /// <inheritdoc />
    public async Task<IReadOnlyList<ExecutionScheduleListItemDto>> ListAsync(CancellationToken cancellationToken)
    {
        await authorization.EnsureExecutionsReadAsync(cancellationToken).ConfigureAwait(false);
        var tenantId = tenantContext.GetRequiredTenantId();
        var callerPrincipalId = RequireCallerPrincipalId();
        var rows = await schedules.ListVisibleAsync(tenantId, callerPrincipalId, cancellationToken).ConfigureAwait(false);
        return rows.Select(ToListItem).ToList();
    }

    /// <inheritdoc />
    public async Task<ExecutionScheduleDetailDto> GetAsync(Guid scheduleId, CancellationToken cancellationToken)
    {
        await authorization.EnsureExecutionsReadAsync(cancellationToken).ConfigureAwait(false);
        var tenantId = tenantContext.GetRequiredTenantId();
        var row = await LoadOwnedOrNotFoundAsync(scheduleId, cancellationToken).ConfigureAwait(false);
        try
        {
            await authorization.EnsureCanReadOnDefinitionAsync(tenantId, row.RequireDefinitionId(), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (NotFoundException exception)
        {
            // 所属外を「スケジュールが無い」と区別しない。
            throw new NotFoundException(ScheduleNotFound, exception);
        }

        return ToDetail(row);
    }

    /// <inheritdoc />
    public async Task<ExecutionScheduleDetailDto> CreateAsync(
        CreateExecutionScheduleRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await authorization.EnsureExecutionsWriteAsync(cancellationToken).ConfigureAwait(false);

        var tenantId = tenantContext.GetRequiredTenantId();
        var callerPrincipalId = RequireCallerPrincipalId();
        var name = request.Name.Trim();
        var cron = request.CronExpression.Trim();
        var timeZone = request.TimeZone.Trim();
        var overlap = NormalizeOverlapPolicy(request.OverlapPolicy);
        var definitionId = await definitions.ResolveDefinitionIdAsync(request.DefinitionId, cancellationToken).ConfigureAwait(false);
        var projectId = await authorization.EnsureCanExecuteOnDefinitionAsync(tenantId, definitionId, cancellationToken)
            .ConfigureAwait(false);
        var versionId = await definitions.ResolvePinnedVersionIdAsync(
                tenantId,
                definitionId,
                request.DefinitionVersionId,
                request.DefinitionVersion,
                cancellationToken)
            .ConfigureAwait(false);
        await EnsureRunAsForSaveAsync(
                tenantId,
                definitionId,
                request.RunAsPrincipalId,
                request.Enabled,
                cancellationToken)
            .ConfigureAwait(false);
        await EnsureUniqueNameAsync(tenantId, name, excludingScheduleId: null, cancellationToken)
            .ConfigureAwait(false);
        var nextFireAt = ComputeNextFireAt(cron, timeZone);
        // cron とタイムゾーンの検証まで終えてから比べる。入力の誤りは、上限に達していても入力の誤りとして返す。
        var scheduleCount = await schedules.CountTenantSchedulesAsync(tenantId, cancellationToken).ConfigureAwait(false);
        resourceLimits.EnsureBelowLimit(tenantId, TenantLimitCatalog.TenantSchedules, scheduleCount);
        var now = DateTime.UtcNow;
        var row = new ExecutionScheduleRow
        {
            ScheduleId = ids.NewSequentialGuid(),
            TenantId = tenantId,
            DefinitionId = definitionId,
            DefinitionVersionId = versionId,
            RunAsPrincipalId = request.RunAsPrincipalId,
            CreatedByPrincipalId = callerPrincipalId,
            Name = name,
            CronExpression = cron,
            TimeZone = timeZone,
            OverlapPolicy = overlap,
            InputJson = SerializeInput(request.Input),
            Enabled = request.Enabled,
            NextFireAt = nextFireAt,
            CreatedAt = now,
            UpdatedAt = now
        };
        var auditRecord = await CreateAuditRecordAsync(
                AuditOperations.ScheduleCreated,
                row.ScheduleId,
                projectId,
                new
                {
                    name,
                    definitionId,
                    definitionVersionId = versionId,
                    runAsPrincipalId = row.RunAsPrincipalId,
                    cronExpression = cron,
                    timeZone,
                    overlapPolicy = overlap,
                    enabled = row.Enabled
                },
                cancellationToken)
            .ConfigureAwait(false);
        await schedules.AddAsync(row, auditRecord, cancellationToken).ConfigureAwait(false);
        return ToDetail(row);
    }

    /// <inheritdoc />
    public async Task<ExecutionScheduleDetailDto> UpdateAsync(
        Guid scheduleId,
        UpdateExecutionScheduleRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await authorization.EnsureExecutionsWriteAsync(cancellationToken).ConfigureAwait(false);
        var tenantId = tenantContext.GetRequiredTenantId();
        var row = await LoadOwnedOrNotFoundAsync(scheduleId, cancellationToken).ConfigureAwait(false);
        var projectId = await authorization.EnsureCanExecuteOnDefinitionIncludingDeletedAsync(
                tenantId,
                row.RequireDefinitionId(),
                cancellationToken)
            .ConfigureAwait(false);
        var before = ScheduleAuditSnapshot.From(row);

        if (request.Name is { } nameRaw)
        {
            var name = nameRaw.Trim();
            await EnsureUniqueNameAsync(tenantId, name, row.ScheduleId, cancellationToken).ConfigureAwait(false);
            row.Name = name;
        }

        if (request.DefinitionId is { } definitionRaw)
        {
            var definitionId = await definitions.ResolveDefinitionIdAsync(definitionRaw, cancellationToken).ConfigureAwait(false);
            // 移し先の定義は未削除でなければならない。呼び出し元はその Project でも executor 以上が要る。
            // 監査記録の Project ID は移し先にする（更新後のスケジュールが属する Project）。
            projectId = await authorization.EnsureCanExecuteOnDefinitionAsync(tenantId, definitionId, cancellationToken)
                .ConfigureAwait(false);
            EnsurePinnedVersionFollowsDefinitionChange(row, definitionId, request);
            row.DefinitionId = definitionId;
        }

        if (request.DefinitionVersionId is { } || request.DefinitionVersion is { })
        {
            row.DefinitionVersionId = await definitions.ResolvePinnedVersionIdAsync(
                    tenantId,
                    row.RequireDefinitionId(),
                    request.DefinitionVersionId,
                    request.DefinitionVersion,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (request.RunAsPrincipalId is { } runAs)
            row.RunAsPrincipalId = runAs;

        if (request.OverlapPolicy is { } overlapRaw && overlapRaw.Length > 0)
            row.OverlapPolicy = NormalizeOverlapPolicy(overlapRaw);

        var cronChanged = false;
        if (request.CronExpression is { } cronRaw)
        {
            row.CronExpression = cronRaw.Trim();
            cronChanged = true;
        }

        if (request.TimeZone is { } timeZoneRaw)
        {
            row.TimeZone = timeZoneRaw.Trim();
            cronChanged = true;
        }

        if (request.Input is { } input)
            row.InputJson = SerializeInput(input);

        if (request.Enabled is { } enabled)
            row.Enabled = enabled;

        // 保存後の状態で判定する。無効化と、無効なスケジュールの編集は、run-as と定義の状態で止めない。
        if (row.Enabled)
            await EnsureFireReadyAsync(tenantId, row.RequireDefinitionId(), row.RequireRunAsPrincipalId(), cancellationToken)
                .ConfigureAwait(false);
        else if (request.RunAsPrincipalId is { } runAsToValidate)
            await EnsureActiveServiceAccountAsync(tenantId, runAsToValidate, cancellationToken).ConfigureAwait(false);

        if (cronChanged)
            row.NextFireAt = ComputeNextFireAt(row.CronExpression, row.TimeZone);

        row.UpdatedAt = DateTime.UtcNow;
        var auditRecord = await CreateAuditRecordAsync(
                AuditOperations.ScheduleUpdated,
                row.ScheduleId,
                projectId,
                before.ChangesTo(ScheduleAuditSnapshot.From(row)),
                cancellationToken)
            .ConfigureAwait(false);
        await schedules.UpdateAsync(row, auditRecord, cancellationToken).ConfigureAwait(false);
        return ToDetail(row);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(Guid scheduleId, CancellationToken cancellationToken)
    {
        await authorization.EnsureExecutionsWriteAsync(cancellationToken).ConfigureAwait(false);
        var tenantId = tenantContext.GetRequiredTenantId();
        var row = await LoadOwnedOrNotFoundAsync(scheduleId, cancellationToken).ConfigureAwait(false);
        var projectId = await authorization.EnsureCanExecuteOnDefinitionIncludingDeletedAsync(
                tenantId,
                row.RequireDefinitionId(),
                cancellationToken)
            .ConfigureAwait(false);
        var now = DateTime.UtcNow;
        row.DeletedAt = now;
        row.UpdatedAt = now;
        var auditRecord = await CreateAuditRecordAsync(
                AuditOperations.ScheduleDeleted,
                row.ScheduleId,
                projectId,
                new { name = row.Name },
                cancellationToken)
            .ConfigureAwait(false);
        await schedules.UpdateAsync(row, auditRecord, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ExecutionResponse> RunNowAsync(
        Guid scheduleId,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await authorization.EnsureExecutionsWriteAsync(cancellationToken).ConfigureAwait(false);
        var tenantId = tenantContext.GetRequiredTenantId();
        var row = await LoadOwnedOrNotFoundAsync(scheduleId, cancellationToken).ConfigureAwait(false);
        var projectId = await authorization.EnsureCanExecuteOnDefinitionIncludingDeletedAsync(
                tenantId,
                row.RequireDefinitionId(),
                cancellationToken)
            .ConfigureAwait(false);
        if (!row.Enabled)
            throw new ApiValidationException("schedule is disabled.", new { field = "enabled" });

        // Start の失敗（run-as の 404 / 403）を呼び出し元の問題に見せないよう、先に同じ条件で止める。
        await EnsureFireReadyAsync(tenantId, row.RequireDefinitionId(), row.RequireRunAsPrincipalId(), cancellationToken)
            .ConfigureAwait(false);

        return await dispatch.RunManuallyAsync(scheduleId, idempotencyKey, projectId, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<ExecutionScheduleRow> LoadOwnedOrNotFoundAsync(
        Guid scheduleId,
        CancellationToken cancellationToken)
    {
        var tenantId = tenantContext.GetRequiredTenantId();
        var row = await schedules.GetByIdAsync(scheduleId, cancellationToken).ConfigureAwait(false);
        if (row is null || row.TenantId != tenantId)
            throw new NotFoundException(ScheduleNotFound);
        return row;
    }

    /// <summary>定期実行を対象にした監査記録を組み立てる。Project ID は定義が属する Project。</summary>
    private Task<AuditRecord> CreateAuditRecordAsync(
        string operation,
        Guid scheduleId,
        Guid projectId,
        object payload,
        CancellationToken cancellationToken) =>
        auditContext.CreateRecordAsync(
            new AuditEntry(operation, AuditTargetKinds.Schedule, scheduleId.ToString("D"), payload, projectId),
            cancellationToken);

    private Guid RequireCallerPrincipalId() =>
        tenantContext.PrincipalId
        ?? throw new UnauthorizedException("Caller principal is required.");

    private async Task EnsureUniqueNameAsync(
        Guid tenantId,
        string name,
        Guid? excludingScheduleId,
        CancellationToken cancellationToken)
    {
        var existing = await schedules.GetByNameAsync(tenantId, name, cancellationToken).ConfigureAwait(false);
        if (existing is null || existing.ScheduleId == excludingScheduleId)
            return;

        throw new ApiValidationException(
            "name must be unique in the tenant.",
            new { field = "name" });
    }

    /// <summary>
    /// 作成時の run-as を検査する。有効なスケジュールとして作成するなら発火準備検査、無効なスケジュールとして作成するなら値の検査（有効な ServiceAccount か）だけを行う。
    /// </summary>
    private Task EnsureRunAsForSaveAsync(
        Guid tenantId,
        Guid definitionId,
        Guid runAsPrincipalId,
        bool enabled,
        CancellationToken cancellationToken) =>
        enabled
            ? EnsureFireReadyAsync(tenantId, definitionId, runAsPrincipalId, cancellationToken)
            : EnsureActiveServiceAccountAsync(tenantId, runAsPrincipalId, cancellationToken);

    /// <summary>
    /// 発火準備検査。有効なスケジュールが、保存と手動実行の時点で発火できることを確かめる。
    /// </summary>
    /// <remarks>
    /// 順は、定義が未削除（422 <c>definitionId</c>）、run-as が有効な ServiceAccount（422 <c>runAsPrincipalId</c>）、
    /// run-as の <c>executions.write</c>（422 <c>runAsPrincipalId</c> と <c>reason</c>）、
    /// run-as の所属（422 <c>runAsPrincipalId</c>）、run-as の実行リソース許可（403 <c>RESOURCE_GRANT_DENIED</c>）。
    /// 権限、所属、許可の順は Start にそろえる。
    /// 保存後も権限や所属や許可は変わりうるため保証ではない。発火時の Start が改めて評価する。
    /// </remarks>
    private async Task EnsureFireReadyAsync(
        Guid tenantId,
        Guid definitionId,
        Guid runAsPrincipalId,
        CancellationToken cancellationToken)
    {
        await definitions.EnsureDefinitionNotDeletedAsync(tenantId, definitionId, cancellationToken).ConfigureAwait(false);
        await EnsureActiveServiceAccountAsync(tenantId, runAsPrincipalId, cancellationToken).ConfigureAwait(false);
        await EnsureRunAsHasExecutionsWriteAsync(runAsPrincipalId, cancellationToken).ConfigureAwait(false);
        await definitions.EnsureRunAsCanExecuteOnDefinitionAsync(tenantId, runAsPrincipalId, definitionId, cancellationToken)
            .ConfigureAwait(false);
        await authorization.EnsureResourceGrantForPrincipalAsync(tenantId, runAsPrincipalId, definitionId, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// run-as が Start の最初の判定を通ることを確かめる。権限は発火と同じ展開で求めるので、検査と Start の判定はずれない。
    /// </summary>
    /// <param name="runAsPrincipalId">run-as の Principal。</param>
    /// <param name="cancellationToken">キャンセル。</param>
    /// <exception cref="ApiValidationException">run-as が <c>executions.write</c> を持たない。応答に権限の一覧は載せない。</exception>
    private async Task EnsureRunAsHasExecutionsWriteAsync(Guid runAsPrincipalId, CancellationToken cancellationToken)
    {
        var permissions = await principals.ExpandPrincipalPermissionKeysAsync(runAsPrincipalId, cancellationToken)
            .ConfigureAwait(false);
        if (!permissions.Contains(RuntimePermissionRequirements.ExecutionsWrite, StringComparer.Ordinal))
            throw new ApiValidationException(
                RunAsMissingPermission,
                new { field = "runAsPrincipalId", reason = RunAsMissingPermissionReason });
    }

    private async Task EnsureActiveServiceAccountAsync(
        Guid tenantId,
        Guid principalId,
        CancellationToken cancellationToken)
    {
        var principal = await principals.FindPrincipalAsync(principalId, cancellationToken).ConfigureAwait(false);
        var usable = principal is not null
            && principal.TenantId == tenantId
            && principal.PrincipalType == PrincipalType.ServiceAccount
            && principal.IsActive
            && principal.DisabledAt is null
            && principal.DeletedAt is null;
        if (!usable)
            throw new ApiValidationException(RunAsInvalid, new { field = "runAsPrincipalId" });
    }

    /// <summary>
    /// 版を固定した定期実行の定義を変えるとき、同じ PATCH で版の指定を求める。
    /// </summary>
    /// <remarks>
    /// 固定した版は元の定義に属するため、移し先の定義では解決できない。持ち越すと発火も手動実行も
    /// Start が定義不在で失敗し続ける。固定を黙って外すと固定した意図が失われるため、422 で止める。
    /// 定義を変えない（同じ定義を指す）PATCH と、版を固定していない定期実行は対象外。
    /// </remarks>
    /// <param name="row">更新前の定期実行。</param>
    /// <param name="definitionId">解決済みの移し先定義。</param>
    /// <param name="request">PATCH 本文。</param>
    /// <exception cref="ApiValidationException">版を固定した定期実行の定義を変えるのに、版を指定していない。</exception>
    private static void EnsurePinnedVersionFollowsDefinitionChange(
        ExecutionScheduleRow row,
        Guid definitionId,
        UpdateExecutionScheduleRequest request)
    {
        var definitionChanged = row.DefinitionId != definitionId;
        var versionSpecified = request.DefinitionVersionId is { } || request.DefinitionVersion is { };
        if (definitionChanged && row.DefinitionVersionId is { } && !versionSpecified)
        {
            throw new ApiValidationException(
                "definitionVersion is required when changing the definition of a schedule pinned to a version.",
                new { field = "definitionVersion" });
        }
    }

    private static string NormalizeOverlapPolicy(string? overlap)
    {
        if (string.IsNullOrWhiteSpace(overlap))
            return ExecutionScheduleOverlapPolicies.Skip;

        var trimmed = overlap.Trim();
        if (trimmed.Equals(ExecutionScheduleOverlapPolicies.Skip, StringComparison.Ordinal) ||
            trimmed.Equals(ExecutionScheduleOverlapPolicies.Allow, StringComparison.Ordinal))
            return trimmed;

        throw new ApiValidationException(
            "overlapPolicy must be skip or allow.",
            new { field = "overlapPolicy" });
    }

    private static DateTime ComputeNextFireAt(string cronExpression, string timeZone)
    {
        try
        {
            return CronNextFireCalculator.NextStrictlyAfter(cronExpression, timeZone, DateTime.UtcNow);
        }
        catch (ArgumentException ex) when (string.Equals(ex.ParamName, "cronExpression", StringComparison.Ordinal))
        {
            throw new ApiValidationException(
                "cronExpression must be a 5-field cron.",
                new { field = "cronExpression" },
                ex);
        }
        catch (ArgumentException ex) when (string.Equals(ex.ParamName, "timeZoneId", StringComparison.Ordinal))
        {
            throw new ApiValidationException(
                "timeZone must be a valid IANA identifier.",
                new { field = "timeZone" },
                ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new ApiValidationException(
                "cronExpression has no next occurrence.",
                new { field = "cronExpression" },
                ex);
        }
    }

    private static string? SerializeInput(JsonElement? input)
    {
        if (input is not { } json || json.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return null;
        return json.GetRawText();
    }

    private static JsonElement? DeserializeInput(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static ExecutionScheduleListItemDto ToListItem(ExecutionScheduleRow row) =>
        new()
        {
            ScheduleId = row.ScheduleId,
            Name = row.Name,
            DefinitionId = row.RequireDefinitionId(),
            DefinitionVersionId = row.DefinitionVersionId,
            RunAsPrincipalId = row.RequireRunAsPrincipalId(),
            CronExpression = row.CronExpression,
            TimeZone = row.TimeZone,
            OverlapPolicy = row.OverlapPolicy,
            Enabled = row.Enabled,
            NextFireAt = row.NextFireAt,
            CreatedAt = row.CreatedAt,
            UpdatedAt = row.UpdatedAt
        };

    private static ExecutionScheduleDetailDto ToDetail(ExecutionScheduleRow row) =>
        new()
        {
            ScheduleId = row.ScheduleId,
            Name = row.Name,
            DefinitionId = row.RequireDefinitionId(),
            DefinitionVersionId = row.DefinitionVersionId,
            RunAsPrincipalId = row.RequireRunAsPrincipalId(),
            CreatedByPrincipalId = row.CreatedByPrincipalId,
            CronExpression = row.CronExpression,
            TimeZone = row.TimeZone,
            OverlapPolicy = row.OverlapPolicy,
            Enabled = row.Enabled,
            NextFireAt = row.NextFireAt,
            CreatedAt = row.CreatedAt,
            UpdatedAt = row.UpdatedAt,
            Input = DeserializeInput(row.InputJson)
        };

    /// <summary>更新の監査記録で前後を比べる、スケジュールの項目。</summary>
    /// <param name="Name">名前。</param>
    /// <param name="DefinitionId">定義 ID。</param>
    /// <param name="DefinitionVersionId">版ピン。</param>
    /// <param name="RunAsPrincipalId">run-as。</param>
    /// <param name="CronExpression">cron 式。</param>
    /// <param name="TimeZone">タイムゾーン。</param>
    /// <param name="OverlapPolicy">重なりの扱い。</param>
    /// <param name="Enabled">有効か。</param>
    /// <param name="InputJson">開始 input。値は監査記録に残さず、変わったかだけを見る。</param>
    private sealed record ScheduleAuditSnapshot(
        string Name,
        Guid? DefinitionId,
        Guid? DefinitionVersionId,
        Guid? RunAsPrincipalId,
        string CronExpression,
        string TimeZone,
        string OverlapPolicy,
        bool Enabled,
        string? InputJson)
    {
        /// <summary>スケジュールの今の値を写す。</summary>
        public static ScheduleAuditSnapshot From(ExecutionScheduleRow row) =>
            new(
                row.Name,
                row.DefinitionId,
                row.DefinitionVersionId,
                row.RunAsPrincipalId,
                row.CronExpression,
                row.TimeZone,
                row.OverlapPolicy,
                row.Enabled,
                row.InputJson);

        /// <summary>変わった項目だけを入れたペイロードを作る。開始 input は名前だけを残す。</summary>
        public AuditChangeSet ChangesTo(ScheduleAuditSnapshot after)
        {
            var changes = new Dictionary<string, AuditValueChange>(StringComparer.Ordinal);
            AddIfChanged(changes, "name", Name, after.Name);
            AddIfChanged(changes, "definitionId", DefinitionId, after.DefinitionId);
            AddIfChanged(changes, "definitionVersionId", DefinitionVersionId, after.DefinitionVersionId);
            AddIfChanged(changes, "runAsPrincipalId", RunAsPrincipalId, after.RunAsPrincipalId);
            AddIfChanged(changes, "cronExpression", CronExpression, after.CronExpression);
            AddIfChanged(changes, "timeZone", TimeZone, after.TimeZone);
            AddIfChanged(changes, "overlapPolicy", OverlapPolicy, after.OverlapPolicy);
            AddIfChanged(changes, "enabled", Enabled, after.Enabled);
            IReadOnlyList<string> changedFields = string.Equals(InputJson, after.InputJson, StringComparison.Ordinal)
                ? []
                : ["input"];
            return new AuditChangeSet(changes, changedFields);
        }

        private static void AddIfChanged<T>(Dictionary<string, AuditValueChange> changes, string field, T before, T after)
        {
            if (!EqualityComparer<T>.Default.Equals(before, after))
                changes[field] = new AuditValueChange(before, after);
        }
    }
}
