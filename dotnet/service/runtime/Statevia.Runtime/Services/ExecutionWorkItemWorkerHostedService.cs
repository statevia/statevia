using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Statevia.Core.Application.Contracts;
using Statevia.Core.Application.Contracts.Auditing;
using Statevia.Core.Application.Contracts.Persistence;
using Statevia.Core.Application.Contracts.Security;
using Statevia.Core.Application.Contracts.Services;
using Statevia.Core.Application.Services;
using Statevia.Infrastructure.Security;
using Statevia.Runtime.Configuration;
using Statevia.Runtime.Observability;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Statevia.Runtime.Services;

/// <summary>
/// 永続 <c>execution_work_items</c> を lease して実行するワーカー。
/// </summary>
/// <remarks>
/// <para>
/// ライフサイクル（Start / Resume）は <see cref="WorkerRuntimeOptions.MaxConcurrency"/> まで並列する。
/// Cancel と、自分が載せている実行の待機の再開は、それぞれ独立したループで取り、この並列数の枠を使わない。処理中は work item lease と checkpoint 所有 lease を heartbeat 延長する。
/// </para>
/// <para>
/// 停止の合図では新しい work item の取得だけを止め、処理中の work item が待機か終端に達するのを
/// <see cref="WorkerRuntimeOptions.DrainTimeout"/> まで待つ（ドレイン）。過ぎたら処理を打ち切り、
/// 所有と work item を手放して、ほかの Worker が lease 切れを待たずに引き継げるようにする。
/// ドレイン中も、自分が載せている実行の Cancel だけは取り続ける（適用できるのは所有している Worker だけのため）。
/// 再開は取らない。取ると新しい Action が始まり、ドレインが延びるため。手放した後に、ほかの Worker が適用する。
/// </para>
/// <para>同一プロセス所有中の Cancel は先に Engine CancelAsync を呼び、その後 process CTS を IRQ する。</para>
/// <para>
/// 未完了 work item が無いときの Claim は書き込みトランザクションを開かない。
/// poll 間隔は 1 秒のままにし、Enqueue 後の取りこぼしを増やさない。
/// </para>
/// <para>
/// 一時停止中のテナントの Start / Resume は、適用せずに保留する。停止を解除すると、取り直したときに適用する。
/// アーカイブ済みのテナントの Start / Resume は、復帰できないので、ログを残して Complete する。
/// Cancel は実行を止める操作なので、どちらの状態でも適用する。
/// </para>
/// <para>続けられない実行（復元できない、進まない復元の繰り返し、試行の上限）は <see cref="IExecutionService.EndUnrecoverableAsync"/> で終える。Checkpoint の形式の版が新しければ、失敗にせず数えずに戻す。</para>
/// </remarks>
/// <param name="scopeFactory">スロットごとの DI スコープを作る。</param>
/// <param name="logger">構造化ログ。</param>
/// <param name="idGenerator">lease owner 識別子用。</param>
/// <param name="workerOptions">並列度と watchdog 閾値。</param>
/// <param name="unexpectedExceptions">想定外失敗の任意送信先。DSN 未設定時は no-op。</param>
/// <param name="timeProvider">ドレインの上限時間の計測に使う時計。</param>
/// <param name="lifetime">ホストの停止の合図。ほかのホストサービスの停止を待たずにドレインを始めるために使う。</param>
public sealed class ExecutionWorkItemWorkerHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<ExecutionWorkItemWorkerHostedService> logger,
    IIdGenerator idGenerator,
    IOptions<WorkerRuntimeOptions> workerOptions,
    IUnexpectedExceptionReporter unexpectedExceptions,
    TimeProvider timeProvider,
    IHostApplicationLifetime lifetime) : BackgroundService
{
    private const string WorkerCommandMethod = "WORKER";
    private const string WorkerCommandPath = "/internal/execution-work-items";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    // 一時停止中のテナントの work item を取り直すまでの間隔。停止は長く続きうるので、保留の多いテナントがほかのテナントの処理を遅らせないように長めにする。
    // 停止を解除してから動き出すまでの遅れの目安でもある。
    private static readonly TimeSpan SuspendedTenantHoldDelay = TimeSpan.FromMinutes(1);

    // 載せている実行へ適用できなかった再開を、取り直すまでの間隔。実行が降りてセッションが終わるまでの短い間だけ待てばよい。
    private static readonly TimeSpan LoadedResumeRetryDelay = TimeSpan.FromMilliseconds(200);

    // 残った Engine を見に行く間隔。上限（10 分）に対して十分に短ければよい。
    private static readonly TimeSpan LeftoverEngineSweepInterval = TimeSpan.FromMinutes(1);

    // 所有の解放と work item の Release の上限。打ち切りのトークンは発火済みなので、別の上限で止まらないようにする。
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(10);
    private static readonly IReadOnlyList<string> LifecycleKinds =
        [ExecutionWorkItemKinds.Start, ExecutionWorkItemKinds.Resume];
    private static readonly IReadOnlyList<string> CancelKinds = [ExecutionWorkItemKinds.Cancel];
    private static readonly IReadOnlyList<string> ResumeKinds = [ExecutionWorkItemKinds.Resume];
    private static readonly IReadOnlySet<string> WorkerPermissions =
        new HashSet<string>(StringComparer.Ordinal) { WellKnownPermissionKeys.ExecutionsWrite };
    private readonly string _leaseOwner = $"{Environment.MachineName}:{idGenerator.NewRandomGuid():N}";
    private readonly WorkerRuntimeOptions _worker = workerOptions.Value;
    private readonly LocalOwnedExecutionRegistry _ownedRegistry = new();
    private readonly LocalExecutionSessionSet _localSessions = new();
    private int _activeLifecycleSlots;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // ホストは登録の逆順に 1 つずつ止めるので、プロセス内 Worker の番は Web サーバーの停止の後になる。
        // stoppingToken だけを見ると、その間も取得を続け、ドレインの時間も削られるので、ホスト全体の停止の合図でも始める。
        using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        using var drain = new WorkerDrainCoordinator(_worker.DrainTimeout, timeProvider, logger);
        var lifecycleInFlight = new ConcurrentDictionary<Guid, Task>();
        var cancelInFlight = new ConcurrentDictionary<Guid, Task>();
        var loadedResumeInFlight = new ConcurrentDictionary<Guid, Task>();

        // 取得は停止の合図で止め、処理は打ち切りのトークンでだけ止める。
        await Task.WhenAll(
                RunClaimLoopAsync(
                    (queue, limit, ct) => ClaimAsync(queue, LifecycleKinds, limit, ct),
                    _worker.MaxConcurrency,
                    lifecycleInFlight,
                    item => ProcessLifecycleSlotAsync(item, drain.AbortToken),
                    stopCts.Token),
                RunClaimLoopAsync(
                    (queue, limit, ct) => ClaimAsync(queue, CancelKinds, limit, ct),
                    _worker.CancelConcurrency,
                    cancelInFlight,
                    item => ProcessCancelSlotAsync(item, drain.AbortToken),
                    stopCts.Token),
                RunClaimLoopAsync(
                    ClaimResumeOfLoadedExecutionsAsync,
                    _worker.MaxConcurrency,
                    loadedResumeInFlight,
                    item => ProcessLoadedResumeSlotAsync(item, drain.AbortToken),
                    stopCts.Token),
                RunLeftoverEngineSweepLoopAsync(stopCts.Token))
            .ConfigureAwait(false);

        var lifecycleTasks = lifecycleInFlight.Values
            .Concat(loadedResumeInFlight.Values)
            .Where(static task => !task.IsCompleted)
            .ToList();
        var inFlightCount = lifecycleTasks.Count + cancelInFlight.Values.Count(static task => !task.IsCompleted);
        await drain.DrainAsync(
                FinishInFlightAsync(lifecycleTasks, cancelInFlight, drain.AbortToken),
                inFlightCount,
                _ownedRegistry.SnapshotExecutionIds)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 処理中のライフサイクル（Start / Resume）が全部終わるまで、載せている実行の Cancel を取り続け、Cancel の処理も待つ。
    /// </summary>
    /// <param name="lifecycleTasks">停止の合図の時点で処理中のライフサイクル。</param>
    /// <param name="cancelInFlight">処理中の Cancel。ドレイン中に取った分もここに足す。</param>
    /// <param name="abortToken">ドレインの上限時間を過ぎたら発火するトークン。発火したら Cancel の取得も止める。</param>
    private async Task FinishInFlightAsync(
        List<Task> lifecycleTasks,
        ConcurrentDictionary<Guid, Task> cancelInFlight,
        CancellationToken abortToken)
    {
        using var claimCts = CancellationTokenSource.CreateLinkedTokenSource(abortToken);
        var cancelClaimLoop = lifecycleTasks.Count == 0
            ? Task.CompletedTask
            : RunClaimLoopAsync(
                ClaimCancelOfLoadedExecutionsAsync,
                _worker.CancelConcurrency,
                cancelInFlight,
                item => ProcessDrainCancelSlotAsync(item, abortToken),
                claimCts.Token);

        await Task.WhenAll(lifecycleTasks.Select(ObserveSlotAsync)).ConfigureAwait(false);
        await claimCts.CancelAsync().ConfigureAwait(false);
        await cancelClaimLoop.ConfigureAwait(false);
        await Task.WhenAll(cancelInFlight.Values.Select(ObserveSlotAsync)).ConfigureAwait(false);
    }

    /// <summary>所有を手放した後に長く残っている Engine を、定期的に降ろす。停止の合図で例外を出さずに戻る。</summary>
    /// <remarks>work item の処理の中では行わない。ほかのテナントの実行を降ろすログが、処理中のテナントのログに混ざるため。</remarks>
    private async Task RunLeftoverEngineSweepLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(LeftoverEngineSweepInterval, stoppingToken)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!stoppingToken.IsCancellationRequested)
                SweepLeftoverEngines();
        }
    }

    /// <summary>長く残っている Engine を 1 回降ろす。このプロセスで処理中の実行は飛ばす。</summary>
    internal void SweepLeftoverEngines()
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var cleaner = scope.ServiceProvider.GetRequiredService<LeftoverEngineCleaner>();
            foreach (var executionId in cleaner.ListExpired().Where(_localSessions.TryEnter))
                DiscardLeftoverEngine(cleaner, executionId);
        }
#pragma warning disable CA1031 // 掃除は次の回にやり直せるので、例外種別を問わず記録して続ける
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.WorkerIterationFailed(exception);
        }
    }

    private void DiscardLeftoverEngine(LeftoverEngineCleaner cleaner, Guid executionId)
    {
        try
        {
            cleaner.Discard(executionId);
        }
#pragma warning disable CA1031 // 1 件の失敗で、残りの実行を降ろすのをやめない
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.LeftoverEngineDiscardFailed(exception, executionId);
        }
        finally
        {
            _localSessions.Exit(executionId);
        }
    }

    /// <summary>通常時の取得。kind だけで絞る。</summary>
    private Task<IReadOnlyList<ExecutionWorkItemRow>> ClaimAsync(
        IExecutionWorkQueue queue,
        IReadOnlyList<string> kinds,
        int limit,
        CancellationToken ct) =>
        queue.ClaimAsync(_leaseOwner, DateTime.UtcNow, LeaseDuration, limit, kinds, ct);

    /// <summary>ドレイン中の取得。この Worker が載せている実行の Cancel だけを取る。</summary>
    private Task<IReadOnlyList<ExecutionWorkItemRow>> ClaimCancelOfLoadedExecutionsAsync(
        IExecutionWorkQueue queue,
        int limit,
        CancellationToken ct) =>
        queue.ClaimForExecutionsAsync(
            _leaseOwner,
            DateTime.UtcNow,
            LeaseDuration,
            limit,
            CancelKinds,
            _ownedRegistry.SnapshotExecutionIds(),
            ct);

    /// <summary>この Worker が載せていて、待機を持つ実行の再開だけを取る。</summary>
    /// <remarks>待機を持つ実行が載っていなければ、DB に問い合わせない。並列分岐の片方が待機に着いた実行だけが当たる。</remarks>
    private async Task<IReadOnlyList<ExecutionWorkItemRow>> ClaimResumeOfLoadedExecutionsAsync(
        IExecutionWorkQueue queue,
        int limit,
        CancellationToken ct)
    {
        var loaded = _ownedRegistry.SnapshotExecutionIds();
        if (loaded.Count == 0)
            return [];

        using var scope = scopeFactory.CreateScope();
        var waiting = scope.ServiceProvider.GetRequiredService<ILoadedExecutionResumer>().FindWithActiveWait(loaded);
        if (waiting.Count == 0)
            return [];

        return await queue.ClaimForExecutionsAsync(
                _leaseOwner,
                DateTime.UtcNow,
                LeaseDuration,
                limit,
                ResumeKinds,
                waiting,
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 取得のループ。<paramref name="claim"/> で取れた work item を、スロットごとに専用 scope で処理する。
    /// </summary>
    /// <remarks>
    /// 停止の合図で例外を出さずに戻る。処理中のタスクは待たず <paramref name="inFlight"/> に残す（待つのは呼び出し側のドレイン）。
    /// </remarks>
    private async Task RunClaimLoopAsync(
        Func<IExecutionWorkQueue, int, CancellationToken, Task<IReadOnlyList<ExecutionWorkItemRow>>> claim,
        int maxConcurrency,
        ConcurrentDictionary<Guid, Task> inFlight,
        Func<ExecutionWorkItemRow, Task> process,
        CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                RemoveCompleted(inFlight);
                var free = maxConcurrency - inFlight.Count;
                if (free <= 0)
                {
                    await Task.WhenAny(inFlight.Values).WaitAsync(stoppingToken).ConfigureAwait(false);
                    continue;
                }

                IReadOnlyList<ExecutionWorkItemRow> items;
                using (var scope = scopeFactory.CreateScope())
                {
                    var queue = scope.ServiceProvider.GetRequiredService<IExecutionWorkQueue>();
                    items = await claim(queue, free, stoppingToken).ConfigureAwait(false);
                }

                if (items.Count == 0)
                {
                    await Task.Delay(PollInterval, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                foreach (var item in items)
                    inFlight[item.WorkItemId] = process(item);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // バックグラウンドポーリングは反復継続のため例外種別を問わず捕捉する
            catch (Exception exception)
            {
                logger.WorkerIterationFailed(exception);

                // 待っている間に停止の合図が来ても例外を漏らさない。漏れると処理中の work item を待たずに終わる。
                await Task.Delay(RetryDelay, stoppingToken)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
#pragma warning restore CA1031
        }
    }

    /// <summary>ドレインで待つ 1 件の処理。1 件の失敗や打ち切りで、ほかの処理を待つのをやめない。</summary>
    private async Task ObserveSlotAsync(Task slot)
    {
        try
        {
            await slot.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 打ち切りの想定経路。
        }
#pragma warning disable CA1031 // 停止の途中なので、例外種別を問わず記録して続ける
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.WorkerIterationFailed(exception);
        }
    }

    private static void RemoveCompleted(ConcurrentDictionary<Guid, Task> inFlight)
    {
        foreach (var pair in inFlight)
        {
            if (pair.Value.IsCompleted)
                inFlight.TryRemove(pair.Key, out _);
        }
    }

    /// <summary>載せている実行への再開を処理する。取得と処理の間に降りた実行や、待機の再開でないものは、数えずに戻す。</summary>
    private Task ProcessLoadedResumeSlotAsync(ExecutionWorkItemRow item, CancellationToken abortToken) =>
        TryReadWaitResume(item) is { } resume && _ownedRegistry.Contains(item.ExecutionId)
            ? CompleteLoadedResumeAsync(item, resume, abortToken)
            : ReleaseBusyExecutionAsync(item, abortToken);

    private async Task ProcessLifecycleSlotAsync(ExecutionWorkItemRow item, CancellationToken abortToken)
    {
        // 通常の取得が、動いている実行への再開を先に取ることがある。セッションは開き直さずに適用する。
        if (TryReadWaitResume(item) is { } resume && _ownedRegistry.Contains(item.ExecutionId))
        {
            await CompleteLoadedResumeAsync(item, resume, abortToken).ConfigureAwait(false);
            return;
        }

        var active = Interlocked.Increment(ref _activeLifecycleSlots);
        logger.WorkerLifecycleSlotsChanged(active, _worker.MaxConcurrency);
        try
        {
            await ProcessAsync(
                    item,
                    registerLocalOwnership: true,
                    awaitLoad: true,
                    abortToken)
                .ConfigureAwait(false);
        }
        finally
        {
            var remaining = Interlocked.Decrement(ref _activeLifecycleSlots);
            logger.WorkerLifecycleSlotsChanged(remaining, _worker.MaxConcurrency);
        }
    }

    private Task ProcessCancelSlotAsync(ExecutionWorkItemRow item, CancellationToken abortToken)
    {
        if (_ownedRegistry.Contains(item.ExecutionId))
            return CompleteLocalCancelAsync(item, abortToken);

        return ProcessAsync(
            item,
            registerLocalOwnership: false,
            awaitLoad: false,
            abortToken);
    }

    /// <summary>
    /// ドレイン中に取った Cancel を処理する。取得と処理のあいだに実行が降りていたら、載せ直さずに Release してほかの Worker に任せる。
    /// </summary>
    private async Task ProcessDrainCancelSlotAsync(ExecutionWorkItemRow item, CancellationToken abortToken)
    {
        if (_ownedRegistry.Contains(item.ExecutionId))
        {
            await CompleteLocalCancelAsync(item, abortToken).ConfigureAwait(false);
            return;
        }

        using var scope = scopeFactory.CreateScope();
        var queue = scope.ServiceProvider.GetRequiredService<IExecutionWorkQueue>();
        await AbandonForDrainAsync(item, queue, ownedExecutions: null, tenantId: null).ConfigureAwait(false);
    }

    /// <summary>待機の再開の work item なら、再開の内容を返す。分岐の子の終わりの通知と、復旧の再開は null。</summary>
    private static ExecutionResumeWorkItemPayload? TryReadWaitResume(ExecutionWorkItemRow item)
    {
        if (item.Kind is not ExecutionWorkItemKinds.Resume)
            return null;

        try
        {
            return JsonSerializer.Deserialize<ExecutionResumeWorkItemPayload>(item.Payload, ExecutionWorkItemPayloadJson.Options) is
            { Mode: ExecutionResumeWorkItemModes.Event, NodeId: { Length: > 0 }, EventName: { Length: > 0 } } payload
                && !string.Equals(payload.EventName, ExecutionWaitEventNames.ChildCompleted, StringComparison.Ordinal)
                    ? payload
                    : null;
        }
        catch (JsonException)
        {
            // 壊れた内容は、通常の処理が失敗として記録する。
            return null;
        }
    }

    /// <summary>
    /// 別のスロットが動かしている実行の待機を再開し、待機を閉じたステップが保存されてから work item を Complete する。
    /// </summary>
    /// <remarks>
    /// 所有と lease の延長は、その実行を動かしているスロットが受け持つ。実行が降りていたか、保存できなかったら、数えずに戻して取り直させる。
    /// </remarks>
    private Task CompleteLoadedResumeAsync(
        ExecutionWorkItemRow item,
        ExecutionResumeWorkItemPayload resume,
        CancellationToken abortToken) =>
        ProcessOnLoadedExecutionAsync(
            item,
            async (services, tenantId, queue) =>
            {
                var isDone = await services.GetRequiredService<ILoadedExecutionResumer>()
                    .TryResumeAsync(
                        item.ExecutionId,
                        resume.NodeId!,
                        resume.EventName!,
                        CreateWorkerCommandContext(ToAuditOrigin(item), resume.PublishingExecutionId, item.WorkItemId),
                        abortToken)
                    .ConfigureAwait(false);
                if (isDone)
                {
                    logger.LoadedExecutionResumeCompleted(item.WorkItemId, item.ExecutionId, tenantId);
                    await queue.CompleteAsync(item.WorkItemId, _leaseOwner, abortToken).ConfigureAwait(false);
                    return;
                }

                logger.LoadedExecutionResumeReleased(item.WorkItemId, item.ExecutionId, tenantId);
                await queue.ReleaseWithoutCountingAttemptAsync(
                        item.WorkItemId,
                        _leaseOwner,
                        DateTime.UtcNow.Add(LoadedResumeRetryDelay),
                        abortToken)
                    .ConfigureAwait(false);
            },
            abortToken);

    private Task CompleteLocalCancelAsync(ExecutionWorkItemRow item, CancellationToken abortToken) =>
        ProcessOnLoadedExecutionAsync(
            item,
            async (services, tenantId, queue) =>
            {
                var executions = services.GetRequiredService<IExecutionService>();
                logger.WorkerLocalCancelApplied(item.ExecutionId, tenantId);
                await executions.CancelAsync(
                        item.ExecutionId.ToString("D"),
                        idempotencyKey: null,
                        CreateWorkerCommandContext(ToAuditOrigin(item)),
                        abortToken)
                    .ConfigureAwait(false);
                _ownedRegistry.TryCancelLocal(item.ExecutionId);
                logger.WorkerLocalCancelInterrupt(item.ExecutionId, tenantId);
                await queue.CompleteAsync(item.WorkItemId, _leaseOwner, abortToken).ConfigureAwait(false);
            },
            abortToken);

    /// <summary>別のスロットが動かしている実行への work item を、そのスロットの所有のまま処理する。</summary>
    /// <remarks>
    /// テナントの状態で適用しないとき（<see cref="ResolveApplicableTenantAsync"/>）は、動いている実行には触れない。
    /// 実行かテナントが見つからない Cancel だけは、動いている実行を割り込んで止める。
    /// </remarks>
    /// <param name="item">処理する work item。</param>
    /// <param name="apply">テナントの文脈の中で呼ぶ処理。work item を Complete するか戻すところまで行う。</param>
    /// <param name="abortToken">ドレインの上限時間を過ぎたら発火するトークン。</param>
    private async Task ProcessOnLoadedExecutionAsync(
        ExecutionWorkItemRow item,
        Func<IServiceProvider, Guid, IExecutionWorkQueue, Task> apply,
        CancellationToken abortToken)
    {
        using var scope = scopeFactory.CreateScope();
        var scopedServices = scope.ServiceProvider;
        var queue = scopedServices.GetRequiredService<IExecutionWorkQueue>();
        Guid? tenantId = null;
        try
        {
            var tenant = await ResolveApplicableTenantAsync(scopedServices, queue, item, abortToken).ConfigureAwait(false);
            if (tenant is null)
            {
                if (item.Kind is ExecutionWorkItemKinds.Cancel)
                    _ownedRegistry.TryCancelLocal(item.ExecutionId);
                return;
            }

            tenantId = tenant.TenantId;
            var accessor = scopedServices.GetRequiredService<ITenantContextAccessor>();
            using (accessor.SetContext(new TenantContextState(
                tenant.TenantId,
                tenant.TenantKey,
                PrincipalId: null,
                tenant.Lifecycle,
                WorkerPermissions)))
            using (logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = tenant.TenantId }))
            {
                await apply(scopedServices, tenant.TenantId, queue).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (abortToken.IsCancellationRequested)
        {
            // 載せている実行は、その実行の処理のほうが手放す。ここではこの work item だけを返す。
            await AbandonForDrainAsync(item, queue, ownedExecutions: null, tenantId).ConfigureAwait(false);
        }
        catch (ExecutionOwnershipLostException)
        {
            // 失敗に数えると、上限に達したときに適用せずに Complete してしまう。
            // ローカルの所有と Engine は、その実行を処理しているスロットが heartbeat の失敗で捨てる。
            logger.WorkItemOwnershipLost(item.WorkItemId, item.ExecutionId, tenantId);
            await queue.ReleaseWithoutCountingAttemptAsync(
                    item.WorkItemId,
                    _leaseOwner,
                    DateTime.UtcNow.Add(RetryDelay),
                    abortToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException && tenantId is null)
        {
            // テナントを解決する前の例外は、適用せずに Complete しないように、数えずに戻す。
            await ReleaseFailedBeforeOwnershipAsync(item, queue, exception, tenantId: null, abortToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await HandleProcessFailureAsync(
                    item,
                    queue,
                    executions: null,
                    exception,
                    tenantId,
                    abortToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 実行のテナントを解決し、その状態で work item を適用してよいかを決める。適用しないときは、ここで保留するか Complete する。
    /// </summary>
    /// <remarks>
    /// <para>一時停止は解除できるので、Start / Resume を捨てずに、試行に数えず <see cref="SuspendedTenantHoldDelay"/> の後へ戻す。
    /// 受け付けた再開・Delay の期限・分岐の子の終わりの通知は積み直されないことがあり、捨てると実行が止まったままになるため。</para>
    /// <para>アーカイブは解除できないので、Start / Resume は記録を残して Complete する。</para>
    /// <para>Cancel は実行を止めるだけで、新しい Action を始めない。テナントの状態によらず適用する。</para>
    /// </remarks>
    /// <param name="scopedServices">work item ごとの DI スコープ。</param>
    /// <param name="queue">work item を戻すか Complete するキュー。</param>
    /// <param name="item">処理する work item。</param>
    /// <param name="ct">処理の打ち切り。</param>
    /// <returns>適用してよいときのテナント。適用せずに work item を片付けたときは <see langword="null"/>。</returns>
    private async Task<ExecutionTenantLookup?> ResolveApplicableTenantAsync(
        IServiceProvider scopedServices,
        IExecutionWorkQueue queue,
        ExecutionWorkItemRow item,
        CancellationToken ct)
    {
        var tenant = await scopedServices.GetRequiredService<IPlatformDataAccess>()
            .FindExecutionTenantAsync(item.ExecutionId, ct)
            .ConfigureAwait(false);
        switch (tenant)
        {
            case null:
                logger.WorkItemTenantNotFound(item.WorkItemId, item.Kind, item.ExecutionId);
                await queue.CompleteAsync(item.WorkItemId, _leaseOwner, ct).ConfigureAwait(false);
                return null;
            case { Lifecycle: TenantLifecycle.Active }:
            case not null when item.Kind is ExecutionWorkItemKinds.Cancel:
                return tenant;
            case { Lifecycle: TenantLifecycle.Suspended }:
                await queue.ReleaseWithoutCountingAttemptAsync(
                        item.WorkItemId,
                        _leaseOwner,
                        DateTime.UtcNow.Add(SuspendedTenantHoldDelay),
                        ct)
                    .ConfigureAwait(false);
                logger.WorkItemHeldForSuspendedTenant(item.WorkItemId, item.Kind, item.ExecutionId, tenant.TenantId);
                return null;
            case { Lifecycle: TenantLifecycle.Archived }:
                logger.WorkItemDiscardedForArchivedTenant(item.WorkItemId, item.Kind, item.ExecutionId, tenant.TenantId);
                await queue.CompleteAsync(item.WorkItemId, _leaseOwner, ct).ConfigureAwait(false);
                return null;
            default:
                throw new InvalidOperationException($"Unknown tenant lifecycle '{tenant.Lifecycle}'.");
        }
    }

    /// <summary>
    /// 所有つきのセッションで work item を処理する。このプロセスの別のスロットが同じ実行のセッションを開いていれば、処理せずに戻す。
    /// </summary>
    /// <remarks>
    /// 所有はプロセスで共通の Worker の識別子に付くので、同じプロセスの 2 つ目のスロットは DB の所有を取り直せてしまう。
    /// 先に終わったスロットが所有を解放すると、もう一方が動いている間も所有の持ち主が空になるため、セッションの境界（取得から解放まで）をプロセスの中で 1 つにする。
    /// 戻した work item は試行に数えず、<see cref="RetryDelay"/> の後にもう一度取れる（ほかの Worker が所有しているときと同じ扱い）。
    /// 待機の再開だけは <see cref="LoadedResumeRetryDelay"/> の後に取れる。動いている実行への再開は、セッションを開かずに適用するため。
    /// Cancel も対象になる。ライフサイクルのスロットが所有を取ってからローカルの所有を登録するまでの間に届いた Cancel は、
    /// <see cref="RetryDelay"/> だけ遅れて、取り直したときにローカルの Cancel として適用される。
    /// </remarks>
    private async Task ProcessAsync(
        ExecutionWorkItemRow item,
        bool registerLocalOwnership,
        bool awaitLoad,
        CancellationToken ct)
    {
        if (!_localSessions.TryEnter(item.ExecutionId))
        {
            await ReleaseBusyExecutionAsync(item, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await ProcessOwnedSessionAsync(item, registerLocalOwnership, awaitLoad, ct).ConfigureAwait(false);
        }
        finally
        {
            _localSessions.Exit(item.ExecutionId);
        }
    }

    /// <summary>
    /// このプロセスの別のスロットが同じ実行を処理中なので、work item を試行に数えずに戻す。
    /// </summary>
    /// <remarks>戻せなかったときは記録だけする。work item は lease が切れた後にもう一度取れる。</remarks>
    private async Task ReleaseBusyExecutionAsync(ExecutionWorkItemRow item, CancellationToken ct)
    {
        logger.WorkItemExecutionBusyInWorker(item.WorkItemId, item.ExecutionId);

        // 待機の再開がここに来るのは、実行のセッションが始まる途中か終わる途中だけなので、すぐ取り直す。
        var retryDelay = TryReadWaitResume(item) is null ? RetryDelay : LoadedResumeRetryDelay;
        try
        {
            using var scope = scopeFactory.CreateScope();
            var queue = scope.ServiceProvider.GetRequiredService<IExecutionWorkQueue>();
            await queue.ReleaseWithoutCountingAttemptAsync(
                    item.WorkItemId,
                    _leaseOwner,
                    DateTime.UtcNow.Add(retryDelay),
                    ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 打ち切りの途中。work item は lease が切れた後にほかの Worker が取る。
        }
#pragma warning disable CA1031 // スロットのタスクは誰も待たないので、DB のタイムアウトの取り消しも含めて記録して握る。
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.WorkItemBusyReleaseFailed(exception, item.WorkItemId, item.ExecutionId);
        }
    }

    /// <summary>work item を処理し、開始と再開なら、ローカルの実行が終端か待機に着くまで待つ。</summary>
    private async Task ProcessItemAndAwaitLoadAsync(
        IExecutionService executions,
        ExecutionWorkItemRow item,
        bool awaitLoad,
        CancellationToken ct)
    {
        await ProcessItemAsync(executions, item, ct).ConfigureAwait(false);
        if (awaitLoad
            && item.Kind is ExecutionWorkItemKinds.Start or ExecutionWorkItemKinds.Resume)
        {
            await executions.AwaitLocalExecutionLoadAsync(item.ExecutionId, _worker.NoProgressTimeout, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>実行の所有を取り、work item を処理して、所有を解放する。<see cref="ProcessAsync"/> の中でだけ呼ぶ。</summary>
    private async Task ProcessOwnedSessionAsync(
        ExecutionWorkItemRow item,
        bool registerLocalOwnership,
        bool awaitLoad,
        CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var scopedServices = scope.ServiceProvider;
        var queue = scopedServices.GetRequiredService<IExecutionWorkQueue>();
        var processCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeatCts = new CancellationTokenSource();
        IExecutionService? executions = null;
        var sessionStarted = false;
        var leaseLost = false;
        var registered = false;
        Guid? tenantId = null;
        TenantContextState? tenantState = null;
        try
        {
            try
            {
                var tenant = await ResolveApplicableTenantAsync(scopedServices, queue, item, processCts.Token)
                    .ConfigureAwait(false);
                if (tenant is null)
                    return;

                tenantId = tenant.TenantId;
                tenantState = new TenantContextState(
                    tenant.TenantId,
                    tenant.TenantKey,
                    PrincipalId: null,
                    tenant.Lifecycle,
                    WorkerPermissions);
                var accessor = scopedServices.GetRequiredService<ITenantContextAccessor>();
                using (accessor.SetContext(tenantState))
                using (logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = tenant.TenantId }))
                {
                    executions = scopedServices.GetRequiredService<IExecutionService>();
                    var generation = await executions.BeginOwnedSessionAsync(
                            item.ExecutionId,
                            _leaseOwner,
                            LeaseDuration,
                            processCts.Token)
                        .ConfigureAwait(false);
                    if (WorkItemFailureClassifier.IsOwnershipAcquisitionMiss(generation))
                    {
                        logger.WorkItemOwnershipAcquireFailed(item.WorkItemId, item.ExecutionId, tenant.TenantId);
                        await queue.ReleaseWithoutCountingAttemptAsync(
                                item.WorkItemId,
                                _leaseOwner,
                                DateTime.UtcNow.Add(RetryDelay),
                                ct)
                            .ConfigureAwait(false);
                        return;
                    }

                    sessionStarted = true;
                    if (registerLocalOwnership)
                        registered = _ownedRegistry.TryRegister(item.ExecutionId, processCts);

                    var heartbeatTask = HeartbeatAsync(
                        queue,
                        executions,
                        item.WorkItemId,
                        item.ExecutionId,
                        tenant.TenantId,
                        processCts,
                        heartbeatCts.Token);
                    try
                    {
                        await ProcessItemAndAwaitLoadAsync(executions, item, awaitLoad, processCts.Token).ConfigureAwait(false);

                        if (executions.HasStepSaveFailure(item.ExecutionId))
                        {
                            sessionStarted = false;
                            await AbandonUnsavedAsync(item, executions, tenantId).ConfigureAwait(false);
                            return;
                        }

                        await queue.CompleteAsync(item.WorkItemId, _leaseOwner, processCts.Token)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        await heartbeatCts.CancelAsync().ConfigureAwait(false);
                        leaseLost = await heartbeatTask.ConfigureAwait(false);
                    }
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException || ct.IsCancellationRequested)
            {
                // 打ち切りの途中の例外は、試行に数える失敗にしない（例外の種別が OperationCanceledException とは限らない）。
                if (exception is not OperationCanceledException)
                    logger.WorkItemFailed(exception, item.WorkItemId, tenantId);

                // テナントの文脈はこの catch に来る前に外れている。割り込んだ Cancel の適用は文脈を要るので、設定し直す。
                using (RestoreTenantContext(scopedServices, tenantState))
                {
                    sessionStarted = await HandleProcessInterruptedAsync(
                            item,
                            queue,
                            executions,
                            sessionStarted,
                            drainAborted: ct.IsCancellationRequested && !leaseLost,
                            tenantId,
                            ct)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (executions?.HasStepSaveFailure(item.ExecutionId) == true)
            {
                // 処理の途中で Engine が打ち切られたときの例外。種別によらず、保存できなかった実行として扱う。
                logger.WorkItemFailed(exception, item.WorkItemId, tenantId);
                sessionStarted = false;
                await AbandonUnsavedAsync(item, executions, tenantId).ConfigureAwait(false);
            }
            catch (ExecutionOwnershipLostException)
            {
                using (RestoreTenantContext(scopedServices, tenantState))
                {
                    sessionStarted = await HandleOwnershipLostAsync(item, queue, executions!, tenantId, ct)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (!sessionStarted)
            {
                // 所有を取る前の例外は、実行の失敗にしない（所有の無い Worker が Failed を書かないため）。
                await ReleaseFailedBeforeOwnershipAsync(item, queue, exception, tenantId, ct).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // テナントの文脈はこの catch に来る前に外れている。上限・恒久の失敗の処理は文脈を要るので、設定し直す。
                using (RestoreTenantContext(scopedServices, tenantState))
                {
                    var keepsSession = await HandleProcessFailureAsync(
                            item,
                            queue,
                            executions,
                            exception,
                            tenantId,
                            ct)
                        .ConfigureAwait(false);
                    sessionStarted = keepsSession;
                }
            }
        }
        finally
        {
            // テナントの文脈はここに来る前に外れている。セッションの終わりに終端を記録することがあり、待機位置の削除と親への通知は文脈を要る。
            using (RestoreTenantContext(scopedServices, tenantState))
                await ReleaseProcessAsync(item, registered, sessionStarted, executions, tenantId).ConfigureAwait(false);

            processCts.Dispose();
            heartbeatCts.Dispose();
        }
    }

    /// <summary>work item の処理の後始末として、ローカルの所有の登録を外し、始めたセッションを終える。</summary>
    /// <param name="item">処理した work item。</param>
    /// <param name="registered">ローカルの所有を登録したか。</param>
    /// <param name="sessionStarted">所有つきのセッションがまだ続いているか。</param>
    /// <param name="executions">実行のサービス。テナントの文脈を確立する前に失敗したときは null。</param>
    /// <param name="tenantId">work item のテナント ID。分からないときは null。</param>
    private async Task ReleaseProcessAsync(
        ExecutionWorkItemRow item,
        bool registered,
        bool sessionStarted,
        IExecutionService? executions,
        Guid? tenantId)
    {
        if (registered)
            _ownedRegistry.Unregister(item.ExecutionId);

        if (sessionStarted)
            await EndSessionAsync(item, executions, tenantId).ConfigureAwait(false);
    }

    /// <summary>所有つきのセッションを終える。失敗したら記録し、Engine から降ろすだけにする。</summary>
    private async Task EndSessionAsync(ExecutionWorkItemRow item, IExecutionService? executions, Guid? tenantId)
    {
        if (executions is null)
            return;

        // 打ち切りで発火済みのトークンを使うと、解放が必ず失敗する。
        using var cleanupCts = new CancellationTokenSource(CleanupTimeout);
        try
        {
            await executions.EndOwnedSessionAsync(item.ExecutionId, cleanupCts.Token).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // セッション終了はベストエフォート。
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.WorkItemSessionEndFailed(exception, item.WorkItemId, tenantId);
            await executions.AbandonLocalOwnedSessionAsync(item.ExecutionId).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// catch と finally に来た時点で外れているテナントの文脈を設定し直す。文脈を確立する前に失敗したとき（<paramref name="tenantState"/> が null）は何もしない。
    /// </summary>
    /// <param name="scopedServices">work item の処理のスコープ。</param>
    /// <param name="tenantState">work item のテナントの文脈。</param>
    /// <returns>文脈を戻す破棄可能なオブジェクト。設定しなかったときは null。</returns>
    private static IDisposable? RestoreTenantContext(IServiceProvider scopedServices, TenantContextState? tenantState) =>
        tenantState is null ? null : scopedServices.GetRequiredService<ITenantContextAccessor>().SetContext(tenantState);

    /// <summary>
    /// process CTS キャンセルをローカル Cancel IRQ・ドレインの打ち切り・heartbeat 喪失に、この順で振り分ける。
    /// </summary>
    /// <remarks>
    /// <paramref name="drainAborted"/> は、ドレインの上限時間で打ち切られ、かつ lease を失っていないときだけ true にする。
    /// lease を失っていれば、ほかの Worker がすでに取っているかもしれないので手放さない。
    /// </remarks>
    /// <returns>所有セッションを finally で終了すべきとき <see langword="true"/>。</returns>
    private async Task<bool> HandleProcessInterruptedAsync(
        ExecutionWorkItemRow item,
        IExecutionWorkQueue queue,
        IExecutionService? executions,
        bool sessionStarted,
        bool drainAborted,
        Guid? tenantId,
        CancellationToken ct)
    {
        if (_ownedRegistry.TryConsumeLocalCancel(item.ExecutionId) && executions is not null)
        {
            return await ReapplyInterruptedCancelAsync(item, queue, executions, tenantId, ct).ConfigureAwait(false);
        }

        if (drainAborted)
        {
            await AbandonForDrainAsync(item, queue, sessionStarted ? executions : null, tenantId).ConfigureAwait(false);
            return false;
        }

        logger.WorkItemLeaseLost(item.WorkItemId, tenantId);
        if (executions is not null)
            await executions.AbandonLocalOwnedSessionAsync(item.ExecutionId).ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// ローカルの Cancel に割り込まれた work item のスロットで、Cancel をもう一度適用してから work item を Complete する。
    /// </summary>
    /// <remarks>呼び出し側がテナントの文脈を設定してから呼ぶ。</remarks>
    /// <returns>所有セッションを finally で終了すべきとき <see langword="true"/>。所有を失っていて手放したとき <see langword="false"/>。</returns>
    private async Task<bool> ReapplyInterruptedCancelAsync(
        ExecutionWorkItemRow item,
        IExecutionWorkQueue queue,
        IExecutionService executions,
        Guid? tenantId,
        CancellationToken ct)
    {
        logger.WorkerLocalCancelInterrupt(item.ExecutionId, tenantId);
        // 打ち切りと重なったら ct は発火済みなので、後片付けの上限に替える。
        using var cleanupCts = new CancellationTokenSource(CleanupTimeout);
        var cancelToken = ct.IsCancellationRequested ? cleanupCts.Token : ct;
        // 割り込んだ Cancel の work item はここに無いので system にする。受け付けた Actor は先の Cancel が残す。
        try
        {
            await executions.CancelAsync(
                    item.ExecutionId.ToString("D"),
                    idempotencyKey: null,
                    CreateWorkerCommandContext(AuditOrigin.System),
                    cancelToken)
                .ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            // 割り込みの前の Cancel で実行がもう終端になり、Engine から降りていると、ここに来る。することは残っていないので、失敗にしない。
            // checkpoint が無いときなども同じ例外型なので、終端でなければ失敗として扱う。
            var status = await executions.TryGetExecutionStatusByExecutionIdAsync(item.ExecutionId, cancelToken)
                .ConfigureAwait(false);
            if (status is null || !ExecutionProjectionStatuses.IsTerminal(status))
            {
                // ここで投げ直すと、ProcessAsync の失敗の処理（記録と Release）を通らない。
                return await HandleProcessFailureAsync(item, queue, executions, exception, tenantId, cancelToken)
                    .ConfigureAwait(false);
            }

            logger.WorkerLocalCancelAlreadyTerminal(item.ExecutionId, tenantId);
        }
        catch (ExecutionOwnershipLostException)
        {
            return await HandleOwnershipLostAsync(item, queue, executions, tenantId, cancelToken)
                .ConfigureAwait(false);
        }

        await queue.CompleteAsync(item.WorkItemId, _leaseOwner, cancelToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// 実行の記録を書くときに所有を失っていた work item を、失敗に数えずに戻す。ローカルの所有は捨てて Unload する。
    /// </summary>
    /// <remarks>
    /// 書き込みのトランザクションはロールバック済み。work item の lease はまだ持っているので、所有を取れなかったときと同じく、
    /// <see cref="RetryDelay"/> の後に取り直せるように戻す。work item の処理の中だけでなく、失敗を記録するときと、
    /// 割り込んだ Cancel をやり直すときにも使う。呼び出し側がテナントの文脈を設定してから呼ぶ。
    /// </remarks>
    /// <returns>所有セッションはもう無いので、常に <see langword="false"/>。</returns>
    private async Task<bool> HandleOwnershipLostAsync(
        ExecutionWorkItemRow item,
        IExecutionWorkQueue queue,
        IExecutionService executions,
        Guid? tenantId,
        CancellationToken ct)
    {
        logger.WorkItemOwnershipLost(item.WorkItemId, item.ExecutionId, tenantId);
        await executions.AbandonLocalOwnedSessionAsync(item.ExecutionId).ConfigureAwait(false);
        await queue.ReleaseWithoutCountingAttemptAsync(
                item.WorkItemId,
                _leaseOwner,
                DateTime.UtcNow.Add(RetryDelay),
                ct)
            .ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// ステップを保存できずに Engine を打ち切った実行を、ローカルだけ捨てる。work item と DB の所有には触らない。
    /// </summary>
    /// <remarks>
    /// 突然の停止と同じ状態にして、lease が切れた後に、所有の回復と work item の取り直しで引き継がせる。
    /// 所有を手放すと lease 切れとして見つからず、work item を終えると取り直されないので、途中で止まった実行が残る。
    /// </remarks>
    private async Task AbandonUnsavedAsync(ExecutionWorkItemRow item, IExecutionService executions, Guid? tenantId)
    {
        logger.WorkItemStepNotSaved(item.WorkItemId, item.ExecutionId, tenantId);
        await executions.AbandonLocalOwnedSessionAsync(item.ExecutionId).ConfigureAwait(false);
    }

    /// <summary>
    /// ドレインの上限時間で打ち切った work item と所有を、lease 切れを待たずにほかの Worker が引き継げるように手放す。
    /// </summary>
    /// <remarks>
    /// 順は「所有の解放 → Engine からの Unload → work item の Release」。Release した時点でほかの Worker が取れるので、
    /// 先に Unload して、途中の Action が二重に進まないようにする。途中で失敗しても残りを続け、失敗した分は lease 切れに任せる。
    /// </remarks>
    /// <param name="item">手放す work item。</param>
    /// <param name="queue">work item のキュー。</param>
    /// <param name="ownedExecutions">この work item で所有を取っているときの実行サービス。取っていなければ null。</param>
    /// <param name="tenantId">テナント ID。ログに載せる。</param>
    private async Task AbandonForDrainAsync(
        ExecutionWorkItemRow item,
        IExecutionWorkQueue queue,
        IExecutionService? ownedExecutions,
        Guid? tenantId)
    {
        using var cleanupCts = new CancellationTokenSource(CleanupTimeout);
        if (ownedExecutions is not null)
        {
            await TryAbandonStepAsync(
                    () => ownedExecutions.EndOwnedSessionAsync(item.ExecutionId, cleanupCts.Token),
                    item,
                    tenantId)
                .ConfigureAwait(false);
            await ownedExecutions.AbandonLocalOwnedSessionAsync(item.ExecutionId).ConfigureAwait(false);
        }

        await TryAbandonStepAsync(
                () => queue.ReleaseWithoutCountingAttemptAsync(
                    item.WorkItemId,
                    _leaseOwner,
                    DateTime.UtcNow,
                    cleanupCts.Token),
                item,
                tenantId)
            .ConfigureAwait(false);
    }

    /// <summary>手放す処理の 1 つ。失敗は記録だけして、残りの処理を続けさせる。</summary>
    private async Task TryAbandonStepAsync(Func<Task> step, ExecutionWorkItemRow item, Guid? tenantId)
    {
        try
        {
            await step().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // 手放す処理はベストエフォート。失敗した分は lease 切れで引き継がれる。
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.WorkerDrainAbandonFailed(exception, item.WorkItemId, item.ExecutionId, tenantId);
        }
    }

    /// <summary>work item と checkpoint 所有の lease を周期延長する。失敗時は処理 CTS をキャンセルする。</summary>
    /// <returns>lease を失った（延長できなかった）とき <see langword="true"/>。処理の終了で止めたときは <see langword="false"/>。</returns>
    private async Task<bool> HeartbeatAsync(
        IExecutionWorkQueue queue,
        IExecutionService executions,
        Guid workItemId,
        Guid executionId,
        Guid? tenantId,
        CancellationTokenSource processCts,
        CancellationToken heartbeatCt)
    {
        try
        {
            using var timer = new PeriodicTimer(HeartbeatInterval);
            while (await timer.WaitForNextTickAsync(heartbeatCt).ConfigureAwait(false))
            {
                var workItemRenewed = await queue.RenewLeaseAsync(
                        workItemId,
                        _leaseOwner,
                        DateTime.UtcNow,
                        LeaseDuration,
                        heartbeatCt)
                    .ConfigureAwait(false);
                var ownershipRenewed = await executions.RenewOwnedSessionLeaseAsync(
                        executionId,
                        LeaseDuration,
                        heartbeatCt)
                    .ConfigureAwait(false);
                if (workItemRenewed && ownershipRenewed)
                    continue;

                await processCts.CancelAsync().ConfigureAwait(false);
                return true;
            }

            return false;
        }
        catch (OperationCanceledException) when (heartbeatCt.IsCancellationRequested)
        {
            // 正常停止（処理の完了または打ち切り）。
            return false;
        }
#pragma warning disable CA1031 // heartbeat 自体の失敗は処理側へ伝播し、lease 喪失として扱う
        catch (Exception exception)
        {
            logger.WorkItemHeartbeatFailed(exception, workItemId, tenantId);
            await processCts.CancelAsync().ConfigureAwait(false);
            return true;
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// 所有を取る前（テナントの解決・所有の獲得）の例外を記録して報告し、work item を試行に数えずに戻す。
    /// </summary>
    /// <remarks>
    /// <see cref="HandleProcessFailureAsync"/> に渡すと、試行の上限で、所有の無い Worker が実行を Failed にするか、
    /// 記録できずに Complete して実行を Running のまま残す。数えずに戻せば、DB が直った後の取得で所有を取り、開始・再開・Cancel を適用できる。
    /// 障害が続く間は <see cref="RetryDelay"/> ごとに試し、そのたびに記録する。
    /// </remarks>
    /// <param name="item">戻す work item。</param>
    /// <param name="queue">work item のキュー。</param>
    /// <param name="exception">発生した例外。</param>
    /// <param name="tenantId">テナント ID。解決する前なら null。</param>
    /// <param name="ct">キャンセル。</param>
    private async Task ReleaseFailedBeforeOwnershipAsync(
        ExecutionWorkItemRow item,
        IExecutionWorkQueue queue,
        Exception exception,
        Guid? tenantId,
        CancellationToken ct)
    {
        logger.WorkItemFailedBeforeOwnership(exception, item.WorkItemId, item.ExecutionId, tenantId);
        unexpectedExceptions.Report(
            exception,
            new UnexpectedExceptionTags(
                TenantId: tenantId,
                ExecutionId: item.ExecutionId.ToString("D"),
                WorkItemId: item.WorkItemId));
        await queue.ReleaseWithoutCountingAttemptAsync(
                item.WorkItemId,
                _leaseOwner,
                DateTime.UtcNow.Add(RetryDelay),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 恒久の失敗か試行の上限なら、実行を終えて Complete する。それ以外は Release する。
    /// </summary>
    /// <remarks>
    /// <para>Checkpoint の形式の版が新しいときは、新しい Worker に任せるために、試行に数えずに戻す。</para>
    /// <para>Cancel が恒久の失敗か上限に達したときも、実行を Cancelled にする。終端にできたら、監査イベントを足すために数えずに戻し、もう一度取らせる。
    /// 既に終端なら、それ以上できることが無いので Complete する。</para>
    /// <para>別のスロットが動かしている実行への Cancel と再開（<paramref name="executions"/> が null）は、捨てずに数えずに戻す。そのスロットが終わった後に適用する。</para>
    /// <para>実行を終える処理（<see cref="IExecutionService.EndUnrecoverableAsync"/>）はテナントの文脈を要るので、呼び出し側が文脈を設定してから呼ぶ。
    /// 文脈が無いと例外になり、Complete まで届かず、lease が切れるたびに取り直され続ける。</para>
    /// <para>終えるときに所有を失っていたら、別の Worker が実行を進めているので、元の失敗をログに残したうえで、Complete せずに数えずに戻す。</para>
    /// </remarks>
    /// <returns>所有セッションを finally で終了すべきとき <see langword="true"/>。所有を失っていて手放したとき <see langword="false"/>。</returns>
    private async Task<bool> HandleProcessFailureAsync(
        ExecutionWorkItemRow item,
        IExecutionWorkQueue queue,
        IExecutionService? executions,
        Exception exception,
        Guid? tenantId,
        CancellationToken ct)
    {
        if (WorkItemFailureClassifier.NeedsNewerWorker(exception))
        {
            logger.WorkItemNeedsNewerWorker(exception, item.WorkItemId, item.ExecutionId, tenantId);
            await ReleaseUncountedAsync(item, queue, ct).ConfigureAwait(false);
            return true;
        }

        var permanent = WorkItemFailureClassifier.IsPermanent(exception);
        var atLimit = item.Attempts >= _worker.MaxAttempts;
        if (!permanent)
        {
            unexpectedExceptions.Report(
                exception,
                new UnexpectedExceptionTags(
                    TenantId: tenantId,
                    ExecutionId: item.ExecutionId.ToString("D"),
                    WorkItemId: item.WorkItemId));
        }

        if (!permanent && !atLimit)
        {
            logger.WorkItemFailed(exception, item.WorkItemId, tenantId);
            await queue.ReleaseAsync(
                    item.WorkItemId,
                    _leaseOwner,
                    DateTime.UtcNow.Add(RetryDelay),
                    ct)
                .ConfigureAwait(false);
            return true;
        }

        var isCancel = item.Kind is ExecutionWorkItemKinds.Cancel;
        if (executions is null)
        {
            // 実行は別のスロットが動かしているので、ここでは終えられない。捨てると Cancel や再開が適用されないまま残る。
            logger.WorkItemFailed(exception, item.WorkItemId, tenantId);
            await ReleaseUncountedAsync(item, queue, ct).ConfigureAwait(false);
            return true;
        }

        bool ended;
        try
        {
            ended = await executions
                .EndUnrecoverableAsync(
                    item.ExecutionId,
                    isCancel ? null : WorkItemFailureClassifier.GetFailureCode(exception),
                    ct)
                .ConfigureAwait(false);
        }
        catch (ExecutionOwnershipLostException)
        {
            logger.WorkItemFailed(exception, item.WorkItemId, tenantId);
            return await HandleOwnershipLostAsync(item, queue, executions, tenantId, ct).ConfigureAwait(false);
        }

        var reason = WorkItemFailureClassifier.DescribeReason(exception)
            ?? WorkItemFailureClassifier.ReasonMaxAttempts;
        logger.WorkItemPermanentFailure(
            exception,
            item.WorkItemId,
            item.ExecutionId,
            item.Kind,
            reason,
            tenantId);
        if (isCancel && ended)
            await ReleaseUncountedAsync(item, queue, ct).ConfigureAwait(false);
        else
            await queue.CompleteAsync(item.WorkItemId, _leaseOwner, ct).ConfigureAwait(false);

        return true;
    }

    /// <summary>work item を、試行に数えずに少し後へ戻す。</summary>
    private Task ReleaseUncountedAsync(ExecutionWorkItemRow item, IExecutionWorkQueue queue, CancellationToken ct) =>
        queue.ReleaseWithoutCountingAttemptAsync(
            item.WorkItemId,
            _leaseOwner,
            DateTime.UtcNow.Add(RetryDelay),
            ct);

    /// <summary>Worker が Engine 操作に付ける CommandRequestContext。</summary>
    /// <param name="auditOrigin">監査イベントに残す Actor と相関 ID。</param>
    /// <param name="publishingExecutionId"><c>event.publish</c> で発行した実行。それ以外は null。</param>
    /// <param name="workItemId">再開の work item の ID。それ以外は null。</param>
    private static CommandRequestContext CreateWorkerCommandContext(
        AuditOrigin auditOrigin,
        Guid? publishingExecutionId = null,
        Guid? workItemId = null) =>
        new(
            WorkerCommandMethod,
            WorkerCommandPath,
            AuditOrigin: auditOrigin,
            PublishingExecutionId: publishingExecutionId,
            WorkItemId: workItemId);

    /// <summary>work item の列から、受け付けた操作の Actor と相関 ID を組み立てる。列が空なら system。</summary>
    private static AuditOrigin ToAuditOrigin(ExecutionWorkItemRow item) =>
        AuditOrigin.FromPersisted(item.ActorKind, item.ActorId, item.CorrelationId);

    private static Task ProcessItemAsync(IExecutionService executions, ExecutionWorkItemRow item, CancellationToken ct) =>
        item.Kind switch
        {
            ExecutionWorkItemKinds.Resume =>
                ResumeAsync(executions, item, ct),
            ExecutionWorkItemKinds.Cancel =>
                executions.CancelAsync(
                    item.ExecutionId.ToString("D"),
                    idempotencyKey: null,
                    CreateWorkerCommandContext(ToAuditOrigin(item)),
                    ct),
            ExecutionWorkItemKinds.Start =>
                StartAsync(executions, item, ct),
            _ => throw new InvalidOperationException($"Unknown execution work item kind '{item.Kind}'.")
        };

    private static Task ResumeAsync(IExecutionService executions, ExecutionWorkItemRow item, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<ExecutionResumeWorkItemPayload>(
                item.Payload,
                ExecutionWorkItemPayloadJson.Options)
            ?? throw new InvalidOperationException("Resume work item payload is invalid.");

        if (string.Equals(payload.Mode, ExecutionResumeWorkItemModes.Recovery, StringComparison.Ordinal))
        {
            return executions.RecoverExecutionAsync(
                item.ExecutionId,
                CreateWorkerCommandContext(AuditOrigin.System),
                ct);
        }

        if (!string.Equals(payload.Mode, ExecutionResumeWorkItemModes.Event, StringComparison.Ordinal))
            throw new InvalidOperationException($"Unknown resume mode '{payload.Mode}'.");

        if (string.IsNullOrWhiteSpace(payload.NodeId) || string.IsNullOrWhiteSpace(payload.EventName))
            throw new InvalidOperationException("Event resume payload requires nodeId and eventName.");

        return executions.ResumeNodeAsync(
            item.ExecutionId.ToString("D"),
            payload.NodeId,
            payload.EventName,
            idempotencyKey: null,
            CreateWorkerCommandContext(ToAuditOrigin(item), payload.PublishingExecutionId, item.WorkItemId),
            ct);
    }

    private static Task StartAsync(
        IExecutionService executions,
        ExecutionWorkItemRow item,
        CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<ExecutionStartWorkItemPayload>(
                item.Payload,
                ExecutionWorkItemPayloadJson.Options)
            ?? throw new InvalidOperationException("Start work item payload is invalid.");
        ArgumentNullException.ThrowIfNull(payload.Request);
        return executions.ExecuteQueuedStartAsync(payload.ExecutionId, payload.Request, payload.ForkBranch, ct);
    }
}
