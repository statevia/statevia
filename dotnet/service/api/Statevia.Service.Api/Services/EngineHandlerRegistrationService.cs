using Statevia.Core.Engine.Abstractions;
using Statevia.Infrastructure.Security;

namespace Statevia.Service.Api.Services;

/// <summary>
/// Engine に Checkpoint の渡し先と 2 つの通知ハンドラ（待機・Fork 展開）を登録し、実行の記録の書き込みと投影キューへの投入を呼ぶホストサービス。
/// </summary>
/// <remarks>
/// <para>
/// 投影キュー（<see cref="ExecutionProjectionUpdateQueueService"/>）から分けた登録役。投影キューは Engine のハンドラを登録しないので、
/// 投影の処理を変えても、Checkpoint の保存と Fork の展開の経路は変わらない。
/// </para>
/// <para>
/// ハンドラは <see cref="StartAsync"/> の中で同期に登録する。登録を遅らせると、起動直後の Worker が始めた実行のステップ完了通知
/// （Checkpoint の保存と投影の更新）を取りこぼす。起動は投影キュー → 本サービス → Worker の順、停止はその逆になるよう、
/// DI の登録順で投影キューの直後に置く（<c>AddStateviaExecutionRuntime</c>）。
/// </para>
/// <para>
/// 停止では <see cref="StopAsync"/> でハンドラを外し、ハンドラに渡した停止トークンは、投影キューのドレインが終わった後の
/// <see cref="StoppedAsync"/> で取り消す（動いている保存を、投影キューのドレインより先に打ち切らないため）。
/// </para>
/// <para>
/// Checkpoint の渡し先は、すべてのステップを、渡された断面のまま保存する（<c>PersistCheckpointKeepLoadedAsync</c>）。
/// 保存に失敗したら間隔を空けてやり直し、それでも失敗したら Engine を打ち切る（保存できないまま次の Action を呼ばない）。
/// </para>
/// <para>ハンドラの中の処理は、実行のテナントを引いてテナントの文脈を設定してから呼ぶ。テナントが無い（消えた）実行では、通知は何もせず、ステップの保存は例外にして Engine を打ち切る。</para>
/// </remarks>
/// <param name="scopeFactory">スコープ付きのサービスを解決するためのファクトリ。</param>
/// <param name="executionEngine">ハンドラを登録する Engine。</param>
/// <param name="projectionQueue">ステップ完了の後に投影の更新を積む投影キュー。</param>
/// <param name="ownership">所有の世代と、保存に失敗した記録を持つトラッカー。</param>
/// <param name="timeProvider">保存をやり直す間隔の計測に使う時計。</param>
/// <param name="logger">ロガー。</param>
internal sealed class EngineHandlerRegistrationService(
    IServiceScopeFactory scopeFactory,
    IExecutionEngine executionEngine,
    IExecutionProjectionUpdateQueue projectionQueue,
    ExecutionOwnershipTracker ownership,
    TimeProvider timeProvider,
    ILogger<EngineHandlerRegistrationService> logger) : IHostedLifecycleService, IDisposable
{
    /// <summary>ステップの保存に失敗したとき、次に試すまでの間隔。使い切ったら打ち切る。</summary>
    /// <remarks>
    /// 合計は約 9 秒。DB の再起動や接続の一時的な不足をやり過ごせる長さで、所有の lease（1 分）より十分短くする。
    /// 打ち切ると lease が切れるまで実行が止まり、動き終えた Action をやり直すので、1 回の失敗では打ち切らない。
    /// </remarks>
    internal static readonly IReadOnlyList<TimeSpan> StepSaveRetryDelays =
    [
        TimeSpan.FromMilliseconds(200),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(5),
    ];

    // ハンドラの中の処理に渡す停止トークン。StoppedAsync で取り消す。
    private readonly CancellationTokenSource _handlerStopping = new();

    // Dispose 済みか。WebApplicationFactory などは Dispose の後に停止を呼ぶことがあるため、破棄済みの CTS に触れないよう使う。
    private bool _disposed;

    /// <inheritdoc />
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Checkpoint の渡し先と通知ハンドラを同期に登録する。</summary>
    /// <param name="cancellationToken">起動の取り消し（使わない）。</param>
    /// <returns>登録を終えた完了済みのタスク。</returns>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        RegisterEngineHandlers(_handlerStopping.Token);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Engine の通知ハンドラを外す。以降の通知は何もしない。Checkpoint の渡し先は外さない。</summary>
    /// <remarks>
    /// 渡し先を外すと、Engine は保存先の無い構成とみなし、保存を待たずに次の Action を呼ぶ。
    /// 残しておけば、停止の後のステップは保存できずに終わり、次へ進まない。
    /// </remarks>
    /// <param name="cancellationToken">停止の取り消し（使わない）。</param>
    /// <returns>ハンドラを外した完了済みのタスク。</returns>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        executionEngine.SetSuspendHandler(null);
        executionEngine.SetForkExpansionHandler(null);
        return Task.CompletedTask;
    }

    /// <summary>すべてのホストサービスが止まった後に、ハンドラに渡した停止トークンを取り消す。</summary>
    /// <param name="cancellationToken">停止の取り消し（使わない）。</param>
    /// <returns>取り消しを終えると完了するタスク。</returns>
    public async Task StoppedAsync(CancellationToken cancellationToken)
    {
        if (!_disposed)
            await _handlerStopping.CancelAsync().ConfigureAwait(false);
    }

    /// <summary>ハンドラの停止トークンを取り消してから破棄する。</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _handlerStopping.Cancel();
        _handlerStopping.Dispose();
    }

    /// <summary>
    /// Engine の Checkpoint の渡し先と、待機・Fork 展開の通知ハンドラを登録する。
    /// </summary>
    /// <param name="stoppingToken">ハンドラ内の処理に渡す停止トークン。</param>
    private void RegisterEngineHandlers(CancellationToken stoppingToken)
    {
        // Engine からの通知は executionId(string) で届くので Guid へ変換して queue へ流す。
        // ステップ完了ごとに checkpoint（Unload なし）を先に永続化し、続けて投影更新を enqueue する。
        executionEngine.SetCheckpointSink(new StepCheckpointSink(this, stoppingToken));

        executionEngine.SetSuspendHandler(async (executionId, nodeId) =>
        {
            if (!Guid.TryParse(executionId, out var parsedExecutionId))
            {
                logger.SkipSuspendCheckpointInvalidExecutionId(executionId);
                return;
            }

            using var scope = scopeFactory.CreateScope();
            var platformData = scope.ServiceProvider.GetRequiredService<IPlatformDataAccess>();
            var tenantLookup = await platformData
                .FindExecutionTenantAsync(parsedExecutionId, stoppingToken)
                .ConfigureAwait(false);
            if (tenantLookup is null)
            {
                logger.SkipSuspendCheckpointTenantNotFound(parsedExecutionId);
                return;
            }

            var accessor = scope.ServiceProvider.GetRequiredService<ITenantContextAccessor>();
            var executions = scope.ServiceProvider.GetRequiredService<IExecutionService>();
            var tenantState = new TenantContextState(
                tenantLookup.TenantId,
                tenantLookup.TenantKey,
                PrincipalId: null,
                tenantLookup.Lifecycle);

            // Guid 再フォーマットせず Engine 辞書キーをそのまま使う。テナント文脈は FK / filter 用。
            await TenantExecutionScope
                .RunAsync(
                    accessor,
                    tenantState,
                    () => executions.PersistCheckpointAndUnloadByEngineIdAsync(
                        executionId,
                        nodeId,
                        stoppingToken))
                .ConfigureAwait(false);
        });

        executionEngine.SetForkExpansionHandler(async evt =>
        {
            if (!Guid.TryParse(evt.ExecutionId, out var parsedExecutionId))
            {
                logger.SkipSuspendCheckpointInvalidExecutionId(evt.ExecutionId);
                return;
            }

            // 合流のための復元でも展開の通知が届く。子は全部終わっているので何もしない。続けると、展開の失敗が合流後の実行を打ち切る。
            if (ownership.IsJoining(parsedExecutionId, evt.SourceNodeId))
            {
                logger.ForkExpansionSkippedWhileJoining(parsedExecutionId, evt.SourceNodeId);
                return;
            }

            try
            {
                await ExpandForkAsync(parsedExecutionId, evt, stoppingToken).ConfigureAwait(false);
            }
            catch
            {
                // 子を作れたか分からない。合流待ちとして降ろすと取り残されるので、保存済みの Checkpoint からやり直させる。ログは Engine が残す。
                AbortForTakeover(parsedExecutionId, evt.ExecutionId);
                throw;
            }
        });
    }

    /// <summary>実行のテナントの文脈で、Fork を展開する。</summary>
    /// <remarks>展開できなければ必ず例外にする。戻ると、呼び出し元は子を作れたとみなす。</remarks>
    private async Task ExpandForkAsync(Guid executionId, ForkExpansionEvent forkEvent, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var tenantState = await ResolveTenantAsync(scope.ServiceProvider, executionId, ct).ConfigureAwait(false);
        var accessor = scope.ServiceProvider.GetRequiredService<ITenantContextAccessor>();
        var handler = scope.ServiceProvider.GetRequiredService<IForkExpansionHostHandler>();
        await TenantExecutionScope
            .RunAsync(accessor, tenantState, () => handler.HandleAsync(forkEvent, ct))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// ステップ完了: 渡された断面を保存し、続けて投影の更新を積む。
    /// </summary>
    /// <remarks>
    /// 終端のステップも保存する。保存できなければ、終端の前の最後の Checkpoint から引き継がせる。
    /// 投影は遅れてよいので、積めなくても例外にしない（追いつきが積み直す）。
    /// </remarks>
    private async Task HandleStepAsync(ExecutionRuntimeCheckpoint checkpoint, CancellationToken discarded, CancellationToken ct)
    {
        if (!Guid.TryParse(checkpoint.ExecutionId, out var executionId))
            return;

        await SaveStepOrAbortAsync(executionId, checkpoint, discarded, ct).ConfigureAwait(false);

        try
        {
            await projectionQueue.EnqueueAsync(executionId, ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // 投影の失敗で実行を止めない。
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.StepProjectionEnqueueFailed(exception, executionId);
        }
    }

    /// <summary>ステップを保存する。失敗したら <see cref="StepSaveRetryDelays"/> の間隔でやり直し、それでも失敗したら Engine を打ち切る。</summary>
    /// <remarks>
    /// <para>打ち切った後は例外を投げ、Engine に次の Action を呼ばせない。Worker は所有に残した記録を見て、
    /// 突然の停止と同じく、lease が切れた後に最後の Checkpoint から引き継がせる。</para>
    /// <para>所有を失っていたとき（<see cref="ExecutionOwnershipLostException"/>）は、やり直しても保存できないので、すぐ打ち切る。</para>
    /// <para>やり直す間に所有の世代が変わっていても、載っていれば打ち切る。同じ Worker が次の世代で取り直したときは、
    /// この Engine がそのまま続きに使われているので、残すと次の Action を呼ばないまま止まる。</para>
    /// <para>やり直す間にこの Engine の実行が手放されていたら（<paramref name="discarded"/>）、やり直しも打ち切りもしない。
    /// 同じ実行が載せ直されていることがあり、新しいほうを打ち切らないため。始めた保存は途中で取り消さない。</para>
    /// </remarks>
    private async Task SaveStepOrAbortAsync(
        Guid executionId,
        ExecutionRuntimeCheckpoint checkpoint,
        CancellationToken discarded,
        CancellationToken ct)
    {
        var engineExecutionId = checkpoint.ExecutionId;
        using var retryStopping = CancellationTokenSource.CreateLinkedTokenSource(discarded, ct);
        var failures = 0;
        while (true)
        {
            try
            {
                await SaveStepAsync(executionId, checkpoint, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (exception is not ExecutionOwnershipLostException
                && !retryStopping.IsCancellationRequested
                && failures < StepSaveRetryDelays.Count)
            {
                var delay = StepSaveRetryDelays[failures];
                failures++;
                logger.StepSaveRetrying(exception, executionId, failures, delay.TotalMilliseconds);
                await Task.Delay(delay, timeProvider, retryStopping.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (!retryStopping.IsCancellationRequested)
            {
                if (AbortForTakeover(executionId, engineExecutionId))
                    logger.StepSaveAborted(exception, executionId, failures + 1);

                throw;
            }
        }
    }

    /// <summary>保存できなかった実行として所有に記録し、Engine を打ち切る。Worker は、最後の Checkpoint からの引き継ぎに任せる。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="engineExecutionId">Engine に渡した実行 ID。</param>
    /// <returns>打ち切ったら <see langword="true"/>。もう載っていなければ、何もせずに <see langword="false"/>。</returns>
    private bool AbortForTakeover(Guid executionId, string engineExecutionId)
    {
        if (executionEngine.GetSnapshot(engineExecutionId) is null)
            return false;

        // 記録が先。Engine が降りたのを Worker が見たときに、記録が見えているようにする。
        ownership.MarkStepSaveFailed(executionId);
        executionEngine.AbortAndUnload(engineExecutionId);
        return true;
    }

    /// <summary>実行のテナントの文脈で、ステップを保存する（Unload しない）。</summary>
    private async Task SaveStepAsync(Guid executionId, ExecutionRuntimeCheckpoint checkpoint, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var tenantState = await ResolveTenantAsync(scope.ServiceProvider, executionId, ct).ConfigureAwait(false);
        var accessor = scope.ServiceProvider.GetRequiredService<ITenantContextAccessor>();
        var executions = scope.ServiceProvider.GetRequiredService<IExecutionService>();
        await TenantExecutionScope
            .RunAsync(
                accessor,
                tenantState,
                () => executions.PersistCheckpointKeepLoadedAsync(checkpoint, ct))
            .ConfigureAwait(false);
    }

    /// <summary>所有と一緒に控えたテナントを返す。所有の登録が無い Engine だけ、実行から引く。</summary>
    /// <remarks>
    /// 引けなければ、実行が消えているので <see cref="ExecutionOwnershipLostException"/> にする。
    /// 何もせずに戻ると、Engine が保存や展開の無いまま先へ進む。
    /// </remarks>
    private async Task<TenantContextState> ResolveTenantAsync(IServiceProvider services, Guid executionId, CancellationToken ct) =>
        ownership.GetTenantOrNull(executionId)
        ?? await FindTenantOrNullAsync(services, executionId, ct).ConfigureAwait(false)
        ?? throw ExecutionOwnershipLostException.NotHeld(executionId);

    private static async Task<TenantContextState?> FindTenantOrNullAsync(
        IServiceProvider services,
        Guid executionId,
        CancellationToken ct)
    {
        var lookup = await services.GetRequiredService<IPlatformDataAccess>()
            .FindExecutionTenantAsync(executionId, ct)
            .ConfigureAwait(false);
        return lookup is null
            ? null
            : new TenantContextState(lookup.TenantId, lookup.TenantKey, PrincipalId: null, lookup.Lifecycle);
    }

    /// <summary>ステップごとの Checkpoint を受け取り、保存と投影の更新の投入を呼ぶ渡し先。</summary>
    /// <param name="owner">保存と投入を行う登録役。</param>
    /// <param name="stoppingToken">保存に渡す停止トークン。Engine から渡されるトークン（実行を手放した合図）は、保存のやり直しをやめる判断だけに使う。</param>
    private sealed class StepCheckpointSink(
        EngineHandlerRegistrationService owner,
        CancellationToken stoppingToken) : ICheckpointSink
    {
        /// <inheritdoc />
        public async ValueTask AcceptAsync(ExecutionRuntimeCheckpoint checkpoint, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(checkpoint);
            await owner.HandleStepAsync(checkpoint, cancellationToken, stoppingToken).ConfigureAwait(false);
        }
    }
}
