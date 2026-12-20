using Microsoft.Extensions.Options;
using Statevia.Infrastructure.Security;
using Statevia.Service.Api.Configuration;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Statevia.Service.Api.Services;

/// <summary>
/// ノード完了通知を受け、実行投影更新を逐次処理するキューサービス。
/// </summary>
/// <remarks>
/// Engine の通知ハンドラは登録しない。ステップ完了・待機・Fork 展開の通知は <see cref="EngineHandlerRegistrationService"/> が受け、
/// ステップ完了の後に <see cref="EnqueueAsync"/> を呼ぶ。
/// 投影に失敗したら、ログに残して終える（その場では再試行しない）。遅れは <see cref="ExecutionProjectionCatchUpHostedService"/> が見つけて積み直す。
/// 失敗した実行は <see cref="GetDeferredExecutionIds"/> で返し、次の試行の時刻まで追いつきの対象から外す。
/// </remarks>
internal sealed class ExecutionProjectionUpdateQueueService : BackgroundService, IExecutionProjectionUpdateQueue
{
    /// <summary>失敗した実行を、次に追いつきの対象にするまでの最初の間隔。追いつきの周期と同じで、続けて失敗するたびに倍にする。</summary>
    private static readonly TimeSpan InitialFailureDelay = TimeSpan.FromSeconds(30);

    /// <summary>失敗した実行を、次に追いつきの対象にするまでの間隔の上限。</summary>
    private static readonly TimeSpan MaxFailureDelay = TimeSpan.FromMinutes(10);

    /// <summary>投影に失敗した実行の、連続の失敗回数と、次に追いつきの対象にする時刻。</summary>
    private sealed record ProjectionFailure(int ConsecutiveCount, DateTime RetryAfterUtc);

    /// <summary>
    /// execution 単位の局所状態。
    /// </summary>
    private sealed class ExecutionQueueState
    {
        // 同一 execution の状態遷移はこの lock で直列化する。
        internal object Gate { get; } = new();
        // キュー投入済み（または再投入予約あり）を示すフラグ。
        internal bool IsQueued { get; set; }
        // 現在ワーカーが当該 execution を処理中かどうか。
        internal bool IsProcessing { get; set; }
        // デバウンス判定用の最終 enqueue 時刻。
        internal DateTime LastEnqueuedAtUtc { get; set; } = DateTime.UtcNow;
        // drain 待ちの同期に使う。idle になったら完了させる。
        internal TaskCompletionSource<bool> IdleSignal { get; set; } = CreateCompletedSignal();

        /// <summary>drain 待機用の未完了シグナルを生成する。</summary>
        internal static TaskCompletionSource<bool> CreatePendingSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>初期状態（idle）を表す完了済みシグナルを生成する。</summary>
        internal static TaskCompletionSource<bool> CreateCompletedSignal()
        {
            var taskCompletionSource = CreatePendingSignal();
            _ = taskCompletionSource.TrySetResult(true);
            return taskCompletionSource;
        }
    }

    private readonly Channel<Guid> _globalQueue;
    private readonly ConcurrentDictionary<Guid, ExecutionQueueState> _states = new();
    private readonly ConcurrentDictionary<Guid, ProjectionFailure> _failures = new();
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ExecutionProjectionUpdateQueueService> _logger;
    private readonly int _debounceMs;

    /// <summary>新しいインスタンスを初期化する。</summary>
    /// <param name="scopeFactory">スコープ付きのサービスを解決するためのファクトリ。</param>
    /// <param name="options">投影の更新キューの設定。</param>
    /// <param name="logger">ロガー。</param>
    public ExecutionProjectionUpdateQueueService(
        IServiceScopeFactory scopeFactory,
        IOptions<ExecutionProjectionQueueOptions> options,
        ILogger<ExecutionProjectionUpdateQueueService> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        var queueOptions = options.Value;

        if (queueOptions.MaxGlobalQueueSize < 1)
            throw new ArgumentException("ExecutionProjectionQueue:MaxGlobalQueueSize must be >= 1");
        if (queueOptions.ProjectionFlushDebounceMs is < 0 or > 250)
            throw new ArgumentException("ExecutionProjectionQueue:ProjectionFlushDebounceMs must be between 0 and 250");

        _scopeFactory = scopeFactory;
        _logger = logger;
        _debounceMs = queueOptions.ProjectionFlushDebounceMs;

        // global queue は有界。満杯時は WriteAsync が待機し、ドロップしない。
        _globalQueue = Channel.CreateBounded<Guid>(new BoundedChannelOptions(queueOptions.MaxGlobalQueueSize)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    }

    /// <inheritdoc />
    public async Task EnqueueAsync(Guid executionId, CancellationToken ct)
    {
        var state = _states.GetOrAdd(executionId, _ => new ExecutionQueueState());
        var shouldWrite = false;

        lock (state.Gate)
        {
            state.LastEnqueuedAtUtc = DateTime.UtcNow;
            if (!state.IsQueued && !state.IsProcessing)
            {
                // idle -> active 遷移。drain 待ちが同期できるよう pending signal を作り直す。
                if (state.IdleSignal.Task.IsCompleted)
                    state.IdleSignal = ExecutionQueueState.CreatePendingSignal();
                state.IsQueued = true;
                shouldWrite = true;
            }
            else
            {
                // 既に queue/processing 中なら、execution 単位 1 スロットに併合する。
                state.IsQueued = true;
            }
        }

        if (!shouldWrite)
            return;

        try
        {
            await _globalQueue.Writer.WriteAsync(executionId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 積めなかったのに投入済みのままにすると、以後の投入が併合されて投影されず、drain も終わらない。
            lock (state.Gate)
            {
                state.IsQueued = false;
                state.IdleSignal.TrySetResult(true);
            }

            throw;
        }
    }

    /// <summary>投影に失敗して、次の試行の時刻を待っている実行を返す。</summary>
    /// <remarks>読めない Checkpoint などで失敗し続ける実行が、追いつきの 1 回の件数の枠をふさがないようにするため。</remarks>
    /// <param name="nowUtc">現在時刻（UTC）。</param>
    /// <returns>実行 ID の一覧。無ければ空。</returns>
    internal IReadOnlyCollection<Guid> GetDeferredExecutionIds(DateTime nowUtc)
    {
        // 次の試行の時刻を過ぎても試されない実行は、ほかのプロセスが追いつかせたか終端になったので、記録を捨てる。
        foreach (var entry in _failures.Where(entry => entry.Value.RetryAfterUtc + MaxFailureDelay < nowUtc))
            _failures.TryRemove(entry);

        return _failures.Where(entry => entry.Value.RetryAfterUtc > nowUtc).Select(entry => entry.Key).ToArray();
    }

    /// <inheritdoc />
    public async Task DrainAsync(Guid executionId, CancellationToken ct)
    {
        if (!_states.TryGetValue(executionId, out var state))
            return;

        // 「queued でも processing でもない」状態になるまで待機する。
        while (true)
        {
            Task waitTask;
            lock (state.Gate)
            {
                if (!state.IsQueued && !state.IsProcessing)
                    return;
                waitTask = state.IdleSignal.Task;
            }

            await waitTask.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        RunWorkerLoopAsync(stoppingToken);

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await DrainPendingExecutionsOnShutdownAsync(cancellationToken).ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 正常停止時に既知 execution の pending / processing を可能な限りドレインする。
    /// </summary>
    private async Task DrainPendingExecutionsOnShutdownAsync(CancellationToken cancellationToken)
    {
        var executionIds = _states.Keys.ToArray();
        if (executionIds.Length == 0)
            return;

        var drainTasks = executionIds.Select(executionId => DrainAsync(executionId, cancellationToken));
        try
        {
            await Task.WhenAll(drainTasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var remainingCount = CountActiveExecutions();
            _logger.DrainShutdownTimeout(remainingCount);
            throw;
        }
    }

    /// <summary>
    /// 未ドレイン（queued / processing）状態の execution 件数を数える。
    /// </summary>
    private int CountActiveExecutions()
    {
        var count = 0;
        foreach (var state in _states.Values)
        {
            lock (state.Gate)
            {
                if (state.IsQueued || state.IsProcessing)
                    count += 1;
            }
        }

        return count;
    }

    /// <summary>
    /// グローバル待ち行列を読み続け、execution 単位処理へ振り分けるワーカーループ。
    /// </summary>
    private async Task RunWorkerLoopAsync(CancellationToken stoppingToken)
    {
        // 単一 reader で global queue を取り出し、execution 単位処理へ委譲する。
        while (await _globalQueue.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
        {
            while (_globalQueue.Reader.TryRead(out var executionId))
            {
                if (!_states.TryGetValue(executionId, out var state))
                    continue;

                await ProcessExecutionAsync(executionId, state, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 単一 execution の pending 要求を処理する。
    /// processing 中に再通知が来た場合は 1 ループ追加して取りこぼしを防ぐ。更新に失敗しても、その間に来た通知の分は続ける。
    /// </summary>
    private async Task ProcessExecutionAsync(Guid executionId, ExecutionQueueState state, CancellationToken stoppingToken)
    {
        lock (state.Gate)
        {
            if (state.IsProcessing)
                return;

            state.IsProcessing = true;
            state.IsQueued = false;
        }

        try
        {
            while (true)
            {
                // 同一 execution の短時間バーストをまとめる。
                await DelayForDebounceAsync(state, stoppingToken).ConfigureAwait(false);
                await TryUpdateProjectionAsync(executionId, stoppingToken).ConfigureAwait(false);

                lock (state.Gate)
                {
                    if (state.IsQueued)
                    {
                        // 処理中に追加通知が来たので、もう 1 周だけ続ける。
                        state.IsQueued = false;
                        continue;
                    }

                    // 完全に idle へ戻す。drain 待ちを解放。
                    state.IsProcessing = false;
                    state.IdleSignal.TrySetResult(true);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            lock (state.Gate)
            {
                state.IsProcessing = false;
                state.IdleSignal.TrySetCanceled(stoppingToken);
            }
            throw;
        }
    }

    /// <summary>投影を更新する。失敗はログに残し、次に追いつきの対象にする時刻を決めて終える。</summary>
    private async Task TryUpdateProjectionAsync(Guid executionId, CancellationToken stoppingToken)
    {
        try
        {
            await UpdateProjectionAsync(executionId, stoppingToken).ConfigureAwait(false);
            _failures.TryRemove(executionId, out _);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ExecutionOwnershipLostException)
        {
            // 所有を失った Worker の投影は、やり直しても書けない。Engine と所有の後始末は、その実行の処理枠に任せる。
            _failures.TryRemove(executionId, out _);
            _logger.ProjectionSkippedOwnershipLost(executionId);
        }
#pragma warning disable CA1031 // 1 件の失敗でキュー全体を止めない。ログに残し、追いつきに任せる
        catch (Exception exception)
        {
            var failure = _failures.AddOrUpdate(
                executionId,
                _ => NextFailure(previousCount: 0),
                (_, previous) => NextFailure(previous.ConsecutiveCount));
            _logger.ProjectionUpdateFailed(exception, executionId, failure.ConsecutiveCount, failure.RetryAfterUtc);
        }
#pragma warning restore CA1031
    }

    /// <summary>失敗の回数を 1 増やし、次の試行の時刻を決める（30 秒から倍々で、最長 10 分）。</summary>
    private static ProjectionFailure NextFailure(int previousCount)
    {
        var delaySeconds = Math.Min(
            MaxFailureDelay.TotalSeconds,
            InitialFailureDelay.TotalSeconds * Math.Pow(2, previousCount));
        return new ProjectionFailure(previousCount + 1, DateTime.UtcNow.AddSeconds(delaySeconds));
    }

    /// <summary>
    /// 最終 enqueue 時刻に基づくデバウンス待機を行う。
    /// </summary>
    private async Task DelayForDebounceAsync(ExecutionQueueState state, CancellationToken ct)
    {
        if (_debounceMs <= 0)
            return;

        DateTime dueAtUtc;
        lock (state.Gate)
        {
            dueAtUtc = state.LastEnqueuedAtUtc.AddMilliseconds(_debounceMs);
        }

        var delay = dueAtUtc - DateTime.UtcNow;
        if (delay > TimeSpan.Zero)
            await Task.Delay(delay, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Engine の現在の状態か、保存済みの Checkpoint から、投影の更新を実行する。
    /// </summary>
    private async Task UpdateProjectionAsync(Guid executionId, CancellationToken ct)
    {
        // BackgroundService は singleton なので、毎回 scope を切って scoped service を解決する。
        using var scope = _scopeFactory.CreateScope();
        var services = scope.ServiceProvider;
        var platformDataAccess = services.GetRequiredService<IPlatformDataAccess>();
        var tenantContextAccessor = services.GetRequiredService<ITenantContextAccessor>();
        var executionService = services.GetRequiredService<IExecutionService>();

        var tenantLookup = await platformDataAccess
            .FindExecutionTenantAsync(executionId, ct)
            .ConfigureAwait(false);
        if (tenantLookup is null)
        {
            _logger.ExecutionTenantNotFound(executionId);
            return;
        }

        var tenantState = new TenantContextState(
            tenantLookup.TenantId,
            tenantLookup.TenantKey,
            PrincipalId: null,
            tenantLookup.Lifecycle);

        await TenantExecutionScope
            .RunAsync(
                tenantContextAccessor,
                tenantState,
                () => executionService.UpdateProjectionAsync(executionId, ct))
            .ConfigureAwait(false);
    }
}
