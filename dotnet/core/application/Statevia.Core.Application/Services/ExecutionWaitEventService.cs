using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Statevia.Core.Application.Infrastructure;
using Statevia.Core.Engine.Abstractions;
using System.Text.Json;

namespace Statevia.Core.Application.Services;

/// <summary>
/// Wait / イベント適用（Publish / Resume）と子 Wait リダイレクト入口。
/// </summary>
/// <remarks>
/// <para><see cref="ExecutionService"/> Facade から委譲される。投影がすでに終端の遅い Resume は 204（hydrate しない）。</para>
/// <para>HTTP の再開・イベント送信は「受け付け」だけを行う: 認可・子の待機への振り替え・永続化した待機（<c>execution_waits</c>）との照合のあと、
/// <c>Resume</c>（<c>mode=event</c>）の work item を積んで戻る（Engine を載せない）。Engine で待機を解消する「適用」は、Worker がその work item を取って行う。
/// 受け付けで照合できなければ、今と同じ 422 を返す。Service API が止まっても、適用の後の実行は Worker が所有つきで動かすので引き継がれる。</para>
/// <para>物理子終端 <c>child.completed</c> の Join 再評価は <see cref="ExecutionForkJoinCoordinator"/> へ委譲する。</para>
/// <para>Worker の再開は、内容を所有に控えてから Engine に適用するだけで、実行の記録は書かない。監査イベント（<c>EventPublished</c>）と適用済みの記録は、
/// 待機を閉じたステップの保存と同じトランザクションで <see cref="ExecutionResumeRecorder"/> が書く。そのため、適用の後に呼び出し元が取り消しても記録は失われない。</para>
/// </remarks>
/// <param name="engine">実行エンジン。</param>
/// <param name="displayIds">表示 ID 解決。</param>
/// <param name="idGenerator">ID 生成。</param>
/// <param name="executions">executions 永続化。</param>
/// <param name="executionWaits">wait 行。</param>
/// <param name="authorization">横断認可。</param>
/// <param name="tenantContext">テナント文脈。</param>
/// <param name="dedup">command_dedup。</param>
/// <param name="executor">トランザクション実行。</param>
/// <param name="logger">構造化ログ。</param>
/// <param name="idempotency">冪等サービス。</param>
/// <param name="engineSession">Engine Load / hydrate。</param>
/// <param name="ownership">適用中の再開を控える所有のトラッカー。</param>
/// <param name="resumeRecorder">再開を適用した記録の確かめ。</param>
/// <param name="forkJoin">親 Physical Join 再評価。</param>
/// <param name="auditContext">EventPublished に残す Actor と相関 ID の決定。</param>
/// <param name="forkChildCoordinator">Fork 子 Wait 配送（任意）。</param>
/// <param name="workQueue">HTTP の再開・イベント送信を受け付けて積む work queue。HTTP の文脈では必須。</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
internal sealed class ExecutionWaitEventService(
    IExecutionEngine engine,
    IDisplayIdService displayIds,
    IIdGenerator idGenerator,
    IExecutionRepository executions,
    IExecutionWaitRepository executionWaits,
    ExecutionAuthorizationGuard authorization,
    ITenantContextAccessor tenantContext,
    ICommandDedupRepository dedup,
    ICoreTransactionExecutor executor,
    ILogger<ExecutionWaitEventService> logger,
    ExecutionIdempotencyService idempotency,
    ExecutionEngineSession engineSession,
    ExecutionOwnershipTracker ownership,
    ExecutionResumeRecorder resumeRecorder,
    ExecutionForkJoinCoordinator forkJoin,
    IAuditContext auditContext,
    IForkChildExecutionCoordinator? forkChildCoordinator = null,
    IExecutionWorkQueue? workQueue = null) : ILoadedExecutionResumer
{
    /// <summary>HTTP 204 No Content。</summary>
    private const int HttpStatus204NoContent = 204;

    /// <summary>Worker が Engine 操作に付ける要求の文脈のメソッド名（<c>ExecutionWorkItemWorkerHostedService</c> と同じ）。</summary>
    private const string WorkerCommandMethod = "WORKER";

    /// <summary>
    /// イベント送信（<c>POST …/events</c>、非推奨の互換の経路）を受け付ける。永続化した待機と互換の条件で照合し、<c>Resume</c> の work item を積む。
    /// </summary>
    /// <remarks>Engine は載せない。適用は Worker が <see cref="ResumeNodeAsync"/> で行う。終端済みの実行へは 204（積まない）。Worker からは呼ばない。</remarks>
    /// <param name="idOrUuid">表示 ID または UUID。</param>
    /// <param name="eventName">イベント名。</param>
    /// <param name="idempotencyKey">冪等キー（任意）。</param>
    /// <param name="requestContext">HTTP / Worker 文脈。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>イベントの受け付けが終わると完了するタスク。</returns>
    public async Task PublishEventAsync(
        string idOrUuid,
        string eventName,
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

        var execution = await executor.ExecuteReadOnlyAsync(
            (uow, innerCt) => executions.GetByIdAsync(uow, tenantId, uuid.Value, innerCt),
            ct).ConfigureAwait(false);
        if (execution is null)
            throw new NotFoundException(ExecutionValidationMessages.ExecutionNotFound);

        // 振り替え先の解決は子の待機の件数を 422 の本文に出すので、親への認可より後にする。
        await authorization.EnsureExecutionMutationWriteAsync(execution, ct).ConfigureAwait(false);
        await authorization.EnsureCanMutateOnExecutionProjectAsync(tenantId, execution.DefinitionId, ct)
            .ConfigureAwait(false);
        // イベント送信は再開の互換シムなので、再開と同じく Live の実行リソース許可を見る。
        await authorization.EnsureResourceGrantForExistingExecutionAsync(tenantId, execution.DefinitionId, ct)
            .ConfigureAwait(false);

        var auditOrigin = await auditContext.ResolveOriginAsync(requestContext, ct).ConfigureAwait(false);

        // 親 ID への PublishEvent も子 Wait へ振り替える（分岐 Wait の配送先は子 execution）。
        if (await TryRedirectPublishEventToChildWaitAsync(
                uuid.Value,
                eventName,
                idempotencyKey,
                requestContext,
                ct).ConfigureAwait(false))
        {
            return;
        }

        // 終端済みへの遅いイベント送信は、再開とそろえて 204（積まない）。
        if (ExecutionProjectionStatuses.IsTerminal(execution.Status))
            return;

        await AcceptWaitMutationAsync(
                execution,
                nodeId: null,
                eventName,
                dedupKey,
                auditOrigin,
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Wait ノードを Resume する。子 Wait リダイレクトと <c>child.completed</c> Join コールバックを含む。
    /// </summary>
    /// <remarks>HTTP の文脈では受け付けだけを行い（<c>Resume</c> の work item を積む）、Worker の文脈で Engine に適用する。</remarks>
    /// <param name="idOrUuid">表示 ID または UUID。</param>
    /// <param name="nodeId">Wait ノード ID。</param>
    /// <param name="resumeKey">Resume イベント名。</param>
    /// <param name="idempotencyKey">冪等キー（任意）。</param>
    /// <param name="requestContext">HTTP / Worker 文脈。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>再開の受け付けが終わると完了するタスク。</returns>
    public async Task ResumeNodeAsync(
        string idOrUuid,
        string nodeId,
        string? resumeKey,
        string? idempotencyKey,
        CommandRequestContext requestContext,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requestContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resumeKey);

        var eventName = resumeKey.Trim();
        var tenantKey = tenantContext.GetRequiredTenantKey();
        var tenantId = tenantContext.GetRequiredTenantId();
        var dedupKey = idempotency.CreateKey(tenantKey, idempotencyKey, requestContext.Method, requestContext.Path);

        if (await idempotency.HasValidCommandDedupAsync(dedupKey, ct).ConfigureAwait(false))
            return;

        var uuid = await displayIds.ResolveAsync(DisplayIdResourceTypes.Execution, idOrUuid, ct).ConfigureAwait(false);
        if (uuid is null)
            throw new NotFoundException(ExecutionValidationMessages.ExecutionNotFound);

        // 振り替え先の解決は子の待機の件数を 422 の本文に出すので、親への認可より後にする。
        var execution = await GetAuthorizedExecutionAsync(tenantId, uuid.Value, ct).ConfigureAwait(false);

        var auditOrigin = await auditContext.ResolveOriginAsync(requestContext, ct).ConfigureAwait(false);

        // 親 ID へ届いた分岐 Wait は子 execution へ振り替える（分岐 Wait の配送先は子 execution）。
        // 受け付けで振り替えるので、work item は最初から待機を持つ実行の ID で積まれる。Worker は所有していない実行へは振り替えない。
        if (IsHttpRequest(requestContext) && await TryRedirectResumeToChildWaitAsync(
                uuid.Value,
                nodeId,
                eventName,
                idempotencyKey,
                requestContext,
                ct).ConfigureAwait(false))
        {
            return;
        }

        // 終端済みの遅い Resume は hydrate 422 にしない（204 冪等）。
        if (ExecutionProjectionStatuses.IsTerminal(execution.Status))
            return;

        if (IsHttpRequest(requestContext))
        {
            await AcceptWaitMutationAsync(
                    execution,
                    nodeId,
                    eventName,
                    dedupKey,
                    auditOrigin,
                    ct)
                .ConfigureAwait(false);
            return;
        }

        execution = await executor.ExecuteReadOnlyAsync(
            (uow, innerCt) => executions.GetByIdAsync(uow, tenantId, uuid.Value, innerCt),
            ct).ConfigureAwait(false);
        if (execution is null)
            throw new NotFoundException(ExecutionValidationMessages.ExecutionNotFound);
        if (ExecutionProjectionStatuses.IsTerminal(execution.Status))
            return;

        // 物理子終端の予約イベントは待機を持たないので、Join の再評価へ振る。二重の適用は合流済みかで防ぐ。
        if (string.Equals(eventName, ExecutionWaitEventNames.ChildCompleted, StringComparison.Ordinal))
        {
            await forkJoin.HandleChildCompletedResumeAsync(uuid.Value, execution, nodeId, ct).ConfigureAwait(false);
            return;
        }

        await ApplyResumeAsync(execution, nodeId, eventName, auditOrigin, requestContext, ct).ConfigureAwait(false);
    }

    /// <summary>Worker の文脈で、再開を Engine に適用する。適用の記録は、待機を閉じたステップの保存が書く。</summary>
    /// <remarks>
    /// <para>取り直した work item が適用済みなら、再開を適用せずに、保存済みの Checkpoint から続きだけを進める。</para>
    /// <para>適用の記録が無く、待機が閉じているなら、別の再開が先に解いたもの（同じ待機への 2 つ目、別の入口の再開、別の待機へ進んだ後）。
    /// 監査イベントを足さずに終える。例外にすると再試行され、上限まで Worker の枠をふさぐ。</para>
    /// <para>適用の後に Engine の進みを待たない。Engine は戻る前にステップを進行中と数えるので、Worker のセッションは保存まで待つ。
    /// 投影も、ステップの保存の後に積まれる。</para>
    /// </remarks>
    /// <exception cref="ExecutionOwnershipLostException">この Worker が所有を持っていないとき。適用しても保存できないので、適用しない。</exception>
    private async Task ApplyResumeAsync(
        ExecutionRow execution,
        string nodeId,
        string eventName,
        AuditOrigin auditOrigin,
        CommandRequestContext requestContext,
        CancellationToken ct)
    {
        var executionId = execution.ExecutionId;
        var resume = CreatePendingResume(execution, nodeId, eventName, auditOrigin, requestContext);
        var isApplied = await IsResumeAppliedAsync(executionId, resume, ct).ConfigureAwait(false);
        if (isApplied)
            logger.ResumeAlreadyApplied(executionId, execution.TenantId, nodeId);

        await engineSession.EnsureEngineRuntimeLoadedForMutationAsync(executionId, execution, ct).ConfigureAwait(false);
        if (isApplied)
            return;

        // 載せた直後に降りたら、適用しないまま work item を終えないように、所有を失ったものとして取り直させる。
        if (await ApplyToLoadedEngineAsync(executionId, eventName, resume, ct).ConfigureAwait(false) is ResumeApplication.NotLoaded)
            throw ExecutionOwnershipLostException.NotHeld(executionId);
    }

    /// <summary>再開の work item から、適用の記録に使う控えを作る。</summary>
    private static PendingResume CreatePendingResume(
        ExecutionRow execution,
        string nodeId,
        string eventName,
        AuditOrigin auditOrigin,
        CommandRequestContext requestContext)
    {
        var tenantId = execution.TenantId;
        var workItemId = requestContext.WorkItemId
            ?? throw new ArgumentException("Applying a resume requires the work item ID.", nameof(requestContext));

        // event.publish で解けた待機だけ、発行した実行をペイロードに足す（Actor は system なので、ここで辿れるようにする）。
        var payload = requestContext.PublishingExecutionId is { } publishingExecutionId
            ? JsonSerializer.Serialize(
                new { tenantId, name = eventName, nodeId, publishingExecutionId },
                JsonSerializerProfiles.CamelCase)
            : JsonSerializer.Serialize(
                new { tenantId, name = eventName, nodeId },
                JsonSerializerProfiles.CamelCase);
        return new PendingResume(
            ClientEventIdResolver.FromResumeWorkItem(workItemId),
            execution.TenantId,
            nodeId,
            payload,
            auditOrigin);
    }

    /// <summary>再開を Engine に渡した結果。</summary>
    private enum ResumeApplication
    {
        /// <summary>Engine が待機を閉じた。保存はこれから。</summary>
        Applied,

        /// <summary>待機がもう閉じている。何もしていない。</summary>
        WaitClosed,

        /// <summary>待機は開いているが、このイベントを受け付けない。何もしていない。</summary>
        EventNotAllowed,

        /// <summary>実行が Engine に載っていない。何もしていない。</summary>
        NotLoaded,
    }

    /// <summary>載っている Engine の待機を照合し、再開を控えてから、Engine に渡す。</summary>
    /// <remarks>
    /// ステップの保存と並べるゲートの中で行う。控えてから渡すまでの間に保存が入ると、先に別の再開が閉じた待機を見て、
    /// 適用していない再開を記録しうるため。Engine はステップの保存を待たずに戻るので、ゲートを長くは持たない。
    /// </remarks>
    /// <param name="executionId">再開する実行。</param>
    /// <param name="eventName">再開のイベント名。</param>
    /// <param name="resume">控える再開。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>Engine に渡した結果。</returns>
    /// <exception cref="ExecutionOwnershipLostException">この Worker が所有を持っていないとき。適用しても保存できないので、適用しない。</exception>
    /// <exception cref="ApiValidationException">照合の後に、待機が閉じたか、実行が降ろされたとき。</exception>
    private async Task<ResumeApplication> ApplyToLoadedEngineAsync(
        Guid executionId,
        string eventName,
        PendingResume resume,
        CancellationToken ct)
    {
        using var saveGate = await ExecutionCheckpointService.EnterSaveGateAsync(executionId, ct).ConfigureAwait(false);
        var engineId = executionId.ToString();
        if (engine.ExportCheckpoint(engineId) is not { } loaded)
            return ResumeApplication.NotLoaded;

        var match = WaitDeliveryMatcher.MatchResume(
            CheckpointWaitRows.Create(executionId, loaded, DateTime.UtcNow),
            resume.NodeId,
            eventName);
        if (!match.IsMatched)
        {
            logger.ResumeSkippedWaitNoLongerActive(executionId, resume.TenantId, resume.NodeId, eventName, match.Outcome);
            return loaded.PendingWaits.Any(wait => string.Equals(wait.NodeId, resume.NodeId, StringComparison.OrdinalIgnoreCase))
                ? ResumeApplication.EventNotAllowed
                : ResumeApplication.WaitClosed;
        }

        ct.ThrowIfCancellationRequested();
        if (!ownership.SetPendingResume(executionId, resume))
        {
            throw new ExecutionOwnershipLostException(
                $"The resume of execution '{executionId:D}' was not applied because this worker does not own the execution.");
        }

        try
        {
            engine.ResumeWaitNode(engineId, resume.NodeId, eventName);
            return ResumeApplication.Applied;
        }
        catch (InvalidOperationException ex)
        {
            ownership.RemovePendingResume(executionId, resume);
            throw new ApiValidationException(ex.Message, ex);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<Guid> FindWithActiveWait(IReadOnlyCollection<Guid> executionIds)
    {
        ArgumentNullException.ThrowIfNull(executionIds);
        return [.. executionIds.Where(executionId => engine.HasPendingWait(executionId.ToString()))];
    }

    /// <inheritdoc />
    public async Task<bool> TryResumeAsync(
        Guid executionId,
        string nodeId,
        string eventName,
        CommandRequestContext requestContext,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requestContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);

        var execution = await GetAuthorizedExecutionAsync(tenantContext.GetRequiredTenantId(), executionId, ct)
            .ConfigureAwait(false);
        if (ExecutionProjectionStatuses.IsTerminal(execution.Status))
            return true;

        var auditOrigin = await auditContext.ResolveOriginAsync(requestContext, ct).ConfigureAwait(false);
        var resume = CreatePendingResume(execution, nodeId, eventName, auditOrigin, requestContext);

        // 保存が長引いて lease が切れ、同じ work item を取り直した。適用はしてあるので、保存だけを待つ。
        if (ownership.GetPendingResumeOrNull(executionId, resume.ApplicationId) is { } applying)
            return await applying.Settled.WaitAsync(ct).ConfigureAwait(false);

        if (await IsResumeAppliedAsync(executionId, resume, ct).ConfigureAwait(false))
        {
            // 続きは、載っている Engine が進めている。降りていれば、通常の再開が Checkpoint から続ける。
            return engine.GetSnapshot(executionId.ToString()) is not null;
        }

        try
        {
            return await ApplyToLoadedEngineAsync(executionId, eventName.Trim(), resume, ct).ConfigureAwait(false) switch
            {
                ResumeApplication.Applied => await resume.Settled.WaitAsync(ct).ConfigureAwait(false),
                ResumeApplication.WaitClosed => !await IsWaitStoredAsync(executionId, nodeId, ct).ConfigureAwait(false),
                ResumeApplication.EventNotAllowed => true,
                ResumeApplication.NotLoaded => false,
                var unknown => throw new InvalidOperationException($"Unsupported resume application: {unknown}")
            };
        }
        catch (ApiValidationException)
        {
            // 照合の後に降ろされたか、待機が閉じた。取り直したときに、どちらだったかが分かる。
            return false;
        }
    }

    /// <summary>保存済みの記録に、この待機がまだ残っているか。</summary>
    /// <remarks>
    /// Engine では閉じていても、閉じたステップの保存の前に Worker が止まると、待機は開いたまま復元される。
    /// そのときに再開が失われないように、保存が終わるまで再開の work item を残す。
    /// </remarks>
    private async Task<bool> IsWaitStoredAsync(Guid executionId, string nodeId, CancellationToken ct)
    {
        var waits = await executor.ExecuteReadOnlyAsync(
            (uow, innerCt) => executionWaits.ListByExecutionIdAsync(uow, executionId, innerCt),
            ct).ConfigureAwait(false);
        return waits.Any(wait => string.Equals(wait.NodeId, nodeId, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<bool> IsResumeAppliedAsync(Guid executionId, PendingResume resume, CancellationToken ct) =>
        await executor.ExecuteReadOnlyAsync(
            (uow, innerCt) => resumeRecorder.IsAppliedAsync(uow, executionId, resume, innerCt),
            ct).ConfigureAwait(false);

    /// <summary>実行を読み、再開してよいかを確かめる。</summary>
    /// <exception cref="NotFoundException">実行が無いとき。</exception>
    private async Task<ExecutionRow> GetAuthorizedExecutionAsync(Guid tenantId, Guid executionId, CancellationToken ct)
    {
        var execution = await executor.ExecuteReadOnlyAsync(
                (uow, innerCt) => executions.GetByIdAsync(uow, tenantId, executionId, innerCt),
                ct).ConfigureAwait(false)
            ?? throw new NotFoundException(ExecutionValidationMessages.ExecutionNotFound);

        await authorization.EnsureExecutionMutationWriteAsync(execution, ct).ConfigureAwait(false);
        await authorization.EnsureCanMutateOnExecutionProjectAsync(tenantId, execution.DefinitionId, ct)
            .ConfigureAwait(false);
        await authorization.EnsureResourceGrantForExistingExecutionAsync(tenantId, execution.DefinitionId, ct)
            .ConfigureAwait(false);
        return execution;
    }

    /// <summary>Worker 以外（HTTP）からの要求か。HTTP の要求は受け付けだけを行い、適用は Worker に任せる。</summary>
    private static bool IsHttpRequest(CommandRequestContext requestContext) =>
        !string.Equals(requestContext.Method, WorkerCommandMethod, StringComparison.Ordinal);

    /// <summary>
    /// HTTP の再開・イベント送信を受け付ける。永続化した待機と照合し、<c>Resume</c>（<c>mode=event</c>）の work item を積む。
    /// </summary>
    /// <remarks>
    /// <para>照合は <see cref="WaitDeliveryMatcher"/> で行い、外れたら 422（<see cref="ApiValidationException"/>）にして何も書かない。
    /// <paramref name="nodeId"/> が null のときはイベント送信の互換の条件で照合し、照合した待機のノード ID と許可イベントの表記を積む。</para>
    /// <para>冪等キーの記録（<c>command_dedup</c>）と work item の追加は 1 つのトランザクションで書く。冪等キーは work item に写さない:
    /// 写すと、Action の途中で Worker が止まった後に取り直した同じ work item を「適用済み」として終えてしまい、checkpoint の待機から再開し直せない。
    /// 二重の適用は、Worker が work item ごとの適用済みの記録と、適用の直前に checkpoint から載せた実行グラフの待機の照合で防ぐ。受け付けた Actor と相関 ID は work item の列に写し、Worker が <c>EventPublished</c> に残す。</para>
    /// </remarks>
    /// <param name="execution">認可と振り替えを済ませた実行行（終端でない）。</param>
    /// <param name="nodeId">再開する待機のノード ID。イベント送信では null。</param>
    /// <param name="eventName">再開・送信のイベント名。</param>
    /// <param name="dedupKey">command_dedup のキー（冪等キーが無いときは null）。</param>
    /// <param name="auditOrigin">受け付けた操作の Actor と相関 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <exception cref="ApiValidationException">永続化した待機と照合できないとき（422）。照合の時点で実行が終端していれば例外にせず、積まずに戻る。同じ冪等キーの同時の要求で一意制約に当たったときも、受け付け済みとして戻る。</exception>
    /// <exception cref="InvalidOperationException">work queue が登録されていないとき。</exception>
    private async Task AcceptWaitMutationAsync(
        ExecutionRow execution,
        string? nodeId,
        string eventName,
        CommandDedupKey? dedupKey,
        AuditOrigin auditOrigin,
        CancellationToken ct)
    {
        var queue = workQueue
            ?? throw new InvalidOperationException("A work queue is required to accept wait resumes over HTTP.");
        WaitDeliveryMatch? accepted;
        try
        {
            accepted = await executor.ExecuteReadCommittedAsync(
                async (uow, innerCt) =>
                {
                    var waits = await executionWaits.ListByExecutionIdAsync(uow, execution.ExecutionId, innerCt)
                        .ConfigureAwait(false);
                    var match = nodeId is null
                        ? WaitDeliveryMatcher.MatchPublish(waits, eventName)
                        : WaitDeliveryMatcher.MatchResume(waits, nodeId, eventName);
                    if (!match.IsMatched)
                    {
                        // 終端の確認の後、ここまでのあいだに実行が終端して待機が消えたなら、遅い再開と同じく 204 にする。
                        var current = await executions.GetByIdAsync(uow, execution.TenantId, execution.ExecutionId, innerCt)
                            .ConfigureAwait(false);
                        if (current is not null && ExecutionProjectionStatuses.IsTerminal(current.Status))
                            return null;

                        throw new ApiValidationException(match.Message!);
                    }

                    var now = DateTime.UtcNow;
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

                    await queue.EnqueueAsync(
                        uow,
                        new ExecutionWorkItemRow
                        {
                            WorkItemId = idGenerator.NewSequentialGuid(),
                            ExecutionId = execution.ExecutionId,
                            Kind = ExecutionWorkItemKinds.Resume,
                            Payload = JsonSerializer.Serialize(
                                new ExecutionResumeWorkItemPayload(
                                    ExecutionResumeWorkItemModes.Event,
                                    match.NodeId,
                                    match.EventName),
                                ExecutionWorkItemPayloadJson.Options),
                            AvailableAt = now,
                            Attempts = 0,
                            CreatedAt = now,
                            ActorKind = auditOrigin.Actor.Kind,
                            ActorId = auditOrigin.Actor.Id,
                            CorrelationId = auditOrigin.CorrelationId
                        },
                        innerCt).ConfigureAwait(false);
                    return match;
                },
                ct)
                .ConfigureAwait(false);
        }
        catch (DbUpdateException exception)
            when (dedupKey is not null && EventDeliveryRetryPolicy.IsUniqueConstraintViolation(exception))
        {
            // 同じ冪等キーの要求が同時に届き、先にコミットした側が受け付けた。後の側は受け付け済みとして 204 にする。
            return;
        }

        if (accepted is null)
            return;

        logger.WaitMutationAccepted(
            execution.ExecutionId,
            execution.TenantId,
            accepted.NodeId ?? string.Empty,
            accepted.EventName ?? string.Empty);
    }

    /// <summary>
    /// 親 ID の Resume を子 Wait へ振り替える。振り替えたとき true。
    /// </summary>
    private async Task<bool> TryRedirectResumeToChildWaitAsync(
        Guid requestedExecutionId,
        string nodeId,
        string eventName,
        string? idempotencyKey,
        CommandRequestContext requestContext,
        CancellationToken ct)
    {
        if (forkChildCoordinator is null)
            return false;

        if (string.Equals(eventName, ExecutionWaitEventNames.ChildCompleted, StringComparison.Ordinal))
            return false;

        var delivery = await forkChildCoordinator
            .TryResolveChildWaitDeliveryAsync(requestedExecutionId, nodeId, eventName, ct)
            .ConfigureAwait(false);
        if (delivery is null)
            return false;

        await ResumeNodeAsync(
                delivery.ExecutionId.ToString("D"),
                delivery.NodeId,
                delivery.EventName,
                idempotencyKey,
                requestContext,
                ct)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// 親 ID の PublishEvent を子 Wait へ振り替える。振り替えたとき true。
    /// </summary>
    private async Task<bool> TryRedirectPublishEventToChildWaitAsync(
        Guid requestedExecutionId,
        string eventName,
        string? idempotencyKey,
        CommandRequestContext requestContext,
        CancellationToken ct)
    {
        if (forkChildCoordinator is null)
            return false;

        var delivery = await forkChildCoordinator
            .TryResolveChildWaitDeliveryAsync(requestedExecutionId, nodeId: null, eventName, ct)
            .ConfigureAwait(false);
        if (delivery is null)
            return false;

        await PublishEventAsync(
                delivery.ExecutionId.ToString("D"),
                delivery.EventName,
                idempotencyKey,
                requestContext,
                ct)
            .ConfigureAwait(false);
        return true;
    }
}
