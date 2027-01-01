using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Statevia.Core.Application.Infrastructure;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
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
/// <para>queued Start は、保存済みのステップがあれば復元して続け、無ければ開始の入力から始める。最初の Action は最初のステップの保存の後に呼ばれるので、
/// 保存済みのステップが無ければ Action は 1 つも呼ばれていない。投影のグラフは見ない。</para>
/// <para>続けられない実行（復元できない、進まない復元の繰り返し、試行の上限）は、理由を付けて Failed にする。Cancel を受け付け済みなら Cancelled にする。</para>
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
/// <param name="auditContext">監査イベントに残す Actor と相関 ID の決定。</param>
/// <param name="terminalWriteGuard">Worker の Cancel が終端を書く前の確かめ。</param>
/// <param name="terminalRecorder">Cancel と、続けられない実行の終端の記録。</param>
/// <param name="workQueue">開始と Cancel を受け付ける work queue。</param>
/// <param name="forkChildCoordinator">Fork 協調（任意）。</param>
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
    IAuditContext auditContext,
    ExecutionTerminalWriteGuard terminalWriteGuard,
    ExecutionTerminalRecorder terminalRecorder,
    IExecutionWorkQueue workQueue,
    IForkChildExecutionCoordinator? forkChildCoordinator = null)
{
    /// <summary>Worker が操作に付ける、コマンドの文脈のメソッド名。</summary>
    private const string WorkerCommandMethod = "WORKER";

    /// <summary>HTTP 201 Created。</summary>
    private const int HttpStatus201Created = 201;

    /// <summary>HTTP 204 No Content。</summary>
    private const int HttpStatus204NoContent = 204;

    /// <summary>HTTP Start 受理時および未 Start 終端で使う空グラフ（Engine 未投影）。</summary>
    private const string EmptyGraphJson = """{"nodes":[],"edges":[]}""";

    /// <summary>
    /// 実行の開始を受け付け、開始の work item を積む。Engine は回さない（Worker が <see cref="ExecuteQueuedStartAsync"/> で始める）。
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
        // 実行の中の Action からの開始は、Action の冪等キーだけで同じ呼び出しと決める。やり直しでは $.sys.now や
        // 前の Action の出力が変わり、入力が前と違うことがあるため、本文は比べずに先に開始した子を返す。
        var requestHash = requestContext.ParentExecutionId is null ? ComputeStartRequestHash(request) : null;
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
        var inherited = requestContext.ParentExecutionId is { } parentExecutionId
            ? await LoadInheritedChildStartAsync(tenantId, parentExecutionId, defUuid.Value, ct).ConfigureAwait(false)
            : null;
        await EnsureCanStartAsync(tenantId, defUuid.Value, inherited, ct).ConfigureAwait(false);
        var auditOrigin = await auditContext.ResolveOriginAsync(requestContext, ct).ConfigureAwait(false);

        var versionRow = await ResolveStartDefinitionVersionAsync(tenantId, defUuid.Value, request, ct).ConfigureAwait(false);
        if (versionRow is null)
            throw new NotFoundException(ExecutionValidationMessages.DefinitionNotFound);

        try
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
        catch (DbUpdateException exception)
            when (dedupKey is not null && EventDeliveryRetryPolicy.IsUniqueConstraintViolation(exception))
        {
            // 同じ冪等キーの開始が同時に届き、先にコミットした側が受け付けた。後の側には、その応答を返す。
            var accepted = await idempotency
                .TryGetIdempotentStartResponseAsync(dedupKey, requestHash, ct)
                .ConfigureAwait(false);
            if (accepted is null)
                throw;

            return accepted;
        }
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
        string graphHash;
        try
        {
            graphHash = GraphHasher.Compute(RestoreCompiledDefinitionFromVersion(versionRow));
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
                    GraphHash = graphHash,
                    Status = ExecutionProjectionStatuses.Running,
                    StartedAt = createdAt,
                    UpdatedAt = createdAt,
                    CancelRequested = false,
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
                            ExpiresAt = createdAt.Add(CommandDedupRetention.Duration)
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
    /// 受理済み実行の Start work item を適用する（Worker 用）。保存済みのステップがあれば復元して続け、無ければ開始の入力から始める。
    /// </summary>
    /// <remarks>
    /// <para>Engine に載せるところまでで戻る。実行の記録は、Engine のステップごとの保存だけが書く。</para>
    /// <para>終端か、Cancel を受け付け済みなら何もしない。受け付けた Cancel は、積まれた Cancel の work item が適用する。</para>
    /// <para>所有を取った後に呼ぶこと。保存済みのステップが無いことは、所有を持つ間だけ「Action を 1 つも呼んでいない」を意味する。</para>
    /// </remarks>
    /// <param name="executionId">受理済み実行 ID。</param>
    /// <param name="request">開始時の入力（定義解決済み行と整合）。</param>
    /// <param name="forkBranch">Hosted Fork の枝の開始のときの指定。通常の開始では null。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>Engine に載せ終えると完了するタスク。</returns>
    /// <exception cref="NotFoundException">実行または定義バージョンが見つからないとき。</exception>
    /// <exception cref="InvalidOperationException">定義の版を復元できないか、受け付けたときの定義と GraphHash が違うとき。Action は呼ばれていない。</exception>
    public async Task ExecuteQueuedStartAsync(
        Guid executionId,
        StartExecutionRequest request,
        ForkBranchStartPayload? forkBranch,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await authorization.EnsureExecutionsWriteAsync(ct).ConfigureAwait(false);

        var tenantId = tenantContext.GetRequiredTenantId();
        var execution = await GetRequiredExecutionAsync(tenantId, executionId, ct).ConfigureAwait(false);
        if (execution.CancelRequested || ExecutionProjectionStatuses.IsTerminal(execution.Status))
        {
            logger.QueuedStartSkippedAfterCancel(executionId, tenantId);
            return;
        }

        if (await engineSession.HasSavedStepAsync(executionId, ct).ConfigureAwait(false))
        {
            logger.QueuedStartRestored(executionId, tenantId);
            await engineSession.EnsureEngineRuntimeLoadedForMutationAsync(executionId, execution, ct).ConfigureAwait(false);
            return;
        }

        var engineId = executionId.ToString();
        if (engine.GetSnapshot(engineId) is not null)
            return;

        var versionRow = await executor.ExecuteReadOnlyAsync(
            (uow, innerCt) => definitions.GetVersionForExecutionByIdAsync(
                uow,
                tenantId,
                execution.DefinitionVersionId,
                innerCt),
            ct).ConfigureAwait(false);
        if (versionRow is null)
            throw new NotFoundException(ExecutionValidationMessages.DefinitionNotFound);

        var compiled = RestoreCompiledDefinitionFromVersion(versionRow);
        ExecutionEngineSession.EnsureSameDefinitionAsAccepted(execution, compiled);
        try
        {
            engine.Start(
                compiled,
                engineId,
                request.Input,
                request.InitialState,
                forkBranch is { } branch ? ToForkBranchStart(branch, executionId) : null);
        }
        catch
        {
            // 取り直しで二重に載せないように、途中まで載った Engine を捨てる。
            engine.AbortAndUnload(engineId);
            throw;
        }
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
    /// 控えた世代で所有のレコードをロックし、所有を失っていれば <see cref="ExecutionOwnershipLostException"/> を投げる。
    /// </summary>
    /// <remarks>
    /// <para>例外でトランザクション全体がロールバックされるので、所有を失った Worker は実行の記録・監査イベント・重複抑止の記録を残さない。
    /// ロックできれば、コミットまで回復は世代を上げられない。</para>
    /// <para>ロックの順序は <c>executions</c> → 所有の行。先に <c>executions</c> をロックしてから呼ぶ。逆順にするとデッドロック（40P01）になる。
    /// 終端にするときは、Checkpoint の行を消す前に呼ぶ（消した後では、所有を失ったと誤って判定する）。</para>
    /// </remarks>
    private async Task EnsureOwnershipHeldAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long ownerGeneration,
        CancellationToken ct)
    {
        if (await checkpointStore.TryLockOwnershipAsync(uow, executionId, ownerGeneration, ct).ConfigureAwait(false)
            is not ExecutionOwnershipLockResult.Held)
        {
            throw ExecutionOwnershipLostException.ForGeneration(executionId, ownerGeneration);
        }
    }

    /// <summary>
    /// 実行をキャンセルする。HTTP の文脈では受け付けて Cancel の work item を積み、Worker の文脈で Engine に適用して終端を記録する。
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

        // 受け付けは Engine を回さず Cancel work item を投入する。
        // WorkflowCancelled は Worker が書くので、受け付けた Actor と相関 ID を work item に写す。
        if (!string.Equals(requestContext.Method, WorkerCommandMethod, StringComparison.Ordinal))
        {
            await AcceptCancelAndEnqueueAsync(uuid.Value, dedupKey, auditOrigin, ct).ConfigureAwait(false);
            return;
        }

        // Worker の Cancel は、子への連鎖と Engine の変更より前に、所有の世代を控える。所有が無ければ何もせずに戻す。
        var ownerGeneration = RequireOwnerGeneration(uuid.Value);

        // 未終端子へ Cancel をカスケード（ネストは各層で再帰）。
        if (forkChildCoordinator is not null)
        {
            await forkChildCoordinator
                .CascadeCancelToRunningChildrenAsync(uuid.Value, ct)
                .ConfigureAwait(false);
        }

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

        var skipCancelEventAppend = await ApplyEngineCancelAsync(uuid.Value, execution, clientEventId, ct)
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
                var terminalCheck = await terminalWriteGuard.CheckAsync(uow, uuid.Value, ownerGeneration, ctInner)
                    .ConfigureAwait(false);
                if (terminalCheck.Decision is not ExecutionTerminalWriteDecision.WriteTerminal)
                {
                    await CompleteCancelOfTerminalExecutionAsync(uow, uuid.Value, terminalCheck, cancelEvent, ctInner)
                        .ConfigureAwait(false);
                }
                else
                {
                    await RecordCancelAsync(
                            uow,
                            uuid.Value,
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

    /// <summary>トラッカーから所有の世代を控える。このプロセスが所有を持っていなければ例外にする。</summary>
    /// <remarks>
    /// 控えた世代は、開始前の判定と、書き込みのトランザクションでの終端の前の確かめ（<see cref="ExecutionTerminalWriteGuard"/>）に使う。
    /// 処理の途中でトラッカーが空になったり、同じプロセスが所有を取り直したりしても、自分の世代だけを確かめるため。
    /// </remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <returns>控えた所有の世代。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有が無いとき。</exception>
    private long RequireOwnerGeneration(Guid executionId) =>
        ownership.TryGet(executionId, out _, out var generation)
            ? generation
            : throw ExecutionOwnershipLostException.NotHeld(executionId);

    /// <summary>
    /// Engine に載せて取り消す。実行が既に終端で Engine に載っていなければ、Engine を使わない。
    /// </summary>
    /// <remarks>終端の実行は Engine に載せられず例外になるので、載せようとすると work item が試行の上限まで繰り返していた。</remarks>
    /// <returns>Engine が同じ Cancel を適用済みだったとき <see langword="true"/>。Engine を使わなかったときは <see langword="false"/>。</returns>
    private async Task<bool> ApplyEngineCancelAsync(
        Guid executionId,
        ExecutionRow execution,
        Guid clientEventId,
        CancellationToken ct)
    {
        var engineExecutionId = executionId.ToString();
        if (ExecutionProjectionStatuses.IsTerminal(execution.Status)
            && engine.GetSnapshot(engineExecutionId) is null)
        {
            return false;
        }

        await engineSession.EnsureEngineRuntimeLoadedForMutationAsync(executionId, execution, ct, cancelBeforeRun: true)
            .ConfigureAwait(false);
        var cancelApply = await engine.CancelAsync(engineExecutionId, clientEventId).ConfigureAwait(false);
        return cancelApply.IsAlreadyApplied;
    }

    /// <summary>
    /// 取り消した後の終端を記録し、分岐の子なら親へ知らせ、<c>WorkflowCancelled</c> を残す。
    /// </summary>
    /// <remarks>終端の記録（<see cref="ExecutionTerminalRecorder"/>）を使い、グラフは投影に任せる。</remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ownerGeneration">入口で控えた所有の世代。</param>
    /// <param name="cancelEvent">残す監査イベント。</param>
    /// <param name="ct">キャンセル。</param>
    /// <exception cref="ExecutionOwnershipLostException">Worker の Cancel で、Engine から外れていたとき。</exception>
    private async Task RecordCancelAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long ownerGeneration,
        CancelEventToRecord cancelEvent,
        CancellationToken ct)
    {
        var writtenStatus = await terminalRecorder.RecordAsync(uow, executionId, ownerGeneration, ct).ConfigureAwait(false);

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
                    ExpiresAt = now.Add(CommandDedupRetention.Duration)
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
                            ExpiresAt = now.Add(CommandDedupRetention.Duration)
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

    /// <summary>開始前の Cancel の結果。</summary>
    private enum UnstartedCancelOutcome
    {
        /// <summary>判定の時点で開始前でなかった（Engine に載っている、終端、保存済みのステップがある）。</summary>
        NotUnstarted,

        /// <summary>開始前と判定したが、書き込みのトランザクションで確かめ直すと開始前でなくなっていた。何も書いていない。</summary>
        NoLongerUnstarted,

        /// <summary>開始前として Cancelled にした。</summary>
        Terminated
    }

    /// <summary>
    /// 未 Start（保存済みのステップが無い）なら hydrate せず Cancelled 終端する。
    /// </summary>
    /// <remarks>ここでの判定は書き込みの前の絞り込みで、確定はしない。書き込みのトランザクションで確かめ直す（<see cref="TerminateUnstartedAsCancelledAsync"/>）。</remarks>
    /// <param name="executionId">対象実行 ID。</param>
    /// <param name="execution">終端前の実行行。</param>
    /// <param name="clientEventId">Cancelled 事実の client event ID。</param>
    /// <param name="dedupKey">HTTP 冪等キー（WORKER では null になり得る）。</param>
    /// <param name="auditOrigin">WorkflowCancelled に残す Actor と相関 ID。</param>
    /// <param name="ownerGeneration">Worker の Cancel が入口で控えた所有の世代。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>結果。<see cref="UnstartedCancelOutcome.Terminated"/> 以外は協調 Cancel へ進む。</returns>
    private async Task<UnstartedCancelOutcome> TryTerminateUnstartedCancelAsync(
        Guid executionId,
        ExecutionRow execution,
        Guid clientEventId,
        CommandDedupKey? dedupKey,
        AuditOrigin auditOrigin,
        long ownerGeneration,
        CancellationToken ct)
    {
        if (engine.GetSnapshot(executionId.ToString()) is not null)
            return UnstartedCancelOutcome.NotUnstarted;
        if (ExecutionProjectionStatuses.IsTerminal(execution.Status))
            return UnstartedCancelOutcome.NotUnstarted;

        if (await engineSession.HasSavedStepAsync(executionId, ct).ConfigureAwait(false))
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
    /// Engine 未載荷かつ保存済みのステップが無い Cancel を hydrate せず Cancelled 終端する。
    /// </summary>
    /// <param name="executionId">対象実行 ID。</param>
    /// <param name="execution">終端前の実行行。</param>
    /// <param name="clientEventId">Cancelled 事実の client event ID。</param>
    /// <param name="dedupKey">HTTP 冪等キー（WORKER では null になり得る）。</param>
    /// <param name="auditOrigin">WorkflowCancelled に残す Actor と相関 ID。</param>
    /// <param name="ownerGeneration">Worker の Cancel が入口で控えた所有の世代。</param>
    /// <param name="ct">キャンセル。</param>
    /// <remarks>
    /// <para>残 Start work item を同一 UoW で Complete し、所有 seed の空 checkpoint を削除する。
    /// HTTP 204 時点では呼ばない（Cancelled 事実は本終端時）。</para>
    /// <para>分岐の子なら、同じ UoW で枝を Cancelled にして親へ知らせる（<see cref="NotifyChildTerminalInTransactionAsync"/>）。
    /// 知らせないと枝が Running のまま残り、親の合流が待ち続ける。さらに下の子への Cancel は、<see cref="CancelAsync"/> がこの判定より前に積むので、ここでは積まない。</para>
    /// <para>呼び出し元の判定は別のトランザクションの読み取りなので、書く前に同じトランザクションで確かめ直す。順に、
    /// 終端でない実行行のロック（<see cref="IExecutionRepository.TryLockActiveAsync"/>）、所有の確認（<see cref="EnsureOwnershipHeldAsync"/>）、
    /// checkpoint の読み直しを行う。終端になっていたか保存済みのステップがあれば、何も書かずに <see langword="false"/> を返す。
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
        long ownerGeneration,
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

                await EnsureOwnershipHeldAsync(uow, executionId, ownerGeneration, innerCt).ConfigureAwait(false);

                var checkpoint = await checkpointStore.GetByExecutionIdAsync(uow, executionId, innerCt)
                    .ConfigureAwait(false);
                if (checkpoint is { CheckpointSeq: > 0 })
                    return false;

                var snapshot = await executions.GetSnapshotByExecutionIdAsync(uow, executionId, innerCt)
                    .ConfigureAwait(false);
                var graphJson = snapshot?.GraphJson ?? EmptyGraphJson;

                await terminalRecorder
                    .RecordWithGraphAsync(uow, executionId, ExecutionProjectionStatuses.Cancelled, graphJson, innerCt)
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

                await workQueue.CompleteIncompleteStartItemsAsync(uow, executionId, innerCt).ConfigureAwait(false);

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
                            ExpiresAt = now.Add(CommandDedupRetention.Duration)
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
    /// 続けられない実行を、Engine に載せずに終える。Cancel を受け付け済みなら Cancelled、そうでなければ失敗理由を付けて Failed にする。
    /// </summary>
    /// <remarks>
    /// <para>復元できないとき、進まない復元が上限に達したとき、work item の試行が上限に達したときに、Worker が所有を取った後に呼ぶ。
    /// 入口で所有の世代を控え、書くときに確かめる。所有の無い Worker が、ほかの Worker の進めている実行を終わらせないため。</para>
    /// <para>失敗理由は Node にしか置けないので、途中だった Node を Failed で閉じて残す。グラフは保存済みの Checkpoint から作り、読めなければ投影のグラフを使う
    /// （表示のためだけで、判断には使わない）。途中の Node が無ければ、理由はログにだけ残る。Cancelled にするときはグラフを変えない。</para>
    /// <para>実行の状態・グラフ・待機・Checkpoint の削除・（分岐の子なら）親への通知・（物理分岐の親なら）未終端の子への Cancel を、1 つのトランザクションで書く。
    /// 載ったままの Engine は、終わった実行を進めないように先に降ろす。</para>
    /// </remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="failureCode">途中だった Node に残す失敗理由（<see cref="NodeFailureCodes"/>）。Cancel を適用する途中なら null（Cancelled にする）。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>この呼び出しで終端にしたとき <see langword="true"/>。実行が無いか、すでに終端なら <see langword="false"/>。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有が無いか、所有を失っていたとき。何も書かない。</exception>
    public async Task<bool> EndUnrecoverableAsync(Guid executionId, string? failureCode, CancellationToken ct)
    {
        var ownerGeneration = RequireOwnerGeneration(executionId);
        await authorization.EnsureExecutionsWriteAsync(ct).ConfigureAwait(false);
        var tenantId = tenantContext.GetRequiredTenantId();
        engine.AbortAndUnload(executionId.ToString());

        var ended = await executor.ExecuteReadCommittedAsync(
            async (uow, innerCt) =>
            {
                // 読んでから書く間に、並行する Cancel の受け付けや終端を上書きしないように、先にロックする。
                if (!await executions.TryLockActiveAsync(uow, executionId, innerCt).ConfigureAwait(false))
                    return null;

                await EnsureOwnershipHeldAsync(uow, executionId, ownerGeneration, innerCt).ConfigureAwait(false);
                if (await executions.GetByIdAsync(uow, tenantId, executionId, innerCt).ConfigureAwait(false) is not { } execution)
                    return null;

                var graphJson = await ReadLastGraphJsonAsync(uow, executionId, innerCt).ConfigureAwait(false);
                var end = execution.CancelRequested || failureCode is null
                    ? new UnrecoverableEnd(ExecutionProjectionStatuses.Cancelled, graphJson, FailedNodeCount: 0)
                    : UnrecoverableEnd.Fail(graphJson, failureCode);
                await WriteUnrecoverableEndAsync(uow, executionId, end, innerCt).ConfigureAwait(false);
                return end;
            },
            ct).ConfigureAwait(false);
        if (ended is null)
            return false;

        logger.UnrecoverableExecutionEnded(executionId, tenantId, ended.Status, failureCode, ended.FailedNodeCount);
        return true;
    }

    private async Task WriteUnrecoverableEndAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        UnrecoverableEnd end,
        CancellationToken ct)
    {
        await terminalRecorder.RecordWithGraphAsync(uow, executionId, end.Status, end.GraphJson, ct).ConfigureAwait(false);
        await checkpointStore.DeleteAsync(uow, executionId, ct).ConfigureAwait(false);
        await NotifyChildTerminalInTransactionAsync(uow, executionId, end.Status, ct).ConfigureAwait(false);
        if (forkChildCoordinator is not null)
            await forkChildCoordinator.CascadeCancelToRunningChildrenAsync(uow, executionId, ct).ConfigureAwait(false);
    }

    /// <summary>最後に分かっている実行グラフ。保存済みの Checkpoint から作れなければ、投影のグラフ。</summary>
    private async Task<string> ReadLastGraphJsonAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct)
    {
        var document = await checkpointStore.GetByExecutionIdAsync(uow, executionId, ct).ConfigureAwait(false);
        if (document is { CheckpointSeq: > 0 } && ExecutionCheckpointProjector.TryBuildGraphJson(document) is { } savedGraph)
            return savedGraph;

        var snapshot = await executions.GetSnapshotByExecutionIdAsync(uow, executionId, ct).ConfigureAwait(false);
        return snapshot?.GraphJson ?? EmptyGraphJson;
    }

    /// <summary>続けられない実行の終わり方。</summary>
    /// <param name="Status">書く終端の投影 status。</param>
    /// <param name="GraphJson">書く実行グラフ JSON。</param>
    /// <param name="FailedNodeCount">失敗理由を残した Node の数。</param>
    private sealed record UnrecoverableEnd(string Status, string GraphJson, int FailedNodeCount)
    {
        /// <summary>途中だった Node に失敗理由を付けて Failed にする。</summary>
        public static UnrecoverableEnd Fail(string graphJson, string failureCode)
        {
            var closed = OpenNodeFailureGraph.CloseOpenNodes(graphJson, failureCode, DateTime.UtcNow);
            return new UnrecoverableEnd(ExecutionProjectionStatuses.Failed, closed.GraphJson, closed.ClosedNodeCount);
        }
    }

    /// <summary>
    /// Engine の終端を通らずに終端にした実行（Cancel した子、開始前の Cancel、続けられなかった子）が分岐の子なら、
    /// 同じ UoW で枝の状態を書いて親へ <c>child.completed</c> の Resume を予約する。
    /// </summary>
    /// <remarks>
    /// <para>この実行は、Engine の終端の記録と一緒に親へ知らせる経路（<see cref="ExecutionTerminalRecorder"/>）に乗らないか、乗るとは限らない。
    /// 両方から知らせても、枝は書き直さず、親への Resume が重なるだけで合流は 1 回しか進まない。
    /// 失敗か取り消しの子は output・states・vars を合流に使わないので null で知らせる。分岐の子でなければ通知は何もしない。</para>
    /// <para>さらに下の子への Cancel は積まない。必要な経路が呼び出し側で積む（Cancel は <see cref="CancelAsync"/> が開始前の判定より前に積み、
    /// 続けられなかった子は <see cref="EndUnrecoverableAsync"/> が積む）。</para>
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

    /// <summary>キュー受理 Start の入力束。</summary>
    /// <param name="Request">開始リクエスト。</param>
    /// <param name="RequestHash">冪等用リクエストハッシュ。実行の中の Action からの開始では null。</param>
    /// <param name="DedupKey">command_dedup キー（任意）。</param>
    /// <param name="TenantId">テナント ID。</param>
    /// <param name="DefinitionId">定義 UUID。</param>
    /// <param name="VersionRow">採用する定義バージョン。</param>
    /// <param name="Inherited">親 snapshot 継承。HTTP Start では null。</param>
    private sealed record AcceptStartArgs(
        StartExecutionRequest Request,
        string? RequestHash,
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

    /// <summary>HTTP Start は呼び出し元、子開始は親を開始した Principal で、定義の Project の実行権と実行リソース許可を要求する。</summary>
    /// <remarks>Worker のテナント文脈には Principal が無いので、子開始は文脈では判定できない。子開始では、開始者が無効化・削除されていないことも要求する。</remarks>
    private async Task EnsureCanStartAsync(
        Guid tenantId,
        Guid definitionId,
        InheritedChildStart? inherited,
        CancellationToken ct)
    {
        if (inherited is not null)
        {
            await authorization
                .EnsureStarterCanExecuteOnChildDefinitionAsync(
                    tenantId,
                    inherited.ParentSnapshot.StartedByPrincipalId,
                    definitionId,
                    ct)
                .ConfigureAwait(false);
            return;
        }

        await authorization.EnsureCanExecuteOnDefinitionAsync(tenantId, definitionId, ct).ConfigureAwait(false);
        await authorization.EnsureResourceGrantAsync(tenantId, definitionId, ct).ConfigureAwait(false);
    }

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
