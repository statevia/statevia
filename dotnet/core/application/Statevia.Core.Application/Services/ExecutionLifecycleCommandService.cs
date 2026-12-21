using Microsoft.Extensions.Logging;
using Statevia.Core.Application.Infrastructure;
using Statevia.Core.Engine.Abstractions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Statevia.Core.Application.Services;

/// <summary>
/// 実行ライフサイクルコマンド（Start / Cancel / QueuedStart）。
/// </summary>
/// <remarks>
/// <para><see cref="ExecutionService"/> Facade から委譲される。HTTP / Worker 契約は変更しない。</para>
/// <para>冪等・投影は既存の <see cref="ExecutionIdempotencyService"/> / <see cref="ExecutionProjectionOrchestrator"/> を利用する。</para>
/// <para>認可は <see cref="ExecutionAuthorizationGuard"/>、Engine hydrate は <see cref="ExecutionEngineSession"/> に委譲する。</para>
/// <para>HTTP Cancel 受理時に <c>cancelRequested</c> を立てる。未 Start（正当な runtime checkpoint 無し）の WORKER Cancel は hydrate せず Cancelled 終端する。</para>
/// <para>HTTP Start は enqueue 前に Restore する。不能なら 422。queued Start の Restore 不能は投影 Failed にする。</para>
/// <para>queued Start は Cancel / 終端に加え、非空 graph・正当な checkpoint・同一プロセスの Engine 載荷であれば <c>engine.Start</c> しない。</para>
/// <para>そのうち、最初の待機より前でプロセスが止まった実行（非空 graph・checkpoint 無し・未載荷・完了済みの待機のノード無し）は、開始をやり直さずに Failed にし、途中だったノードに失敗理由 <c>execution.interrupted</c> を残す。</para>
/// <para>載荷済み Resume の未分類上限は Failed にせず checkpoint を残し、それを示す既存のフラグ <c>restartLost</c> を立てる。</para>
/// </remarks>
/// <param name="engine">実行エンジン。</param>
/// <param name="displayIds">表示 ID 解決。</param>
/// <param name="compiler">定義コンパイル復元。</param>
/// <param name="idGenerator">ID 生成。</param>
/// <param name="executions">executions 永続化。</param>
/// <param name="definitions">定義リポジトリ。</param>
/// <param name="authorization">横断認可。</param>
/// <param name="engineSession">Engine Load / hydrate。</param>
/// <param name="snapshotFactory">セキュリティ snapshot。</param>
/// <param name="tenantContext">テナント文脈。</param>
/// <param name="dedup">command_dedup。</param>
/// <param name="eventStore">event_store。</param>
/// <param name="eventDeliveryDedup">event_delivery_dedup。</param>
/// <param name="displayIdWrites">display ID 割当。</param>
/// <param name="executor">トランザクション実行。</param>
/// <param name="mutationPersistence">Serializable 永続化。</param>
/// <param name="logger">構造化ログ。</param>
/// <param name="checkpointStore">runtime checkpoint。</param>
/// <param name="ownership">Worker 所有トラッカー。</param>
/// <param name="idempotency">冪等サービス。</param>
/// <param name="projection">投影オーケストレータ。</param>
/// <param name="workQueue">work queue（任意）。</param>
/// <param name="forkChildCoordinator">Fork 協調（任意）。</param>
/// <param name="auditContext">監査イベントに残す Actor と相関 ID の決定。</param>
/// <param name="terminalWriteGuard">Worker の Cancel が終端を書く前の確かめ。</param>
/// <param name="terminalRecorder">Worker の Cancel の終端の記録。</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
internal sealed class ExecutionLifecycleCommandService(
    IExecutionEngine engine,
    IDisplayIdService displayIds,
    IDefinitionCompilerService compiler,
    IIdGenerator idGenerator,
    IExecutionRepository executions,
    IDefinitionRepository definitions,
    ExecutionAuthorizationGuard authorization,
    ExecutionEngineSession engineSession,
    IExecutionSecuritySnapshotFactory snapshotFactory,
    ITenantContextAccessor tenantContext,
    ICommandDedupRepository dedup,
    IEventStoreRepository eventStore,
    IEventDeliveryDedupRepository eventDeliveryDedup,
    IDisplayIdWriteService displayIdWrites,
    ICoreTransactionExecutor executor,
    IExecutionMutationPersistence mutationPersistence,
    ILogger<ExecutionLifecycleCommandService> logger,
    IExecutionCheckpointStore checkpointStore,
    ExecutionOwnershipTracker ownership,
    ExecutionIdempotencyService idempotency,
    ExecutionProjectionOrchestrator projection,
    IAuditContext auditContext,
    ExecutionTerminalWriteGuard terminalWriteGuard,
    ExecutionTerminalRecorder terminalRecorder,
    IExecutionWorkQueue? workQueue = null,
    IForkChildExecutionCoordinator? forkChildCoordinator = null)
{
    /// <summary>HTTP 201 Created。</summary>
    private const int HttpStatus201Created = 201;

    /// <summary>HTTP 204 No Content。</summary>
    private const int HttpStatus204NoContent = 204;

    /// <summary>HTTP Start 受理時および未 Start 終端で使う空グラフ（Engine 未投影）。</summary>
    private const string EmptyGraphJson = """{"nodes":[],"edges":[]}""";

    /// <summary>
    /// 実行を開始する。HTTP 受理時は work queue へ enqueue、Worker / 同期経路は同一プロセスで Engine を起動する。
    /// </summary>
    /// <param name="request">開始リクエスト。</param>
    /// <param name="idempotencyKey">冪等キー（任意）。</param>
    /// <param name="requestContext">HTTP / Worker / スケジュール発火の文脈（Method / Path / ScheduleId）。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>表示 ID 付きの実行応答。</returns>
    /// <exception cref="NotFoundException">定義またはバージョンが見つからないとき。</exception>
    /// <exception cref="InvalidOperationException">親 snapshot 欠落、または子定義が自己参照／祖先循環のとき。</exception>
    public async Task<ExecutionResponse> StartAsync(
        StartExecutionRequest request,
        string? idempotencyKey,
        CommandRequestContext requestContext,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requestContext);
        await authorization.EnsureExecutionsWriteAsync(ct).ConfigureAwait(false);

        var tenantKey = tenantContext.GetRequiredTenantKey();
        var requestHash = ComputeStartRequestHash(request);
        var dedupKey = idempotency.CreateKey(tenantKey, idempotencyKey, requestContext.Method, requestContext.Path, requestHash);

        var cachedStart = await idempotency.TryGetIdempotentStartResponseAsync(dedupKey, requestHash, ct).ConfigureAwait(false);
        if (cachedStart is not null)
        {
            return cachedStart;
        }

        var defUuid = await displayIds.ResolveAsync(DisplayIdResourceTypes.Definition, request.DefinitionId, ct).ConfigureAwait(false);
        if (defUuid is null)
            throw new NotFoundException(ExecutionValidationMessages.DefinitionNotFound);

        var tenantId = tenantContext.GetRequiredTenantId();
        await authorization.EnsureCanExecuteOnDefinitionAsync(tenantId, defUuid.Value, ct).ConfigureAwait(false);

        var inherited = requestContext.ParentExecutionId is { } parentExecutionId
            ? await LoadInheritedChildStartAsync(tenantId, parentExecutionId, defUuid.Value, ct).ConfigureAwait(false)
            : null;
        if (inherited is null)
            await authorization.EnsureResourceGrantAsync(tenantId, defUuid.Value, ct).ConfigureAwait(false);
        var auditOrigin = await auditContext.ResolveOriginAsync(requestContext, ct).ConfigureAwait(false);

        var versionRow = await ResolveStartDefinitionVersionAsync(tenantId, defUuid.Value, request, ct).ConfigureAwait(false);
        if (versionRow is null)
            throw new NotFoundException(ExecutionValidationMessages.DefinitionNotFound);

        // HTTP 受理経路: キューがある場合は Engine を回さず Start work item を投入する。
        // Worker 文脈（またはテストでキュー未注入）は従来どおり同一プロセスで実行する。
        if (workQueue is not null
            && !string.Equals(requestContext.Method, "WORKER", StringComparison.Ordinal))
        {
            return await AcceptStartAndEnqueueAsync(
                    new AcceptStartArgs(
                        request,
                        requestHash,
                        dedupKey,
                        tenantId,
                        defUuid.Value,
                        versionRow,
                        inherited)
                    {
                        AuditOrigin = auditOrigin
                    },
                    ct)
                .ConfigureAwait(false);
        }

        return await ExecuteStartInProcessAsync(
                new ExecuteStartInProcessArgs(
                    request,
                    requestHash,
                    dedupKey,
                    tenantId,
                    defUuid.Value,
                    versionRow,
                    ExecutionId: null,
                    Inherited: inherited)
                {
                    AuditOrigin = auditOrigin
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 実行行を受理し <see cref="ExecutionWorkItemKinds.Start"/> を enqueue する（Engine は回さない）。
    /// </summary>
    /// <param name="args">受理入力。WorkflowStarted の Actor と相関 ID は <see cref="AcceptStartArgs.AuditOrigin"/>。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>受理直後の実行応答（Running）。</returns>
    private async Task<ExecutionResponse> AcceptStartAndEnqueueAsync(
        AcceptStartArgs args,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        var request = args.Request;
        var requestHash = args.RequestHash;
        var dedupKey = args.DedupKey;
        var tenantId = args.TenantId;
        var definitionId = args.DefinitionId;
        var versionRow = args.VersionRow;
        var inherited = args.Inherited;
        var auditOrigin = args.AuditOrigin;
        ArgumentNullException.ThrowIfNull(workQueue);
        try
        {
            RestoreCompiledDefinitionFromVersion(versionRow);
        }
        catch (Exception ex) when (WorkItemFailureClassifier.IsPermanentRestoreFailure(ex))
        {
            throw new ApiValidationException(ExecutionValidationMessages.StoredDefinitionVersionInvalid, ex);
        }

        var executionId = idGenerator.NewSequentialGuid();
        var graphId = await displayIds.GetDisplayIdAsync(DisplayIdResourceTypes.Definition, definitionId.ToString("D"), ct).ConfigureAwait(false)
            ?? definitionId.ToString("D");

        var response = await executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                var createdAt = DateTime.UtcNow;
                var securitySnapshot = await CaptureStartSnapshotAsync(
                        tenantId,
                        definitionId,
                        createdAt,
                        inherited,
                        innerCt)
                    .ConfigureAwait(false);
                var securitySnapshotJson = ExecutionSecuritySnapshotJson.Serialize(securitySnapshot);
                var displayId = await displayIdWrites
                    .AllocateAsync(uow, DisplayIdResourceTypes.Execution, executionId, innerCt)
                    .ConfigureAwait(false);

                var executionRow = new ExecutionRow
                {
                    ExecutionId = executionId,
                    TenantId = tenantId,
                    DefinitionId = definitionId,
                    DefinitionVersionId = versionRow.DefinitionVersionId,
                    Status = ExecutionProjectionStatuses.Running,
                    StartedAt = createdAt,
                    UpdatedAt = createdAt,
                    CancelRequested = false,
                    RestartLost = false,
                    SecuritySnapshotJson = securitySnapshotJson
                };
                var snapshotRow = new ExecutionGraphSnapshotRow
                {
                    ExecutionId = executionId,
                    GraphJson = EmptyGraphJson,
                    UpdatedAt = createdAt
                };
                var accepted = new ExecutionResponse
                {
                    DisplayId = displayId,
                    ResourceId = executionId,
                    GraphId = graphId,
                    Status = ExecutionContractStatuses.Active,
                    StartedAt = createdAt
                };

                await executions.AddExecutionAndSnapshotAsync(uow, executionRow, snapshotRow, innerCt).ConfigureAwait(false);

                var startedPayload = JsonSerializer.Serialize(
                    new
                    {
                        definitionId = definitionId.ToString(),
                        definitionVersionId = versionRow.DefinitionVersionId.ToString(),
                        definitionVersion = versionRow.Version,
                        tenantId,
                        startedByPrincipalId = securitySnapshot.StartedByPrincipalId,
                        permissionSetHash = securitySnapshot.PermissionSetHash,
                        securityModelVersion = securitySnapshot.SecurityModelVersion,
                        evaluationMode = securitySnapshot.EvaluationMode.ToString()
                    },
                    JsonSerializerProfiles.CamelCase);
                await eventStore
                    .AppendAsync(
                        uow,
                        executionId,
                        EventStoreEventType.WorkflowStarted,
                        startedPayload,
                        auditOrigin,
                        innerCt)
                    .ConfigureAwait(false);

                if (dedupKey is { } saveKey)
                {
                    var responseJson = JsonSerializer.Serialize(accepted, JsonSerializerProfiles.CamelCase);
                    await dedup.SaveAsync(
                        uow,
                        new CommandDedupRow
                        {
                            DedupKey = saveKey.DedupKey,
                            Endpoint = saveKey.Endpoint,
                            IdempotencyKey = saveKey.IdempotencyKey,
                            RequestHash = requestHash,
                            StatusCode = HttpStatus201Created,
                            ResponseBody = responseJson,
                            CreatedAt = createdAt,
                            ExpiresAt = createdAt.AddHours(24)
                        },
                        innerCt).ConfigureAwait(false);
                }

                await workQueue.EnqueueAsync(
                    uow,
                    new ExecutionWorkItemRow
                    {
                        WorkItemId = idGenerator.NewSequentialGuid(),
                        ExecutionId = executionId,
                        Kind = ExecutionWorkItemKinds.Start,
                        Payload = JsonSerializer.Serialize(
                            new ExecutionStartWorkItemPayload(executionId, request),
                            ExecutionWorkItemPayloadJson.Options),
                        AvailableAt = createdAt,
                        Attempts = 0,
                        CreatedAt = createdAt,
                        ActorKind = auditOrigin.Actor.Kind,
                        ActorId = auditOrigin.Actor.Id,
                        CorrelationId = auditOrigin.CorrelationId
                    },
                    innerCt).ConfigureAwait(false);

                return accepted;
            },
            ct).ConfigureAwait(false);

        return response;
    }

    /// <summary>
    /// 同一プロセス内で Engine を起動し投影する（Worker / テスト互換）。
    /// </summary>
    /// <remarks>
    /// <para><paramref name="args"/>.ExecutionId がある場合は受理済み行の QueuedStart。無い場合は新規 Start。</para>
    /// <para>同期経路で durable Wait があるときは checkpoint 保存後に Unload する。</para>
    /// </remarks>
    /// <param name="args">Start 入力束。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>投影反映後の実行応答。</returns>
    private async Task<ExecutionResponse> ExecuteStartInProcessAsync(
        ExecuteStartInProcessArgs args,
        CancellationToken ct)
    {
        if (args.ExecutionId is { } queuedExecutionId)
        {
            var latest = await executor.ExecuteReadOnlyAsync(
                    (uow, innerCt) => executions.GetByIdAsync(uow, args.TenantId, queuedExecutionId, innerCt),
                    ct)
                .ConfigureAwait(false);
            if (latest is not null
                && await TryCreateQueuedStartSkipResponseAsync(latest, args.DefinitionId, ct).ConfigureAwait(false) is { } skippedInProcess)
            {
                return skippedInProcess;
            }
        }

        var compiled = RestoreCompiledDefinitionFromVersion(args.VersionRow);
        var resolvedExecutionId = args.ExecutionId ?? idGenerator.NewSequentialGuid();
        var engineId = resolvedExecutionId.ToString();
        // 開始した直後に待機へ着いて所有を手放すことがあるので、グラフの出どころは開始の前に控える。
        var graphSource = projection.GetGraphSourceOrNull(resolvedExecutionId);
        engine.Start(compiled, engineId, args.Request.Input, args.Request.InitialState, args.ForkBranch);

        var graphId = await displayIds.GetDisplayIdAsync(DisplayIdResourceTypes.Definition, args.DefinitionId.ToString("D"), ct).ConfigureAwait(false)
            ?? args.DefinitionId.ToString("D");

        try
        {
            var startResult = await executor.ExecuteReadCommittedAsync(
                async (uow, innerCt) =>
                {
                    var createdAt = DateTime.UtcNow;
                    var startSnapshot = engine.GetSnapshot(engineId)
                        ?? throw new InvalidOperationException(
                            $"Cannot project execution '{resolvedExecutionId}': engine snapshot is missing after Start.");
                    var status = ExecutionProjectionOrchestrator.MapStatus(startSnapshot);
                    var graphJson = engine.ExportExecutionGraph(engineId);

                    ExecutionResponse response;
                    var projected = true;
                    if (args.ExecutionId is null)
                    {
                        // 同一プロセス受理: セキュリティ snapshot と WorkflowStarted をここで確定する。
                        var securitySnapshot = await CaptureStartSnapshotAsync(
                                args.TenantId,
                                args.DefinitionId,
                                createdAt,
                                args.Inherited,
                                innerCt)
                            .ConfigureAwait(false);
                        var securitySnapshotJson = ExecutionSecuritySnapshotJson.Serialize(securitySnapshot);

                        var startedPayload = JsonSerializer.Serialize(
                            new
                            {
                                definitionId = args.DefinitionId.ToString(),
                                definitionVersionId = args.VersionRow.DefinitionVersionId.ToString(),
                                definitionVersion = args.VersionRow.Version,
                                tenantId = args.TenantId,
                                startedByPrincipalId = securitySnapshot.StartedByPrincipalId,
                                permissionSetHash = securitySnapshot.PermissionSetHash,
                                securityModelVersion = securitySnapshot.SecurityModelVersion,
                                evaluationMode = securitySnapshot.EvaluationMode.ToString()
                            },
                            JsonSerializerProfiles.CamelCase);

                        var displayId = await displayIdWrites
                            .AllocateAsync(uow, DisplayIdResourceTypes.Execution, resolvedExecutionId, innerCt)
                            .ConfigureAwait(false);

                        var executionRow = new ExecutionRow
                        {
                            ExecutionId = resolvedExecutionId,
                            TenantId = args.TenantId,
                            DefinitionId = args.DefinitionId,
                            DefinitionVersionId = args.VersionRow.DefinitionVersionId,
                            Status = status,
                            StartedAt = createdAt,
                            UpdatedAt = createdAt,
                            CancelRequested = false,
                            RestartLost = false,
                            SecuritySnapshotJson = securitySnapshotJson
                        };
                        var snapshotRow = new ExecutionGraphSnapshotRow
                        {
                            ExecutionId = resolvedExecutionId,
                            GraphJson = graphJson,
                            UpdatedAt = createdAt
                        };
                        response = new ExecutionResponse
                        {
                            DisplayId = displayId,
                            ResourceId = resolvedExecutionId,
                            GraphId = graphId,
                            Status = ExecutionStatusMapper.ToContract(status),
                            StartedAt = createdAt
                        };

                        await executions.AddExecutionAndSnapshotAsync(uow, executionRow, snapshotRow, innerCt).ConfigureAwait(false);
                        await eventStore
                            .AppendAsync(
                                uow,
                                resolvedExecutionId,
                                EventStoreEventType.WorkflowStarted,
                                startedPayload,
                                args.AuditOrigin,
                                innerCt)
                            .ConfigureAwait(false);

                        if (args.DedupKey is { } saveKey)
                        {
                            var responseJson = JsonSerializer.Serialize(response, JsonSerializerProfiles.CamelCase);
                            await dedup.SaveAsync(
                                uow,
                                new CommandDedupRow
                                {
                                    DedupKey = saveKey.DedupKey,
                                    Endpoint = saveKey.Endpoint,
                                    IdempotencyKey = saveKey.IdempotencyKey,
                                    RequestHash = args.RequestHash,
                                    StatusCode = HttpStatus201Created,
                                    ResponseBody = responseJson,
                                    CreatedAt = createdAt,
                                    ExpiresAt = createdAt.AddHours(24)
                                },
                                innerCt).ConfigureAwait(false);
                        }

                        await projection.SyncOperationalProjectionAsync(
                                uow,
                                resolvedExecutionId,
                                args.TenantId,
                                status,
                                graphJson,
                                nodeIdToClear: null,
                                innerCt)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        // Worker: HTTP 受理時に snapshot / WorkflowStarted 済み。投影のみ更新する。
                        var existing = await executions.GetByIdAsync(uow, args.TenantId, resolvedExecutionId, innerCt).ConfigureAwait(false)
                            ?? throw new NotFoundException(ExecutionValidationMessages.ExecutionNotFound);
                        var displayId = await displayIds.GetDisplayIdAsync(
                                DisplayIdResourceTypes.Execution,
                                resolvedExecutionId.ToString("D"),
                                innerCt)
                            .ConfigureAwait(false)
                            ?? resolvedExecutionId.ToString("D");
                        response = new ExecutionResponse
                        {
                            DisplayId = displayId,
                            ResourceId = resolvedExecutionId,
                            GraphId = graphId,
                            Status = ExecutionStatusMapper.ToContract(status),
                            StartedAt = existing.StartedAt
                        };
                        // 開始の処理の間に終端がコミットされたら false。待機と checkpoint には触れない。
                        projected = await projection.WriteProgressOrTerminalAsync(
                                uow,
                                resolvedExecutionId,
                                args.TenantId,
                                status,
                                graphJson,
                                graphSource,
                                nodeIdToClear: null,
                                innerCt)
                            .ConfigureAwait(false);
                    }

                    // 既に終端なら状態を書いていないので、所有の行が無くても世代が違っても、監査と冪等の記録は残す。
                    var checkpointSaved = projected
                        && await SaveStartedCheckpointAsync(uow, resolvedExecutionId, status, graphJson, innerCt)
                            .ConfigureAwait(false);

                    return (Response: response, UnloadAfterCommit: checkpointSaved);
                },
                ct).ConfigureAwait(false);

            if (startResult.UnloadAfterCommit)
            {
                engine.Unload(engineId);
                logger.CheckpointUnloadedAfterStartSync(resolvedExecutionId, args.TenantId);
                await projection.EnqueueAfterSaveAsync(resolvedExecutionId, ct).ConfigureAwait(false);
            }

            return startResult.Response;
        }
        catch
        {
            // DB 反映前に失敗した場合、再試行で二重 Load しないようローカル Engine を捨てる。
            engine.Unload(engineId);
            throw;
        }
    }

    /// <summary>開始の状態を書いた後に所有を確かめ、永続化する待機があれば Checkpoint を保存する。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="status">書いた投影 status。</param>
    /// <param name="graphJson">書いた実行グラフ JSON。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>Checkpoint を保存したとき <see langword="true"/>。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有の世代が一致しないとき。</exception>
    private async Task<bool> SaveStartedCheckpointAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        string status,
        string graphJson,
        CancellationToken ct)
    {
        await EnsureOwnershipHeldAsync(uow, executionId, ct).ConfigureAwait(false);
        return string.Equals(status, ExecutionProjectionStatuses.Running, StringComparison.Ordinal)
            && ExecutionOperationalProjectionSync.HasDurableWaits(graphJson)
            && await UpsertRuntimeCheckpointAsync(uow, executionId.ToString(), executionId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 受理済み実行の Start work item を同一プロセスで実行する（Worker 用）。
    /// 載荷済み・Cancel・終端なら <c>engine.Start</c> せず現行投影を返す。最初の待機より前でプロセスが止まった実行は Failed にしてから返す。
    /// </summary>
    /// <param name="executionId">受理済み実行 ID。</param>
    /// <param name="request">開始時の入力（定義解決済み行と整合）。</param>
    /// <param name="forkBranch">Hosted Fork の枝の開始のときの指定。通常の開始では null。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>投影反映後の実行応答。</returns>
    /// <exception cref="NotFoundException">実行または定義バージョンが見つからないとき。</exception>
    public async Task<ExecutionResponse> ExecuteQueuedStartAsync(
        Guid executionId,
        StartExecutionRequest request,
        ForkBranchStartPayload? forkBranch,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await authorization.EnsureExecutionsWriteAsync(ct).ConfigureAwait(false);

        var tenantId = tenantContext.GetRequiredTenantId();
        var execution = await executor.ExecuteReadOnlyAsync(
            (uow, innerCt) => executions.GetByIdAsync(uow, tenantId, executionId, innerCt),
            ct).ConfigureAwait(false);
        if (execution is null)
            throw new NotFoundException(ExecutionValidationMessages.ExecutionNotFound);

        if (await TryCreateQueuedStartSkipResponseAsync(execution, execution.DefinitionId, ct).ConfigureAwait(false) is { } skipped)
            return skipped;

        var versionRow = await executor.ExecuteReadOnlyAsync(
            (uow, innerCt) => definitions.GetVersionForExecutionByIdAsync(
                uow,
                tenantId,
                execution.DefinitionVersionId,
                innerCt),
            ct).ConfigureAwait(false);
        if (versionRow is null)
            throw new NotFoundException(ExecutionValidationMessages.DefinitionNotFound);

        return await ExecuteStartInProcessAsync(
                new ExecuteStartInProcessArgs(
                    request,
                    RequestHash: string.Empty,
                    DedupKey: null,
                    tenantId,
                    execution.DefinitionId,
                    versionRow,
                    executionId)
                {
                    ForkBranch = forkBranch is { } branch ? ToForkBranchStart(branch, executionId) : null
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>work item の枝の開始指定を Engine の開始指定にする。</summary>
    /// <remarks>引き継ぎを運ぶ前に enqueue した payload（論理実行 ID が無い）では、子実行自身の ID を論理実行 ID にする。</remarks>
    private static ForkBranchStart ToForkBranchStart(ForkBranchStartPayload branch, Guid executionId) =>
        new(
            branch.WorkflowInput,
            new ForkParentContext(
                branch.Vars,
                branch.States,
                branch.LogicalExecutionId ?? executionId.ToString()));

    /// <summary>
    /// このプロセスが実行の所有を持つなら、所有の行を世代の条件付きでロックし、所有を失っていれば <see cref="ExecutionOwnershipLostException"/> を投げる。
    /// </summary>
    /// <remarks>
    /// <para>実行の状態・グラフ・Operational Projection を書いた後、Checkpoint の破棄・保存の前に、同じトランザクションの中で呼ぶ。
    /// 例外でトランザクション全体がロールバックされるので、所有を失った Worker は実行の記録・監査イベント・重複抑止の記録を残さない。
    /// ロックできれば、コミットまで回復は世代を上げられず、後の世代付きの Checkpoint の保存も成功する。</para>
    /// <para>ロックの順序を、投影の更新（<c>executions</c> → 所有の行）とそろえるため、トランザクションの最初では呼ばない。
    /// 逆順にするとデッドロック（40P01）になる。この直列化は <c>executions</c> の更新が 1 行以上のときに効く（終端の後の Running の書き込みは 0 行で、行ロックを取らない）。Checkpoint の破棄より前に呼ぶのは、同じトランザクションで終端の Checkpoint を消した後に、
    /// 所有を失ったと誤って判定しないためである。</para>
    /// <para>先に <c>executions</c> をロックした経路（開始前の Cancel）では、ほかの書き込みより前に呼んでよい。</para>
    /// <para>所有を持たない経路（Service API の同期経路など）では何もしない。</para>
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>確認が終わると完了するタスク。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有の世代が一致しないとき。</exception>
    public Task EnsureOwnershipHeldAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct) =>
        EnsureOwnershipHeldWithGenerationAsync(uow, executionId, ownerGeneration: null, ct);

    /// <summary>
    /// 所有を持って始めた処理が、このプロセスでまだ同じ所有を持っているかを確かめる。手放していれば <see cref="ExecutionOwnershipLostException"/> を投げる。
    /// </summary>
    /// <remarks>
    /// 親を Checkpoint から載せ直すと、Fork 展開の通知がもう一度出て、その待機の保存が今の処理の所有を手放すことがある。
    /// 気付かずに続けると、所有なしの経路に入り、終端を記録できないまま実行が止まる。例外にすれば、保存済みの Checkpoint から取り直せる。
    /// </remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="source">処理の入口で控えた値。所有を持たずに始めた経路は null で、何も確かめない。</param>
    /// <exception cref="ExecutionOwnershipLostException">所有を手放していたか、別の世代になっていたとき。</exception>
    public void EnsureSessionStillOwned(Guid executionId, ExecutionGraphSource? source)
    {
        if (source is not null && ownership.GetGenerationOrNull(executionId) != source.OwnerGeneration)
            throw ExecutionOwnershipLostException.ForGeneration(executionId, source.OwnerGeneration);
    }

    /// <summary>
    /// 控えた世代（null ならトラッカーの世代）で所有の行をロックし、所有を失っていれば <see cref="ExecutionOwnershipLostException"/> を投げる。
    /// </summary>
    /// <remarks>世代を控えていない（null）で、トラッカーにも所有が無ければ何もしない。</remarks>
    private async Task EnsureOwnershipHeldWithGenerationAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long? ownerGeneration,
        CancellationToken ct)
    {
        long generation;
        if (ownerGeneration is { } captured)
            generation = captured;
        else if (!ownership.TryGet(executionId, out _, out generation))
            return;

        if (await checkpointStore.TryLockOwnershipAsync(uow, executionId, generation, ct).ConfigureAwait(false)
            is not ExecutionOwnershipLockResult.Held)
        {
            throw ExecutionOwnershipLostException.ForGeneration(executionId, generation);
        }
    }

    /// <summary>
    /// Engine から runtime checkpoint を export し永続化する。
    /// </summary>
    /// <remarks>
    /// 所有中と、所有を手放した後に残った Engine は、その世代が DB と一致するときだけ保存する。どちらでもなければ通常 upsert。export が null のときは false。
    /// </remarks>
    /// <param name="uow">単位作業（UoW）。</param>
    /// <param name="engineExecutionId">Engine 上の実行 ID 文字列。</param>
    /// <param name="executionId">永続化側の実行 UUID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>保存できたとき true。export 失敗または世代衝突時は false。</returns>
    public async Task<bool> UpsertRuntimeCheckpointAsync(
        ICoreUnitOfWork uow,
        string engineExecutionId,
        Guid executionId,
        CancellationToken ct)
    {
        var engineGeneration = ownership.GetEngineGenerationOrNull(executionId);
        var checkpoint = engine.ExportCheckpoint(engineExecutionId);
        if (checkpoint is null)
        {
            logger.ExportCheckpointNullWithDurableWaits(engineExecutionId);
            return false;
        }

        var json = JsonSerializer.Serialize(checkpoint, JsonSerializerProfiles.CamelCase);
        var updatedAt = DateTime.UtcNow;
        if (engineGeneration is { } generation)
        {
            return await checkpointStore.TryUpsertRuntimeWithGenerationAsync(
                    uow,
                    new ExecutionCheckpointRuntimeUpsert(
                        executionId,
                        generation,
                        json,
                        checkpoint.SchemaVersion,
                        updatedAt),
                    ct)
                .ConfigureAwait(false);
        }

        await checkpointStore.UpsertAsync(
            uow,
            new ExecutionCheckpointDocument
            {
                ExecutionId = executionId,
                CheckpointJson = json,
                SchemaVersion = checkpoint.SchemaVersion,
                UpdatedAt = updatedAt
            },
            ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// 実行をキャンセルする。HTTP 受理時は work queue、Worker / 同期経路は Engine Cancel と投影更新を行う。
    /// </summary>
    /// <param name="idOrUuid">表示 ID または UUID。</param>
    /// <param name="idempotencyKey">冪等キー（任意）。</param>
    /// <param name="requestContext">HTTP / Worker 文脈。</param>
    /// <param name="ct">キャンセル。</param>
    /// <exception cref="NotFoundException">実行が見つからないとき。</exception>
    /// <returns>キャンセルの受け付けが終わると完了するタスク。</returns>
    public async Task CancelAsync(
        string idOrUuid,
        string? idempotencyKey,
        CommandRequestContext requestContext,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requestContext);

        var tenantKey = tenantContext.GetRequiredTenantKey();
        var tenantId = tenantContext.GetRequiredTenantId();
        var dedupKey = idempotency.CreateKey(tenantKey, idempotencyKey, requestContext.Method, requestContext.Path);

        if (await idempotency.HasValidCommandDedupAsync(dedupKey, ct).ConfigureAwait(false))
            return;

        var uuid = await displayIds.ResolveAsync(DisplayIdResourceTypes.Execution, idOrUuid, ct).ConfigureAwait(false);
        if (uuid is null)
            throw new NotFoundException(ExecutionValidationMessages.ExecutionNotFound);

        var execution = await GetRequiredExecutionAsync(tenantId, uuid.Value, ct).ConfigureAwait(false);

        await authorization.EnsureExecutionMutationWriteAsync(execution, ct).ConfigureAwait(false);
        await authorization.EnsureCanMutateOnExecutionProjectAsync(tenantId, execution.DefinitionId, ct)
            .ConfigureAwait(false);
        await authorization.EnsureResourceGrantForExistingExecutionAsync(tenantId, execution.DefinitionId, ct)
            .ConfigureAwait(false);

        var auditOrigin = await auditContext.ResolveOriginAsync(requestContext, ct).ConfigureAwait(false);

        // HTTP 受理経路: キューがある場合は Engine を回さず Cancel work item を投入する。
        // WorkflowCancelled は Worker が書くので、受け付けた Actor と相関 ID を work item に写す。
        if (workQueue is not null
            && !string.Equals(requestContext.Method, "WORKER", StringComparison.Ordinal))
        {
            await AcceptCancelAndEnqueueAsync(uuid.Value, dedupKey, auditOrigin, ct).ConfigureAwait(false);
            return;
        }

        // Worker の Cancel は、子への連鎖と Engine の変更より前に、所有の世代を控える。所有が無ければ何もせずに戻す。
        var ownerGeneration = CaptureWorkerOwnerGeneration(uuid.Value, requestContext);

        // WORKER / 同期 Cancel: 未終端子へ Cancel をカスケード（ネストは各層で再帰）。
        if (forkChildCoordinator is not null)
        {
            await forkChildCoordinator
                .CascadeCancelToRunningChildrenAsync(uuid.Value, ct)
                .ConfigureAwait(false);
        }

        await projection.DrainAsync(uuid.Value, ct).ConfigureAwait(false);

        var clientEventId = ClientEventIdResolver.FromIdempotencyKey(idempotencyKey, idGenerator);

        if (await idempotency.TryBeginEventDeliveryOrAbortIfAlreadyAppliedAsync(uuid.Value, clientEventId, ct).ConfigureAwait(false))
            return;

        var unstartedCancel = await TryTerminateUnstartedCancelAsync(
                uuid.Value,
                execution,
                clientEventId,
                dedupKey,
                auditOrigin,
                ownerGeneration,
                ct)
            .ConfigureAwait(false);
        if (unstartedCancel == UnstartedCancelOutcome.Terminated)
            return;

        if (unstartedCancel == UnstartedCancelOutcome.NoLongerUnstarted)
        {
            // 入口で読んだ実行行は古い。終端になっていたら、入口で終端と読めた場合と同じ扱いにするために読み直す。
            execution = await GetRequiredExecutionAsync(tenantId, uuid.Value, ct).ConfigureAwait(false);
        }

        var skipCancelEventAppend = await ApplyEngineCancelAsync(uuid.Value, execution, clientEventId, ownerGeneration, ct)
            .ConfigureAwait(false);

        var cancelPayload = JsonSerializer.Serialize(
            new { tenantId },
            JsonSerializerProfiles.CamelCase);
        var cancelEvent = new CancelEventToRecord(clientEventId, cancelPayload, auditOrigin, skipCancelEventAppend);

        await mutationPersistence.ExecuteSerializableWithRetryAsync(
            tenantId,
            uuid.Value,
            clientEventId,
            async (uow, ctInner) =>
            {
                ExecutionTerminalWriteCheck? terminalCheck = ownerGeneration is { } generation
                    ? await terminalWriteGuard.CheckAsync(uow, uuid.Value, generation, ctInner).ConfigureAwait(false)
                    : null;

                if (terminalCheck is { Decision: not ExecutionTerminalWriteDecision.WriteTerminal } alreadyTerminal)
                {
                    await CompleteCancelOfTerminalExecutionAsync(uow, uuid.Value, alreadyTerminal, cancelEvent, ctInner)
                        .ConfigureAwait(false);
                }
                else
                {
                    await RecordCancelAsync(
                            uow,
                            uuid.Value,
                            tenantId,
                            ownerGeneration,
                            cancelEvent,
                            ctInner)
                        .ConfigureAwait(false);
                }

                await SaveCancelAppliedRecordsAsync(uow, tenantId, uuid.Value, clientEventId, dedupKey, ctInner)
                    .ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>Cancel で残す監査イベント（<c>WorkflowCancelled</c>）の内容。</summary>
    /// <param name="ClientEventId">Cancel の client event ID。</param>
    /// <param name="PayloadJson">監査イベントの payload。</param>
    /// <param name="AuditOrigin">受け付けた Cancel の Actor と相関 ID。</param>
    /// <param name="EngineAlreadyApplied">Engine が同じ Cancel を適用済みだったか。適用済みなら、同じ client event の監査イベントが無いときだけ足す。</param>
    private sealed record CancelEventToRecord(
        Guid ClientEventId,
        string PayloadJson,
        AuditOrigin AuditOrigin,
        bool EngineAlreadyApplied);

    /// <summary>
    /// Worker の Cancel なら、トラッカーから所有の世代を控える。Worker でなければ <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// 控えた世代は、開始前の判定と、書き込みのトランザクションでの終端の前の確かめ（<see cref="ExecutionTerminalWriteGuard"/>）に使う。
    /// 処理の途中でトラッカーが空になったり、同じプロセスが所有を取り直したりしても、自分の世代だけを確かめるため。
    /// </remarks>
    /// <exception cref="ExecutionOwnershipLostException">Worker の Cancel で、所有が無いとき（待機の保存で手放した直後など）。何も変えていない。</exception>
    private long? CaptureWorkerOwnerGeneration(Guid executionId, CommandRequestContext requestContext)
    {
        if (!string.Equals(requestContext.Method, "WORKER", StringComparison.Ordinal))
            return null;

        return RequireOwnerGeneration(executionId);
    }

    /// <summary>トラッカーから所有の世代を控える。このプロセスが所有を持っていなければ例外にする。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <returns>控えた所有の世代。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有が無いとき。</exception>
    private long RequireOwnerGeneration(Guid executionId) =>
        ownership.TryGet(executionId, out _, out var generation)
            ? generation
            : throw new ExecutionOwnershipLostException(
                $"The worker does not hold ownership of execution '{executionId:D}'.");

    /// <summary>
    /// Engine に載せて取り消す。Worker の Cancel で、実行が既に終端で Engine に載っていなければ、Engine を使わない。
    /// </summary>
    /// <remarks>終端の実行は Engine に載せられず例外になるので、載せようとすると work item が試行の上限まで繰り返していた。</remarks>
    /// <returns>Engine が同じ Cancel を適用済みだったとき <see langword="true"/>。Engine を使わなかったときは <see langword="false"/>。</returns>
    private async Task<bool> ApplyEngineCancelAsync(
        Guid executionId,
        ExecutionRow execution,
        Guid clientEventId,
        long? ownerGeneration,
        CancellationToken ct)
    {
        var engineExecutionId = executionId.ToString();
        if (ownerGeneration is not null
            && ExecutionProjectionStatuses.IsTerminal(execution.Status)
            && engine.GetSnapshot(engineExecutionId) is null)
        {
            return false;
        }

        await engineSession.EnsureEngineRuntimeLoadedForMutationAsync(executionId, execution, ct).ConfigureAwait(false);
        var cancelApply = await engine.CancelAsync(engineExecutionId, clientEventId).ConfigureAwait(false);
        return cancelApply.IsAlreadyApplied;
    }

    /// <summary>
    /// 取り消した後の終端を記録し、分岐の子なら親へ知らせ、<c>WorkflowCancelled</c> を残す。
    /// </summary>
    /// <remarks>
    /// Worker の Cancel は終端の記録（<see cref="ExecutionTerminalRecorder"/>）を使い、グラフは投影に任せる。
    /// 所有を持たない同期の経路（work queue の無い構成）は、グラフごと書いて Checkpoint の行を消す。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="ownerGeneration">Worker の Cancel が控えた所有の世代。Worker でなければ null。</param>
    /// <param name="cancelEvent">残す監査イベント。</param>
    /// <param name="ct">キャンセル。</param>
    /// <exception cref="ExecutionOwnershipLostException">Worker の Cancel で、Engine から外れていたとき。</exception>
    private async Task RecordCancelAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        Guid tenantId,
        long? ownerGeneration,
        CancelEventToRecord cancelEvent,
        CancellationToken ct)
    {
        var writtenStatus = ownerGeneration is { } generation
            ? await terminalRecorder.RecordAsync(uow, executionId, generation, ct).ConfigureAwait(false)
            : await WriteUnownedCancelTerminalAsync(uow, executionId, tenantId, ct).ConfigureAwait(false);

        // 取り消す前に Engine が完了していた（Completed）なら、Cancel は適用されていないので WorkflowCancelled を残さない。
        if (writtenStatus is not ExecutionProjectionStatuses.Cancelled)
            return;

        if (!cancelEvent.EngineAlreadyApplied)
        {
            await eventStore
                .AppendAsync(
                    uow,
                    executionId,
                    EventStoreEventType.WorkflowCancelled,
                    cancelEvent.PayloadJson,
                    cancelEvent.AuditOrigin,
                    ct)
                .ConfigureAwait(false);
        }
        else
        {
            await eventStore.TryAppendIfAbsentByClientEventAsync(
                uow,
                executionId,
                cancelEvent.ClientEventId,
                EventStoreEventType.WorkflowCancelled,
                cancelEvent.PayloadJson,
                cancelEvent.AuditOrigin,
                ct).ConfigureAwait(false);
        }
    }

    /// <summary>所有を持たない同期の経路の Cancel で、終端の状態とグラフを書き、Checkpoint の行を消す。</summary>
    /// <returns>書いた投影 status。</returns>
    private async Task<string> WriteUnownedCancelTerminalAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        Guid tenantId,
        CancellationToken ct)
    {
        // 再試行のたびに Engine から投影を作り直し、競合の相手が先に書いた新しいグラフを古い内容で上書きしない。
        var (status, graphJson) = projection.BuildProjectionFromEngine(executionId);
        await projection.WriteProjectionAsync(
                uow,
                executionId,
                tenantId,
                status,
                graphJson,
                source: null,
                nodeIdToClear: null,
                ct)
            .ConfigureAwait(false);
        await checkpointStore.DeleteAsync(uow, executionId, ct).ConfigureAwait(false);
        await NotifyChildTerminalInTransactionAsync(uow, executionId, status, ct).ConfigureAwait(false);
        return status;
    }

    /// <summary>
    /// Worker の Cancel で、実行が既に終端だったときの後始末。状態・グラフ・待機は変えない。
    /// </summary>
    /// <remarks>
    /// <para>状態が <c>Cancelled</c> で <c>WorkflowCancelled</c> がまだ 1 件も無ければ足し、分岐の子なら親へ知らせる（重なっても合流は 1 回しか進まない）。
    /// 同じ Worker の終端の記録が先に <c>Cancelled</c> を書いて Engine から降ろした場合に、監査イベントを失わないため。
    /// <c>Completed</c> などと行き違った Cancel では足さない（U4: <c>cancelRequested</c> が残るだけ）。</para>
    /// <para>Checkpoint の行は消さない。終端の Checkpoint なら、投影が最後のグラフを作るのに使ってから消す。
    /// 所有の獲得が作った空の行なら、セッションの終わりに所有を手放すときに消える。</para>
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="terminalCheck">終端の前の確かめの結果。</param>
    /// <param name="cancelEvent">足すかもしれない監査イベント。</param>
    /// <param name="ct">キャンセル。</param>
    private async Task CompleteCancelOfTerminalExecutionAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        ExecutionTerminalWriteCheck terminalCheck,
        CancelEventToRecord cancelEvent,
        CancellationToken ct)
    {
        if (terminalCheck.Status is not ExecutionProjectionStatuses.Cancelled
            || await eventStore.ExistsAsync(uow, executionId, EventStoreEventType.WorkflowCancelled, ct).ConfigureAwait(false))
        {
            return;
        }

        await eventStore
            .AppendAsync(
                uow,
                executionId,
                EventStoreEventType.WorkflowCancelled,
                cancelEvent.PayloadJson,
                cancelEvent.AuditOrigin,
                ct)
            .ConfigureAwait(false);
        await NotifyChildTerminalInTransactionAsync(uow, executionId, ExecutionProjectionStatuses.Cancelled, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Cancel の HTTP 冪等の記録（あれば）と、配信の記録の適用済みを書く。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="clientEventId">Cancel の client event ID。</param>
    /// <param name="dedupKey">HTTP 冪等キー（WORKER では null になり得る）。</param>
    /// <param name="ct">キャンセル。</param>
    private async Task SaveCancelAppliedRecordsAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        Guid executionId,
        Guid clientEventId,
        CommandDedupKey? dedupKey,
        CancellationToken ct)
    {
        if (dedupKey is { } saveKey)
        {
            var now = DateTime.UtcNow;
            await dedup.SaveAsync(
                uow,
                new CommandDedupRow
                {
                    DedupKey = saveKey.DedupKey,
                    Endpoint = saveKey.Endpoint,
                    IdempotencyKey = saveKey.IdempotencyKey,
                    RequestHash = null,
                    StatusCode = HttpStatus204NoContent,
                    ResponseBody = null,
                    CreatedAt = now,
                    ExpiresAt = now.AddHours(24)
                },
                ct).ConfigureAwait(false);
        }

        var nowUtc = DateTime.UtcNow;
        await eventDeliveryDedup.TryUpdateStatusAsync(
            uow,
            tenantId,
            executionId,
            clientEventId,
            new EventDeliveryDedupStatusUpdate(
                EventDeliveryDedupStatuses.Applied,
                nowUtc,
                AppliedAt: nowUtc,
                ErrorCode: null),
            ct).ConfigureAwait(false);
    }

    /// <summary>テナントの実行を読む。無ければ例外にする。</summary>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>実行行。</returns>
    /// <exception cref="NotFoundException">テナントにその実行が無いとき。</exception>
    private async Task<ExecutionRow> GetRequiredExecutionAsync(Guid tenantId, Guid executionId, CancellationToken ct) =>
        await executor.ExecuteReadOnlyAsync(
                (uow, innerCt) => executions.GetByIdAsync(uow, tenantId, executionId, innerCt),
                ct)
            .ConfigureAwait(false)
        ?? throw new NotFoundException(ExecutionValidationMessages.ExecutionNotFound);

    /// <summary>
    /// 実行に Cancel 受け付けのフラグを立てて Cancel work item を enqueue し、任意で command_dedup を保存する。
    /// </summary>
    /// <remarks>実行の状態と実行グラフは書かない。受け付けは所有を持たないので、書くと、並行する Worker が書いた終端を古い状態に戻しうる。</remarks>
    /// <param name="executionId">対象実行 ID。</param>
    /// <param name="dedupKey">command_dedup キー（任意）。</param>
    /// <param name="auditOrigin">受け付けた Cancel の Actor と相関 ID。work item の列に写す。</param>
    /// <param name="ct">キャンセル。</param>
    private async Task AcceptCancelAndEnqueueAsync(
        Guid executionId,
        CommandDedupKey? dedupKey,
        AuditOrigin auditOrigin,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(workQueue);
        var now = DateTime.UtcNow;
        await executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                if (dedupKey is { } saveKey)
                {
                    await dedup.SaveAsync(
                        uow,
                        new CommandDedupRow
                        {
                            DedupKey = saveKey.DedupKey,
                            Endpoint = saveKey.Endpoint,
                            IdempotencyKey = saveKey.IdempotencyKey,
                            RequestHash = null,
                            StatusCode = HttpStatus204NoContent,
                            ResponseBody = null,
                            CreatedAt = now,
                            ExpiresAt = now.AddHours(24)
                        },
                        innerCt).ConfigureAwait(false);
                }

                await executions.MarkCancelRequestedAsync(uow, executionId, innerCt).ConfigureAwait(false);

                await workQueue.EnqueueAsync(
                    uow,
                    new ExecutionWorkItemRow
                    {
                        WorkItemId = idGenerator.NewSequentialGuid(),
                        ExecutionId = executionId,
                        Kind = ExecutionWorkItemKinds.Cancel,
                        Payload = "{}",
                        AvailableAt = now,
                        Attempts = 0,
                        CreatedAt = now,
                        ActorKind = auditOrigin.Actor.Kind,
                        ActorId = auditOrigin.Actor.Id,
                        CorrelationId = auditOrigin.CorrelationId
                    },
                    innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>Start 用の定義バージョン行を解決する（versionId / version 番号 / latest）。</summary>
    private Task<DefinitionVersionRow?> ResolveStartDefinitionVersionAsync(
        Guid tenantId,
        Guid definitionId,
        StartExecutionRequest request,
        CancellationToken ct) =>
        executor.ExecuteReadOnlyAsync(
            (uow, innerCt) => ResolveStartDefinitionVersionInUowAsync(uow, tenantId, definitionId, request, innerCt),
            ct);

    /// <summary>UoW 内で Start 用定義バージョンを解決する。</summary>
    private async Task<DefinitionVersionRow?> ResolveStartDefinitionVersionInUowAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        Guid definitionId,
        StartExecutionRequest request,
        CancellationToken ct)
    {
        if (request.DefinitionVersionId is { } versionId)
            return await ResolveVersionByIdForAdmissionAsync(uow, tenantId, definitionId, versionId, ct)
                .ConfigureAwait(false);

        if (request.DefinitionVersion is { } versionNumber)
            return await ResolveVersionByNumberForAdmissionAsync(uow, tenantId, definitionId, versionNumber, ct)
                .ConfigureAwait(false);

        var latest = await definitions
            .GetLatestForApiAsync(uow, tenantId, definitionId, ct)
            .ConfigureAwait(false);
        return latest?.Version;
    }

    /// <summary>versionId 指定の受理。親定義が Active であることと定義所属を検証する。</summary>
    private async Task<DefinitionVersionRow?> ResolveVersionByIdForAdmissionAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        Guid definitionId,
        Guid versionId,
        CancellationToken ct)
    {
        var byId = await definitions
            .GetVersionForExecutionByIdAsync(uow, tenantId, versionId, ct)
            .ConfigureAwait(false);
        if (byId is null || byId.DefinitionId != definitionId)
            return null;

        return await EnsureActiveParentForAdmissionAsync(uow, tenantId, definitionId, ct).ConfigureAwait(false)
            ? byId
            : null;
    }

    /// <summary>version 番号指定の受理。親定義が Active であることを検証する。</summary>
    private async Task<DefinitionVersionRow?> ResolveVersionByNumberForAdmissionAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        Guid definitionId,
        int versionNumber,
        CancellationToken ct)
    {
        var byNumber = await definitions
            .GetVersionForExecutionAsync(uow, tenantId, definitionId, versionNumber, ct)
            .ConfigureAwait(false);
        if (byNumber is null)
            return null;

        return await EnsureActiveParentForAdmissionAsync(uow, tenantId, definitionId, ct).ConfigureAwait(false)
            ? byNumber
            : null;
    }

    /// <summary>親定義が API 向け Active（latest）として存在するか。</summary>
    private async Task<bool> EnsureActiveParentForAdmissionAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        Guid definitionId,
        CancellationToken ct)
    {
        var active = await definitions
            .GetLatestForApiAsync(uow, tenantId, definitionId, ct)
            .ConfigureAwait(false);
        return active is not null;
    }

    /// <summary>
    /// 永続化された定義バージョンからコンパイル済み定義を復元する。
    /// </summary>
    /// <param name="versionRow">定義バージョン行。</param>
    /// <returns>コンパイル済みワークフロー定義。</returns>
    /// <exception cref="InvalidOperationException">格納 YAML / JSON が不正なとき。</exception>
    public CompiledWorkflowDefinition RestoreCompiledDefinitionFromVersion(DefinitionVersionRow versionRow)
    {
        try
        {
            return compiler.RestoreFromStoredVersion(versionRow.SourceYaml, versionRow.CompiledJson);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(ExecutionValidationMessages.StoredDefinitionVersionInvalid, ex);
        }
    }

    /// <summary>Start リクエスト本文の正規化 SHA-256（hex）を返す。</summary>
    private static string ComputeStartRequestHash(StartExecutionRequest request)
    {
        var normalized = JsonSerializer.Serialize(
            new
            {
                definitionId = request.DefinitionId,
                definitionVersion = request.DefinitionVersion,
                definitionVersionId = request.DefinitionVersionId,
                input = request.Input
            },
            JsonSerializerProfiles.CamelCase);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    /// <summary>
    /// Queued Start で <c>engine.Start</c> を呼ばない条件。
    /// Cancel / 終端に加え、非空 graph・正当な checkpoint・同一プロセス載荷を含む。
    /// </summary>
    private static bool ShouldSkipQueuedStart(
        ExecutionRow execution,
        bool hasNonEmptyGraph,
        bool hasValidCheckpoint,
        bool isEngineHydrated) =>
        execution.CancelRequested
        || ExecutionProjectionStatuses.IsTerminal(execution.Status)
        || hasNonEmptyGraph
        || hasValidCheckpoint
        || isEngineHydrated;

    /// <summary>Queued Start を no-op したときの現行投影応答を組み立てる。</summary>
    private async Task<ExecutionResponse> CreateQueuedStartSkipResponseAsync(
        ExecutionRow execution,
        Guid definitionId,
        CancellationToken ct)
    {
        var graphId = await displayIds
            .GetDisplayIdAsync(DisplayIdResourceTypes.Definition, definitionId.ToString("D"), ct)
            .ConfigureAwait(false)
            ?? definitionId.ToString("D");
        var displayId = await displayIds
            .GetDisplayIdAsync(DisplayIdResourceTypes.Execution, execution.ExecutionId.ToString("D"), ct)
            .ConfigureAwait(false)
            ?? execution.ExecutionId.ToString("D");
        return new ExecutionResponse
        {
            DisplayId = displayId,
            ResourceId = execution.ExecutionId,
            GraphId = graphId,
            Status = ExecutionStatusMapper.ToContract(execution.Status),
            StartedAt = execution.StartedAt,
            UpdatedAt = execution.UpdatedAt,
            CancelRequested = execution.CancelRequested,
            RestartLost = execution.RestartLost
        };
    }

    /// <summary>
    /// 開始の work item を取り直したとき、最初の待機より前でプロセスが止まった（取り残された）実行かどうか。
    /// </summary>
    /// <remarks>
    /// <para>Cancel 済み・終端は呼び出し側で先に除いている。ここでは、実行グラフが空でない（開始済み）、同じプロセスの Engine に載っていない、
    /// 正当な runtime checkpoint が無い（待機に達していない）、完了済みの待機のノードが無い、のすべてを満たすときだけ中断とみなす。</para>
    /// <para>完了済みの待機のノードを除くのは、HTTP のノード再開の後を Service API が所有なしで動かしている実行を失敗にしないためである。
    /// ノードの再開は、待機のノードの完了と checkpoint の削除を同じトランザクションで書く。所有を取れた後にだけ呼ばれるので、ほかの Worker が動かしている実行も来ない。</para>
    /// </remarks>
    /// <param name="hydration">取り直したときに読んだ載荷状態。</param>
    /// <returns>中断として Failed にするとき <see langword="true"/>。</returns>
    private static bool IsInterruptedBeforeFirstWait(QueuedStartHydration hydration) =>
        hydration.HasNonEmptyGraph
        && !hydration.IsEngineHydrated
        && !hydration.HasValidCheckpoint
        && !hydration.HasCompletedWaitNode;

    /// <summary>
    /// Queued Start を no-op するとき応答を返す。Cancel / 終端のほか、載荷済みも <c>engine.Start</c> しない。
    /// 最初の待機より前でプロセスが止まった実行は、開始をやり直さずに Failed にしてから応答を返す。
    /// </summary>
    /// <param name="execution">最新の実行行。</param>
    /// <param name="definitionId">定義 ID（graph 表示 ID 解決用）。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>スキップするとき応答。起動してよいとき <see langword="null"/>。</returns>
    private async Task<ExecutionResponse?> TryCreateQueuedStartSkipResponseAsync(
        ExecutionRow execution,
        Guid definitionId,
        CancellationToken ct)
    {
        if (ShouldSkipQueuedStart(execution, hasNonEmptyGraph: false, hasValidCheckpoint: false, isEngineHydrated: false))
        {
            logger.QueuedStartSkippedAfterCancel(execution.ExecutionId, execution.TenantId);
            return await CreateQueuedStartSkipResponseAsync(execution, definitionId, ct).ConfigureAwait(false);
        }

        var hydration = await LoadQueuedStartHydrationAsync(execution.ExecutionId, ct).ConfigureAwait(false);
        if (!ShouldSkipQueuedStart(
                execution,
                hydration.HasNonEmptyGraph,
                hydration.HasValidCheckpoint,
                hydration.IsEngineHydrated))
        {
            return null;
        }

        if (IsInterruptedBeforeFirstWait(hydration))
        {
            var (outcome, latest) = await TryFailInterruptedExecutionAsync(execution, ct).ConfigureAwait(false);
            switch (outcome)
            {
                case InterruptedFailOutcome.Failed:
                    return await CreateQueuedStartSkipResponseAsync(latest ?? execution, definitionId, ct).ConfigureAwait(false);
                case InterruptedFailOutcome.CancelledOrTerminal:
                    logger.QueuedStartSkippedAfterCancel(execution.ExecutionId, execution.TenantId);
                    return await CreateQueuedStartSkipResponseAsync(latest ?? execution, definitionId, ct).ConfigureAwait(false);
                case InterruptedFailOutcome.NoLongerInterrupted:
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported interrupted outcome: {outcome}");
            }
        }

        logger.QueuedStartSkippedAlreadyHydrated(execution.ExecutionId, execution.TenantId);
        return await CreateQueuedStartSkipResponseAsync(execution, definitionId, ct).ConfigureAwait(false);
    }

    /// <summary>取り残された実行を Failed にしようとした結果。</summary>
    private enum InterruptedFailOutcome
    {
        /// <summary>Failed にした。</summary>
        Failed,

        /// <summary>トランザクションの中で、Cancel の受け付けか終端を見つけたので何もしなかった。</summary>
        CancelledOrTerminal,

        /// <summary>トランザクションの中で読み直すと、正当な checkpoint か完了済みの待機のノードがあったので何もしなかった。</summary>
        NoLongerInterrupted
    }

    /// <summary>
    /// 取り残された実行を、Engine に載せずに Failed にする。途中だったノードに失敗理由 <c>execution.interrupted</c> を残す。
    /// </summary>
    /// <remarks>
    /// <para>実行の状態・実行グラフ・運用の投影・checkpoint の削除・（子なら）親への通知を 1 つのトランザクションで書く
    /// （<see cref="ApplyUnstartedPermanentFailureAsync"/>）。work item の Complete は呼び出し元の Worker が後で行う。
    /// Complete の前にプロセスが止まっても、次の取り直しでは終端なので何もしない（冪等）。</para>
    /// <para>トランザクションの最初に、終端でなく Cancel も受け付けていない実行の行をロックする（<see cref="IExecutionRepository.TryLockActiveUncancelledAsync"/>）。
    /// ロックできなければ何もしない。読んでから書くと、判定のあとにコミットした Cancel の受け付けを Failed の書き込みで消すためである。</para>
    /// <para>ロックの後に checkpoint と実行グラフを読み直し、中断の条件をもう一度確かめる。HTTP のノード再開は、実行の行を更新してから
    /// 待機のノードの完了と checkpoint の削除を同じトランザクションで書くので、ロックの後に読めば再開の途中の状態は見えない。</para>
    /// </remarks>
    /// <param name="execution">取り直したときの実行行。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>結果と、トランザクションの後に読み直した実行行。</returns>
    private async Task<(InterruptedFailOutcome Outcome, ExecutionRow? Latest)> TryFailInterruptedExecutionAsync(
        ExecutionRow execution,
        CancellationToken ct)
    {
        var (outcome, closed) = await executor.ExecuteReadCommittedAsync(
                async (uow, innerCt) =>
                {
                    if (!await executions.TryLockActiveUncancelledAsync(uow, execution.ExecutionId, innerCt)
                            .ConfigureAwait(false))
                    {
                        return (InterruptedFailOutcome.CancelledOrTerminal, (InterruptedExecutionGraphResult?)null);
                    }

                    var current = await executions.GetByIdAsync(uow, execution.TenantId, execution.ExecutionId, innerCt)
                        .ConfigureAwait(false);
                    var state = await ReadQueuedStartPersistedStateAsync(uow, execution.ExecutionId, innerCt)
                        .ConfigureAwait(false);
                    if (current is null
                        || !state.HasNonEmptyGraph
                        || state.HasValidCheckpoint
                        || state.HasCompletedWaitNode)
                    {
                        return (InterruptedFailOutcome.NoLongerInterrupted, null);
                    }

                    var result = InterruptedExecutionGraph.CloseOpenNodes(state.GraphJson, DateTime.UtcNow);
                    await ApplyUnstartedPermanentFailureAsync(uow, current, result.GraphJson, ownerGeneration: null, innerCt)
                        .ConfigureAwait(false);
                    return (InterruptedFailOutcome.Failed, result);
                },
                ct)
            .ConfigureAwait(false);

        if (closed is not null)
        {
            logger.InterruptedExecutionMarkedFailed(
                execution.ExecutionId,
                execution.TenantId,
                closed.ClosedNodes.Count,
                closed.ClosedNodes.Select(node => node.NodeName).FirstOrDefault() ?? string.Empty,
                NodeFailureCodes.ExecutionInterrupted,
                closed.Parsed);
        }

        var latest = outcome == InterruptedFailOutcome.NoLongerInterrupted
            ? null
            : await executor.ExecuteReadOnlyAsync(
                    (uow, innerCt) => executions.GetByIdAsync(uow, execution.TenantId, execution.ExecutionId, innerCt),
                    ct)
                .ConfigureAwait(false);
        return (outcome, latest);
    }

    /// <summary>
    /// snapshot / checkpoint / 同一プロセス Engine から queued Start の載荷状態を読む。
    /// </summary>
    private async Task<QueuedStartHydration> LoadQueuedStartHydrationAsync(Guid executionId, CancellationToken ct)
    {
        var isEngineHydrated = engine.GetSnapshot(executionId.ToString()) is not null;
        var state = await executor.ExecuteReadOnlyAsync(
                (uow, innerCt) => ReadQueuedStartPersistedStateAsync(uow, executionId, innerCt),
                ct)
            .ConfigureAwait(false);

        return new QueuedStartHydration(
            state.HasNonEmptyGraph,
            state.HasValidCheckpoint,
            isEngineHydrated,
            state.HasCompletedWaitNode);
    }

    /// <summary>
    /// 永続化した checkpoint と実行グラフから、開始の work item の判定に使う値を読む。checkpoint を先に、実行グラフを後に読む。
    /// </summary>
    /// <remarks>
    /// HTTP のノード再開は、待機のノードの完了（実行グラフ）と checkpoint の削除を同じトランザクションで書く。
    /// トランザクションを張らない読み取りでも、この順なら「checkpoint は消えたが待機は未完了」という組は見えない（checkpoint が消えて見えるなら、その後に読む実行グラフも再開後になる）。
    /// 完了済みの待機のノードは、checkpoint が無く実行グラフが空でないときだけ調べる（JSON の解析を省く）。
    /// </remarks>
    private async Task<QueuedStartPersistedState> ReadQueuedStartPersistedStateAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        CancellationToken ct)
    {
        var checkpoint = await checkpointStore.GetByExecutionIdAsync(uow, executionId, ct).ConfigureAwait(false);
        var snapshot = await executions.GetSnapshotByExecutionIdAsync(uow, executionId, ct).ConfigureAwait(false);
        var graphJson = snapshot?.GraphJson;
        var hasNonEmptyGraph = HasNonEmptyExecutionGraph(graphJson);
        var hasValidCheckpoint = HasValidRuntimeCheckpoint(checkpoint?.CheckpointJson);
        var hasCompletedWaitNode = hasNonEmptyGraph
            && !hasValidCheckpoint
            && InterruptedExecutionGraph.HasCompletedWaitNode(graphJson);
        return new QueuedStartPersistedState(graphJson, hasNonEmptyGraph, hasValidCheckpoint, hasCompletedWaitNode);
    }

    /// <summary>開始の work item の判定に使う、永続化した状態。</summary>
    /// <param name="GraphJson">実行グラフ JSON。無ければ null。</param>
    /// <param name="HasNonEmptyGraph">実行グラフが空でない。</param>
    /// <param name="HasValidCheckpoint">正当な runtime checkpoint がある。</param>
    /// <param name="HasCompletedWaitNode">完了済みの待機のノードがある（checkpoint が無く実行グラフが空でないときだけ調べる）。</param>
    private readonly record struct QueuedStartPersistedState(
        string? GraphJson,
        bool HasNonEmptyGraph,
        bool HasValidCheckpoint,
        bool HasCompletedWaitNode);

    /// <summary>AcceptStart が書く空グラフ定数と欠落以外を載荷済みとみなす。</summary>
    private static bool HasNonEmptyExecutionGraph(string? graphJson) =>
        !string.IsNullOrWhiteSpace(graphJson)
        && !string.Equals(graphJson, EmptyGraphJson, StringComparison.Ordinal);

    /// <summary>既存の runtime checkpoint 解析と同じ「正当」判定を使う。</summary>
    private static bool HasValidRuntimeCheckpoint(string? checkpointJson) =>
        ExecutionEngineSession.TryParseRuntimeCheckpoint(checkpointJson, out _, out _);

    /// <summary>開始の work item を取り直したときに読んだ載荷状態。</summary>
    /// <param name="HasNonEmptyGraph">実行グラフが空でない（開始済み）。</param>
    /// <param name="HasValidCheckpoint">正当な runtime checkpoint がある（待機または物理の合流に達した）。</param>
    /// <param name="IsEngineHydrated">同じプロセスの Engine に載っている。</param>
    /// <param name="HasCompletedWaitNode">実行グラフに完了済みの待機のノードがある（待機から再開した後）。</param>
    private readonly record struct QueuedStartHydration(
        bool HasNonEmptyGraph,
        bool HasValidCheckpoint,
        bool IsEngineHydrated,
        bool HasCompletedWaitNode);

    /// <summary>未分類上限の投影更新結果。</summary>
    private enum AttemptLimitOutcome
    {
        None,
        RestartLost,
        Failed
    }

    /// <summary>開始前の Cancel の結果。</summary>
    private enum UnstartedCancelOutcome
    {
        /// <summary>判定の時点で開始前でなかった（Engine に載っている、終端、正当な checkpoint がある）。</summary>
        NotUnstarted,

        /// <summary>開始前と判定したが、書き込みのトランザクションで確かめ直すと開始前でなくなっていた。何も書いていない。</summary>
        NoLongerUnstarted,

        /// <summary>開始前として Cancelled にした。</summary>
        Terminated
    }

    /// <summary>
    /// 未 Start（正当な runtime checkpoint が無い）なら hydrate せず Cancelled 終端する。
    /// </summary>
    /// <remarks>ここでの判定は書き込みの前の絞り込みで、確定はしない。書き込みのトランザクションで確かめ直す（<see cref="TerminateUnstartedAsCancelledAsync"/>）。</remarks>
    /// <param name="executionId">対象実行 ID。</param>
    /// <param name="execution">終端前の実行行。</param>
    /// <param name="clientEventId">Cancelled 事実の client event ID。</param>
    /// <param name="dedupKey">HTTP 冪等キー（WORKER では null になり得る）。</param>
    /// <param name="auditOrigin">WorkflowCancelled に残す Actor と相関 ID。</param>
    /// <param name="ownerGeneration">Worker の Cancel が入口で控えた所有の世代。Worker でなければ null。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>結果。<see cref="UnstartedCancelOutcome.Terminated"/> 以外は協調 Cancel へ進む。</returns>
    private async Task<UnstartedCancelOutcome> TryTerminateUnstartedCancelAsync(
        Guid executionId,
        ExecutionRow execution,
        Guid clientEventId,
        CommandDedupKey? dedupKey,
        AuditOrigin auditOrigin,
        long? ownerGeneration,
        CancellationToken ct)
    {
        if (engine.GetSnapshot(executionId.ToString()) is not null)
            return UnstartedCancelOutcome.NotUnstarted;
        if (ExecutionProjectionStatuses.IsTerminal(execution.Status))
            return UnstartedCancelOutcome.NotUnstarted;

        var checkpointDocument = await executor.ExecuteReadOnlyAsync(
                (uow, innerCt) => checkpointStore.GetByExecutionIdAsync(uow, executionId, innerCt),
                ct)
            .ConfigureAwait(false);
        if (HasValidRuntimeCheckpoint(checkpointDocument?.CheckpointJson))
            return UnstartedCancelOutcome.NotUnstarted;

        var terminated = await TerminateUnstartedAsCancelledAsync(
                executionId,
                execution,
                clientEventId,
                dedupKey,
                auditOrigin,
                ownerGeneration,
                ct)
            .ConfigureAwait(false);
        return terminated ? UnstartedCancelOutcome.Terminated : UnstartedCancelOutcome.NoLongerUnstarted;
    }

    /// <summary>
    /// Engine 未載荷かつ正当な runtime checkpoint が無い Cancel を hydrate せず Cancelled 終端する。
    /// </summary>
    /// <param name="executionId">対象実行 ID。</param>
    /// <param name="execution">終端前の実行行。</param>
    /// <param name="clientEventId">Cancelled 事実の client event ID。</param>
    /// <param name="dedupKey">HTTP 冪等キー（WORKER では null になり得る）。</param>
    /// <param name="auditOrigin">WorkflowCancelled に残す Actor と相関 ID。</param>
    /// <param name="ownerGeneration">Worker の Cancel が入口で控えた所有の世代。null ならトラッカーの世代で確かめる。</param>
    /// <param name="ct">キャンセル。</param>
    /// <remarks>
    /// <para>残 Start work item を同一 UoW で Complete し、所有 seed の空 checkpoint を削除する。
    /// HTTP 204 時点では呼ばない（Cancelled 事実は本終端時）。</para>
    /// <para>分岐の子なら、同じ UoW で枝を Cancelled にして親へ知らせる（<see cref="NotifyChildTerminalInTransactionAsync"/>）。
    /// 知らせないと枝が Running のまま残り、親の合流が待ち続ける。さらに下の子への Cancel は、<see cref="CancelAsync"/> がこの判定より前に積むので、ここでは積まない。</para>
    /// <para>呼び出し元の判定は別のトランザクションの読み取りなので、書く前に同じトランザクションで確かめ直す。順に、
    /// 終端でない実行行のロック（<see cref="IExecutionRepository.TryLockActiveAsync"/>）、所有の確認（<see cref="EnsureOwnershipHeldAsync"/>）、
    /// checkpoint の読み直しを行う。終端になっていたか正当な checkpoint があれば、何も書かずに <see langword="false"/> を返す。
    /// 判定のあとに所有を失った Worker が、別の Worker の進めた実行を Cancelled で上書きし、checkpoint を消すことを防ぐ。</para>
    /// <para>ロックの順序は、投影の更新と同じ <c>executions</c> → 所有行である。逆にするとデッドロックになる。</para>
    /// </remarks>
    /// <returns>Cancelled にしたとき <see langword="true"/>。開始前でなくなっていて何も書かなかったとき <see langword="false"/>。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有を失っていたとき。トランザクション全体が戻る。</exception>
    private async Task<bool> TerminateUnstartedAsCancelledAsync(
        Guid executionId,
        ExecutionRow execution,
        Guid clientEventId,
        CommandDedupKey? dedupKey,
        AuditOrigin auditOrigin,
        long? ownerGeneration,
        CancellationToken ct)
    {
        var cancelPayload = JsonSerializer.Serialize(
            new { tenantId = execution.TenantId },
            JsonSerializerProfiles.CamelCase);

        var terminated = await executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                if (!await executions.TryLockActiveAsync(uow, executionId, innerCt).ConfigureAwait(false))
                    return false;

                await EnsureOwnershipHeldWithGenerationAsync(uow, executionId, ownerGeneration, innerCt).ConfigureAwait(false);

                var checkpoint = await checkpointStore.GetByExecutionIdAsync(uow, executionId, innerCt)
                    .ConfigureAwait(false);
                if (HasValidRuntimeCheckpoint(checkpoint?.CheckpointJson))
                    return false;

                var snapshot = await executions.GetSnapshotByExecutionIdAsync(uow, executionId, innerCt)
                    .ConfigureAwait(false);
                var graphJson = snapshot?.GraphJson ?? EmptyGraphJson;

                await projection.WriteProjectionAsync(
                        uow,
                        executionId,
                        execution.TenantId,
                        ExecutionProjectionStatuses.Cancelled,
                        graphJson,
                        source: null,
                        nodeIdToClear: null,
                        innerCt)
                    .ConfigureAwait(false);
                await eventStore
                    .AppendAsync(
                        uow,
                        executionId,
                        EventStoreEventType.WorkflowCancelled,
                        cancelPayload,
                        auditOrigin,
                        innerCt)
                    .ConfigureAwait(false);

                if (workQueue is not null)
                {
                    await workQueue.CompleteIncompleteStartItemsAsync(uow, executionId, innerCt)
                        .ConfigureAwait(false);
                }

                await checkpointStore.DeleteAsync(uow, executionId, innerCt).ConfigureAwait(false);
                await NotifyChildTerminalInTransactionAsync(
                        uow,
                        executionId,
                        ExecutionProjectionStatuses.Cancelled,
                        innerCt)
                    .ConfigureAwait(false);

                if (dedupKey is { } saveKey)
                {
                    var now = DateTime.UtcNow;
                    await dedup.SaveAsync(
                        uow,
                        new CommandDedupRow
                        {
                            DedupKey = saveKey.DedupKey,
                            Endpoint = saveKey.Endpoint,
                            IdempotencyKey = saveKey.IdempotencyKey,
                            RequestHash = null,
                            StatusCode = HttpStatus204NoContent,
                            ResponseBody = null,
                            CreatedAt = now,
                            ExpiresAt = now.AddHours(24)
                        },
                        innerCt).ConfigureAwait(false);
                }

                var nowUtc = DateTime.UtcNow;
                await eventDeliveryDedup.TryUpdateStatusAsync(
                    uow,
                    execution.TenantId,
                    executionId,
                    clientEventId,
                    new EventDeliveryDedupStatusUpdate(
                        EventDeliveryDedupStatuses.Applied,
                        nowUtc,
                        AppliedAt: nowUtc,
                        ErrorCode: null),
                    innerCt).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);

        if (terminated)
            logger.UnstartedCancelTerminated(executionId, execution.TenantId);
        else
            logger.UnstartedCancelNoLongerUnstarted(executionId, execution.TenantId);

        return terminated;
    }

    /// <summary>
    /// Engine に載せる前の恒久失敗として投影を Failed にする。すでに終端なら触らない。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>投影の更新が終わると完了するタスク。</returns>
    /// <remarks>
    /// Worker が所有を取った後の失敗にだけ使う。入口で所有の世代を控え、無ければ何もせずに <see cref="ExecutionOwnershipLostException"/> にする。
    /// 所有の無い Worker が、ほかの Worker の進めている実行を Failed にしないため。書くときは控えた世代で確かめる。
    /// </remarks>
    /// <exception cref="ExecutionOwnershipLostException">所有が無いか、所有を失っていたとき。何も書かない。</exception>
    public async Task MarkUnstartedPermanentFailureAsync(Guid executionId, CancellationToken ct)
    {
        var ownerGeneration = RequireOwnerGeneration(executionId);
        await authorization.EnsureExecutionsWriteAsync(ct).ConfigureAwait(false);
        var tenantId = tenantContext.GetRequiredTenantId();

        var marked = await executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                // 読んでから書く間に、並行する Cancel の終端を Failed で上書きしないように、先にロックする。
                if (!await executions.TryLockActiveAsync(uow, executionId, innerCt).ConfigureAwait(false))
                    return false;

                var execution = await executions.GetByIdAsync(uow, tenantId, executionId, innerCt)
                    .ConfigureAwait(false);
                if (execution is null)
                    return false;

                var snapshot = await executions.GetSnapshotByExecutionIdAsync(uow, executionId, innerCt)
                    .ConfigureAwait(false);
                await ApplyUnstartedPermanentFailureAsync(uow, execution, snapshot?.GraphJson, ownerGeneration, innerCt)
                    .ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);

        if (marked)
            logger.UnstartedPermanentFailureMarked(executionId, tenantId);
    }

    /// <summary>
    /// 未分類例外の試行上限。載荷済みなら Failed にせず checkpoint を残し <c>restartLost</c> を付ける。
    /// 未載荷なら <see cref="MarkUnstartedPermanentFailureAsync"/> と同じ。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>投影の更新が終わると完了するタスク。</returns>
    /// <remarks>所有の扱いは <see cref="MarkUnstartedPermanentFailureAsync"/> と同じ。</remarks>
    /// <exception cref="ExecutionOwnershipLostException">所有が無いか、所有を失っていたとき。何も書かない。</exception>
    public async Task MarkUnclassifiedAttemptLimitAsync(Guid executionId, CancellationToken ct)
    {
        var ownerGeneration = RequireOwnerGeneration(executionId);
        await authorization.EnsureExecutionsWriteAsync(ct).ConfigureAwait(false);
        var tenantId = tenantContext.GetRequiredTenantId();

        var outcome = await executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                // 恒久の失敗と同じく、先にロックしてから読む。
                if (!await executions.TryLockActiveAsync(uow, executionId, innerCt).ConfigureAwait(false))
                    return AttemptLimitOutcome.None;

                var execution = await executions.GetByIdAsync(uow, tenantId, executionId, innerCt)
                    .ConfigureAwait(false);
                if (execution is null)
                    return AttemptLimitOutcome.None;

                var snapshot = await executions.GetSnapshotByExecutionIdAsync(uow, executionId, innerCt)
                    .ConfigureAwait(false);
                var checkpoint = await checkpointStore.GetByExecutionIdAsync(uow, executionId, innerCt)
                    .ConfigureAwait(false);
                var hydrated = HasNonEmptyExecutionGraph(snapshot?.GraphJson)
                    || HasValidRuntimeCheckpoint(checkpoint?.CheckpointJson);
                if (hydrated)
                {
                    await EnsureOwnershipHeldWithGenerationAsync(uow, executionId, ownerGeneration, innerCt)
                        .ConfigureAwait(false);
                    await executions.MarkRestartLostAsync(uow, executionId, innerCt).ConfigureAwait(false);
                    return AttemptLimitOutcome.RestartLost;
                }

                await ApplyUnstartedPermanentFailureAsync(uow, execution, snapshot?.GraphJson, ownerGeneration, innerCt)
                    .ConfigureAwait(false);
                return AttemptLimitOutcome.Failed;
            },
            ct).ConfigureAwait(false);

        switch (outcome)
        {
            case AttemptLimitOutcome.RestartLost:
                logger.HydratedAttemptLimitKeptCheckpoint(executionId, tenantId);
                return;
            case AttemptLimitOutcome.Failed:
                logger.UnstartedPermanentFailureMarked(executionId, tenantId);
                return;
            case AttemptLimitOutcome.None:
                return;
            default:
                throw new InvalidOperationException($"Unsupported attempt limit outcome: {outcome}");
        }
    }

    /// <summary>
    /// 未載荷の恒久／上限失敗、またはプロセスの停止で中断した実行として Failed にし checkpoint を削除する。
    /// 分岐の子なら、同じトランザクションで分岐を Failed にし、親へ <c>child.completed</c> の Resume を積む。
    /// 物理分岐の親なら、同じトランザクションで未終端の子へ Cancel を積む。
    /// </summary>
    /// <remarks>
    /// 開始できなかった子と中断した子も、分岐の子なら同じ UoW で枝を Failed にして親へ知らせる（<see cref="NotifyChildTerminalInTransactionAsync"/>）。
    /// 知らせないと、分岐が Running のまま残り、親の合流が待ち続ける。
    /// Fork を展開した直後、親の checkpoint を保存する前にプロセスが止まった親は、中断として Failed になる一方で子が動き続けるので、子へ Cancel を積む（子が無ければ何もしない）。
    /// 所有を失った Worker が、別の Worker の進めた実行を Failed にしないように、実行の状態を書いた後・checkpoint の削除の前に所有を確かめる（<see cref="EnsureOwnershipHeldAsync"/>）。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="execution">終端にする実行行。</param>
    /// <param name="graphJson">書き込む実行グラフ JSON。null なら空のグラフ。</param>
    /// <param name="ownerGeneration">呼び出し元が控えた所有の世代。null ならトラッカーの世代で確かめる。</param>
    /// <param name="innerCt">キャンセル。</param>
    /// <exception cref="ExecutionOwnershipLostException">所有を失っていたとき。トランザクション全体を戻す。</exception>
    private async Task ApplyUnstartedPermanentFailureAsync(
        ICoreUnitOfWork uow,
        ExecutionRow execution,
        string? graphJson,
        long? ownerGeneration,
        CancellationToken innerCt)
    {
        graphJson ??= EmptyGraphJson;
        await projection.WriteProjectionAsync(
                uow,
                execution.ExecutionId,
                execution.TenantId,
                ExecutionProjectionStatuses.Failed,
                graphJson,
                source: null,
                nodeIdToClear: null,
                innerCt)
            .ConfigureAwait(false);
        await EnsureOwnershipHeldWithGenerationAsync(uow, execution.ExecutionId, ownerGeneration, innerCt)
            .ConfigureAwait(false);
        await checkpointStore.DeleteAsync(uow, execution.ExecutionId, innerCt).ConfigureAwait(false);
        await NotifyChildTerminalInTransactionAsync(
                uow,
                execution.ExecutionId,
                ExecutionProjectionStatuses.Failed,
                innerCt)
            .ConfigureAwait(false);

        if (forkChildCoordinator is not null)
        {
            await forkChildCoordinator
                .CascadeCancelToRunningChildrenAsync(uow, execution.ExecutionId, innerCt)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Engine の終端を通らずに終端にした実行（Cancel した子、開始前の Cancel、開始できなかった子、中断した子）が分岐の子なら、
    /// 同じ UoW で枝の状態を書いて親へ <c>child.completed</c> の Resume を予約する。
    /// </summary>
    /// <remarks>
    /// <para>この実行は、Engine の終端の記録と一緒に親へ知らせる経路（<see cref="ExecutionTerminalRecorder"/>）に乗らないか、乗るとは限らない。
    /// 両方から知らせても、枝は書き直さず、親への Resume が重なるだけで合流は 1 回しか進まない。
    /// 失敗か取り消しの子は output・states・vars を合流に使わないので null で知らせる。分岐の子でなければ通知は何もしない。</para>
    /// <para>さらに下の子への Cancel は積まない。必要な経路が呼び出し側で積む（Cancel は <see cref="CancelAsync"/> が開始前の判定より前に積み、
    /// 開始できなかった子と中断した子は <see cref="ApplyUnstartedPermanentFailureAsync"/> が積む）。</para>
    /// <para>Fork の調整役が無い構成（<c>forkChildCoordinator</c> が null）では何もしない。</para>
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">終端にした実行 ID。</param>
    /// <param name="status">枝に書く終端の状態（Cancelled または Failed）。</param>
    /// <param name="innerCt">キャンセル。</param>
    /// <returns>通知を積み終えると完了するタスク。</returns>
    private async Task NotifyChildTerminalInTransactionAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        string status,
        CancellationToken innerCt)
    {
        if (forkChildCoordinator is null)
            return;

        await forkChildCoordinator
            .NotifyChildTerminalAsync(
                uow,
                executionId,
                status,
                outputJson: null,
                statesJson: null,
                varsJson: null,
                innerCt)
            .ConfigureAwait(false);
    }

    /// <summary>投影ステータスが終端（Succeeded / Failed / Cancelled 等）かどうか。</summary>
    /// <param name="status">投影 status 文字列。</param>
    /// <returns>終端なら true。</returns>
    internal static bool IsTerminalExecutionProjectionStatus(string status) =>
        ExecutionProjectionStatuses.IsTerminal(status);

    /// <summary>同一プロセス Start の入力束。</summary>
    /// <remarks><see cref="AuditOrigin"/> は新規 Start の WorkflowStarted だけに使う。</remarks>
    private sealed record ExecuteStartInProcessArgs(
        StartExecutionRequest Request,
        string RequestHash,
        CommandDedupKey? DedupKey,
        Guid TenantId,
        Guid DefinitionId,
        DefinitionVersionRow VersionRow,
        Guid? ExecutionId,
        InheritedChildStart? Inherited = null)
    {
        /// <summary>
        /// 新規 Start の WorkflowStarted に残す Actor と相関 ID。受理済みの Start（QueuedStart）は
        /// WorkflowStarted を受理時に書き終えているので使わない。
        /// </summary>
        public AuditOrigin AuditOrigin { get; init; } = AuditOrigin.System;

        /// <summary>Hosted Fork の枝の開始のときの指定。Worker の子 Start だけ設定する。</summary>
        public ForkBranchStart? ForkBranch { get; init; }
    }

    /// <summary>キュー受理 Start の入力束。</summary>
    /// <param name="Request">開始リクエスト。</param>
    /// <param name="RequestHash">冪等用リクエストハッシュ。</param>
    /// <param name="DedupKey">command_dedup キー（任意）。</param>
    /// <param name="TenantId">テナント ID。</param>
    /// <param name="DefinitionId">定義 UUID。</param>
    /// <param name="VersionRow">採用する定義バージョン。</param>
    /// <param name="Inherited">親 snapshot 継承。HTTP Start では null。</param>
    private sealed record AcceptStartArgs(
        StartExecutionRequest Request,
        string RequestHash,
        CommandDedupKey? DedupKey,
        Guid TenantId,
        Guid DefinitionId,
        DefinitionVersionRow VersionRow,
        InheritedChildStart? Inherited)
    {
        /// <summary>WorkflowStarted に残す Actor と相関 ID。</summary>
        public required AuditOrigin AuditOrigin { get; init; }
    }

    /// <summary>workflow Action からの子開始で使う親 snapshot。</summary>
    /// <param name="ParentSnapshot">親実行のセキュリティスナップショット。</param>
    /// <param name="ParentDefinitionId">親実行の定義 UUID。</param>
    private sealed record InheritedChildStart(
        ExecutionSecuritySnapshot ParentSnapshot,
        Guid ParentDefinitionId);

    /// <summary>HTTP Start は Live Principal、子開始は親 snapshot を継承する。</summary>
    private Task<ExecutionSecuritySnapshot> CaptureStartSnapshotAsync(
        Guid tenantId,
        Guid definitionId,
        DateTime createdAt,
        InheritedChildStart? inherited,
        CancellationToken ct)
    {
        if (inherited is null)
        {
            return snapshotFactory.CaptureForStartAsync(tenantId, definitionId, createdAt, ct);
        }

        return snapshotFactory.CaptureForChildWorkflowAsync(
            inherited.ParentSnapshot,
            tenantId,
            definitionId,
            inherited.ParentDefinitionId,
            createdAt,
            ct);
    }

    /// <summary>親実行の snapshot を読み、自己参照なら失敗する。</summary>
    /// <param name="tenantId">テナント ID。</param>
    /// <param name="parentExecutionId">親実行 ID。</param>
    /// <param name="childDefinitionId">子定義 UUID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>継承に使う親 snapshot と親定義 UUID。</returns>
    /// <exception cref="NotFoundException">親実行が無い。</exception>
    /// <exception cref="InvalidOperationException">親 snapshot 欠落または自己参照。</exception>
    private async Task<InheritedChildStart> LoadInheritedChildStartAsync(
        Guid tenantId,
        Guid parentExecutionId,
        Guid childDefinitionId,
        CancellationToken ct)
    {
        var parent = await executor.ExecuteReadOnlyAsync(
                (uow, innerCt) => executions.GetByIdAsync(uow, tenantId, parentExecutionId, innerCt),
                ct)
            .ConfigureAwait(false);
        if (parent is null)
            throw new NotFoundException(ExecutionValidationMessages.ExecutionNotFound);

        if (string.IsNullOrWhiteSpace(parent.SecuritySnapshotJson))
            throw new InvalidOperationException(ExecutionValidationMessages.ParentSecuritySnapshotRequired);

        var parentSnapshot = ExecutionSecuritySnapshotJson.TryDeserialize(parent.SecuritySnapshotJson)
            ?? throw new InvalidOperationException(ExecutionValidationMessages.ParentSecuritySnapshotRequired);

        var ancestors = parentSnapshot.AncestorDefinitionIds ?? [];
        if (childDefinitionId == parent.DefinitionId
            || ancestors.Contains(childDefinitionId))
        {
            throw new InvalidOperationException(ExecutionValidationMessages.ChildWorkflowSelfReference);
        }

        return new InheritedChildStart(parentSnapshot, parent.DefinitionId);
    }
}
