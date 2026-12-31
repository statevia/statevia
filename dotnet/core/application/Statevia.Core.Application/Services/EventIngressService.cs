using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Statevia.Core.Application.Infrastructure;

namespace Statevia.Core.Application.Services;

/// <summary><see cref="IEventIngressService"/> 実装。</summary>
/// <remarks>
/// <para>入口で <c>executions.write</c> を要求する。照合 SQL に現在 TenantId を明示する。テナント未解決なら enqueue しない。</para>
/// <para>
/// 照合は読み取りトランザクションの 1 つの SQL で、topic / key の一致と、判定する Principal の範囲
/// （購読の実行の定義の Project に実行者以上で所属し、かつその定義が操作できる定義に入る）を同時に求める。
/// 範囲に入る購読だけ Resume ワークを一括 enqueue し、範囲の外は黙って除く。除いた件数だけを
/// <see cref="EventIngressLogMessages.EventIngressSubscriptionsOutOfScope"/> に残す。
/// </para>
/// <para>topic / key は正規化後の厳密一致。配信者は遷移名（event）を指定しない。</para>
/// <para>
/// <c>event.publish</c> の配送は、Action の冪等キーの記録（<c>command_dedup</c>、24 時間）と Resume ワークを 1 つのトランザクションで書く。
/// 記録だけ、またはワークだけが残ることはない。
/// </para>
/// </remarks>
/// <param name="transactions">トランザクション実行。</param>
/// <param name="waits">Wait 購読照合。</param>
/// <param name="executions">発行した実行の読み取り（<c>event.publish</c>）。</param>
/// <param name="principals">開始者の有効性の確認（<c>event.publish</c>）。</param>
/// <param name="workQueue">Resume ワーク投入。</param>
/// <param name="dedupService">冪等キーの組み立て。</param>
/// <param name="dedup">冪等キーの記録（<c>command_dedup</c>）。</param>
/// <param name="idGenerator">ワーク ID 生成。</param>
/// <param name="runtimeAuth">Runtime permission 認可。</param>
/// <param name="tenantContext">現在テナント文脈。</param>
/// <param name="logger">集合配送のログ。</param>
/// <param name="auditContext">HTTP 入口の Actor と相関 ID。Resume ワークの列に写し、Worker が EventPublished に残す。</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
internal sealed class EventIngressService(
    ICoreTransactionExecutor transactions,
    IExecutionWaitRepository waits,
    IExecutionRepository executions,
    IPrincipalDataAccess principals,
    IExecutionWorkQueue workQueue,
    ICommandDedupService dedupService,
    ICommandDedupRepository dedup,
    IIdGenerator idGenerator,
    IRuntimePermissionAuthorization runtimeAuth,
    ITenantContextAccessor tenantContext,
    ILogger<EventIngressService> logger,
    IAuditContext auditContext) : IEventIngressService
{
    /// <summary>HTTP 入口のログ上の名前。</summary>
    private const string HttpOrigin = "http";

    /// <summary><c>event.publish</c> 入口のログ上の名前。</summary>
    private const string ExecutionOrigin = "execution";

    /// <summary><c>event.publish</c> の冪等キーの記録に使う内部の経路の名前。HTTP の経路と混ざらないようにする。</summary>
    private const string PublishDedupPath = "/internal/event-publish";

    /// <summary>記録に残す状態コード。応答の本文は無い。</summary>
    private const int HttpStatus204NoContent = 204;

    /// <inheritdoc />
    public async Task PublishAsync(
        string topic,
        string key,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);

        await runtimeAuth
            .EnsurePermissionAsync(RuntimePermissionRequirements.ExecutionsWrite, ct)
            .ConfigureAwait(false);

        if (tenantContext.TenantId is not { } tenantId)
            return;

        // Worker から誤って呼ばれたときに、範囲を絞らずに照合しないための確認。HTTP はミドルウェアが先に止める。
        if (tenantContext.PrincipalId is not { } callerPrincipalId)
            throw new UnauthorizedException("Authentication required.", ApiErrorCodes.Unauthorized);

        var auditOrigin = await auditContext.ResolveOriginAsync(ct).ConfigureAwait(false);
        await DispatchInScopeAsync(
                new DispatchScope(tenantId, callerPrincipalId, HttpOrigin, auditOrigin, PublishingExecutionId: null),
                topic,
                key,
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task PublishFromExecutionAsync(
        Guid publishingExecutionId,
        string topic,
        string key,
        string idempotencyKey,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        await runtimeAuth
            .EnsurePermissionAsync(RuntimePermissionRequirements.ExecutionsWrite, ct)
            .ConfigureAwait(false);

        if (tenantContext.TenantId is not { } tenantId)
            return;

        var dedupKey = dedupService.Create(
            tenantContext.GetRequiredTenantKey(), idempotencyKey, "POST", PublishDedupPath);
        if (dedupKey is { } lookupKey && await IsDispatchedAsync(lookupKey, ct).ConfigureAwait(false))
        {
            logger.EventPublishAlreadyDispatched(tenantId, publishingExecutionId);
            return;
        }

        var starterPrincipalId = await ResolveStarterPrincipalIdAsync(tenantId, publishingExecutionId, ct)
            .ConfigureAwait(false);

        var starter = await principals.FindPrincipalAsync(starterPrincipalId, ct).ConfigureAwait(false);
        if (starter is null || !PrincipalIdentityAuthorization.IsLive(starter))
        {
            logger.EventPublishStarterUnavailable(tenantId, publishingExecutionId);
            return;
        }

        // 人の操作ではないので Actor は system にする（定期実行が run-as ではなく scheduler を残すのと同じ）。
        // 発行した実行は Resume ワークに載せ、受け側の EventPublished のペイロードに残す。
        await DispatchInScopeAsync(
                new DispatchScope(
                    tenantId,
                    starterPrincipalId,
                    ExecutionOrigin,
                    AuditOrigin.System,
                    publishingExecutionId,
                    dedupKey),
                topic,
                key,
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>発行した実行の Snapshot から開始者を読む。</summary>
    /// <param name="tenantId">テナント。</param>
    /// <param name="executionId">発行した実行。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>Snapshot の <c>StartedByPrincipalId</c>。</returns>
    /// <exception cref="InvalidOperationException">実行の行か Snapshot が無いとき（データの不整合）。</exception>
    private async Task<Guid> ResolveStarterPrincipalIdAsync(Guid tenantId, Guid executionId, CancellationToken ct)
    {
        var execution = await transactions.ExecuteReadOnlyAsync(
                (uow, innerCt) => executions.GetByIdAsync(uow, tenantId, executionId, innerCt),
                ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Publishing execution was not found.");

        var snapshot = ExecutionSecuritySnapshotJson.TryDeserialize(execution.SecuritySnapshotJson)
            ?? throw new InvalidOperationException("Publishing execution security snapshot is missing.");

        return snapshot.StartedByPrincipalId;
    }

    /// <summary>集合配送 1 回分の入口の情報。</summary>
    /// <param name="TenantId">テナント。</param>
    /// <param name="EvaluatedPrincipalId">範囲を判定する Principal。</param>
    /// <param name="Origin">ログ上の入口の名前。</param>
    /// <param name="AuditOrigin">Resume ワークの列に写す Actor と相関 ID。</param>
    /// <param name="PublishingExecutionId"><c>event.publish</c> で発行した実行。HTTP 入口では null。</param>
    /// <param name="DedupKey"><c>event.publish</c> の冪等キー。HTTP 入口では null（重複を抑えない）。</param>
    private sealed record DispatchScope(
        Guid TenantId,
        Guid EvaluatedPrincipalId,
        string Origin,
        AuditOrigin AuditOrigin,
        Guid? PublishingExecutionId,
        CommandDedupKey? DedupKey = null);

    /// <summary>同じ冪等キーの配送を受け付け済みか。</summary>
    /// <param name="key">冪等キー。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>有効な記録があれば true。</returns>
    private async Task<bool> IsDispatchedAsync(CommandDedupKey key, CancellationToken ct) =>
        await transactions.ExecuteReadOnlyAsync(
                (uow, innerCt) => dedup.FindValidAsync(uow, key.DedupKey, DateTime.UtcNow, innerCt),
                ct)
            .ConfigureAwait(false) is not null;

    /// <summary>判定する Principal の範囲に入る購読だけ Resume ワークを積む。</summary>
    /// <param name="scope">入口の情報。</param>
    /// <param name="topic">トピック（未正規化）。</param>
    /// <param name="key">key（未正規化）。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>enqueue が終わると完了するタスク。</returns>
    private async Task DispatchInScopeAsync(
        DispatchScope scope,
        string topic,
        string key,
        CancellationToken ct)
    {
        var tenantId = scope.TenantId;
        var evaluatedPrincipalId = scope.EvaluatedPrincipalId;
        var origin = scope.Origin;
        var normalizedTopic = topic.Trim();
        var normalizedKey = NormalizeKey(key);

        var matches = await transactions.ExecuteReadOnlyAsync(
            (uow, innerCt) => waits.ListMatchingSubscriptionsAsync(
                uow,
                tenantId,
                normalizedTopic,
                normalizedKey,
                evaluatedPrincipalId,
                innerCt),
            ct).ConfigureAwait(false);

        var inScope = matches.Where(match => match.InScope).ToList();
        var outOfScopeCount = matches.Count - inScope.Count;
        if (outOfScopeCount > 0)
            logger.EventIngressSubscriptionsOutOfScope(tenantId, origin, matches.Count, outOfScopeCount);

        // 冪等キーがあるときは 0 件でも記録する。再発行までの間に始まった待機へ、遅れて配送しないため。
        if (inScope.Count == 0 && scope.DedupKey is null)
            return;

        var now = DateTime.UtcNow;
        var items = inScope
            .Select(match => new ExecutionWorkItemRow
            {
                WorkItemId = idGenerator.NewSequentialGuid(),
                ExecutionId = match.ExecutionId,
                Kind = ExecutionWorkItemKinds.Resume,
                Payload = JsonSerializer.Serialize(
                    new ExecutionResumeWorkItemPayload(
                        ExecutionResumeWorkItemModes.Event,
                        match.NodeId,
                        match.ResumeEventName,
                        PublishingExecutionId: scope.PublishingExecutionId),
                    ExecutionWorkItemPayloadJson.Options),
                AvailableAt = now,
                Attempts = 0,
                CreatedAt = now,
                ActorKind = scope.AuditOrigin.Actor.Kind,
                ActorId = scope.AuditOrigin.Actor.Id,
                CorrelationId = scope.AuditOrigin.CorrelationId
            })
            .ToList();

        if (scope.DedupKey is not { } dedupKey)
        {
            await workQueue.EnqueueManyAsync(items, ct).ConfigureAwait(false);
            return;
        }

        await RecordAndEnqueueAsync(dedupKey, items, now, ct).ConfigureAwait(false);
    }

    /// <summary>冪等キーの記録と Resume ワークを 1 つのトランザクションで書く。</summary>
    /// <remarks>同じキーの配送が先に記録されていたら、何も書かずに終わる。</remarks>
    /// <param name="dedupKey">冪等キー。</param>
    /// <param name="items">積む Resume ワーク（0 件もある）。</param>
    /// <param name="now">記録の作成日時。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>書き込みが終わると完了するタスク。</returns>
    private async Task RecordAndEnqueueAsync(
        CommandDedupKey dedupKey,
        List<ExecutionWorkItemRow> items,
        DateTime now,
        CancellationToken ct)
    {
        try
        {
            await transactions.ExecuteReadCommittedAsync(
                    async (uow, innerCt) =>
                    {
                        await dedup.SaveAsync(
                                uow,
                                new CommandDedupRow
                                {
                                    DedupKey = dedupKey.DedupKey,
                                    Endpoint = dedupKey.Endpoint,
                                    IdempotencyKey = dedupKey.IdempotencyKey,
                                    RequestHash = null,
                                    StatusCode = HttpStatus204NoContent,
                                    ResponseBody = null,
                                    CreatedAt = now,
                                    ExpiresAt = now.Add(CommandDedupRetention.Duration)
                                },
                                innerCt)
                            .ConfigureAwait(false);
                        if (items.Count > 0)
                            await workQueue.EnqueueManyAsync(uow, items, innerCt).ConfigureAwait(false);
                    },
                    ct)
                .ConfigureAwait(false);
        }
        catch (DbUpdateException exception) when (EventDeliveryRetryPolicy.IsUniqueConstraintViolation(exception))
        {
            // 再発行と、止まったと見なされた元の Action が重なり、先にコミットした側が配送した。
            // 記録が無ければ別の制約違反なので、配送したことにしない。
            if (!await IsDispatchedAsync(dedupKey, ct).ConfigureAwait(false))
                throw;
        }
    }

    /// <summary>key 未指定・空白を空文字へ正規化する。</summary>
    private static string NormalizeKey(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
}
