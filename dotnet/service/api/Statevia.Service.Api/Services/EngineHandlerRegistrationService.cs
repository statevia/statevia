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
/// Checkpoint の渡し先は、渡された Checkpoint を保存せず、保存のゲートの中で Engine から取り直した断面を保存する。
/// 保存するのは、待機か合流待ちのときだけ（<c>PersistCheckpointKeepLoadedAsync</c>）。
/// </para>
/// <para>ハンドラの中の処理は、実行のテナントを引いてテナントの文脈を設定してから呼ぶ。テナントが無い実行は何もしない。</para>
/// </remarks>
/// <param name="scopeFactory">スコープ付きのサービスを解決するためのファクトリ。</param>
/// <param name="executionEngine">ハンドラを登録する Engine。</param>
/// <param name="projectionQueue">ステップ完了の後に投影の更新を積む投影キュー。</param>
/// <param name="logger">ロガー。</param>
internal sealed class EngineHandlerRegistrationService(
    IServiceScopeFactory scopeFactory,
    IExecutionEngine executionEngine,
    IExecutionProjectionUpdateQueue projectionQueue,
    ILogger<EngineHandlerRegistrationService> logger) : IHostedLifecycleService, IDisposable
{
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

    /// <summary>Engine の通知ハンドラを外す。以降の通知は何もしない。</summary>
    /// <param name="cancellationToken">停止の取り消し（使わない）。</param>
    /// <returns>ハンドラを外した完了済みのタスク。</returns>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        executionEngine.SetCheckpointSink(null);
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
            var handler = scope.ServiceProvider.GetRequiredService<IForkExpansionHostHandler>();
            var tenantState = new TenantContextState(
                tenantLookup.TenantId,
                tenantLookup.TenantKey,
                PrincipalId: null,
                tenantLookup.Lifecycle);

            await TenantExecutionScope
                .RunAsync(
                    accessor,
                    tenantState,
                    () => handler.HandleAsync(evt, stoppingToken))
                .ConfigureAwait(false);
        });
    }

    /// <summary>
    /// ステップ完了: keep-loaded checkpoint ののち投影更新を enqueue する。
    /// </summary>
    private async Task HandleStepAsync(string engineExecutionId, CancellationToken ct)
    {
        if (!Guid.TryParse(engineExecutionId, out var parsedExecutionId))
            return;

        using var scope = scopeFactory.CreateScope();
        var platformData = scope.ServiceProvider.GetRequiredService<IPlatformDataAccess>();
        var tenantLookup = await platformData
            .FindExecutionTenantAsync(parsedExecutionId, ct)
            .ConfigureAwait(false);
        if (tenantLookup is not null)
        {
            var accessor = scope.ServiceProvider.GetRequiredService<ITenantContextAccessor>();
            var executions = scope.ServiceProvider.GetRequiredService<IExecutionService>();
            var tenantState = new TenantContextState(
                tenantLookup.TenantId,
                tenantLookup.TenantKey,
                PrincipalId: null,
                tenantLookup.Lifecycle);

            await TenantExecutionScope
                .RunAsync(
                    accessor,
                    tenantState,
                    () => executions.PersistCheckpointKeepLoadedAsync(engineExecutionId, ct))
                .ConfigureAwait(false);
        }

        await projectionQueue.EnqueueAsync(parsedExecutionId, ct).ConfigureAwait(false);
    }

    /// <summary>ステップごとの Checkpoint を受け取り、保存と投影の更新の投入を呼ぶ渡し先。</summary>
    /// <param name="owner">保存と投入を行う登録役。</param>
    /// <param name="stoppingToken">保存に渡す停止トークン。Engine から渡されるトークンは使わない。</param>
    private sealed class StepCheckpointSink(
        EngineHandlerRegistrationService owner,
        CancellationToken stoppingToken) : ICheckpointSink
    {
        /// <inheritdoc />
        public async ValueTask AcceptAsync(ExecutionRuntimeCheckpoint checkpoint, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(checkpoint);
            await owner.HandleStepAsync(checkpoint.ExecutionId, stoppingToken).ConfigureAwait(false);
        }
    }
}
