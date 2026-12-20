namespace Statevia.Service.Api.Services;

/// <summary>
/// グラフが保存済みの Checkpoint より遅れている実行を定期に見つけて、投影キューに積む追いつき。
/// </summary>
/// <remarks>
/// <para>待機の保存の後、投影の前にプロセスが止まった実行や、投影の書き込みに失敗した実行を拾う。投影の再試行の仕組みはこれだけにする。</para>
/// <para>投影キューを持つすべてのプロセス（Service API と Worker）で動く。複数のプロセスが同じ実行を積んでも、
/// グラフを書く条件（世代と保存の連番）で、書くのは 1 回になる。</para>
/// <para>対象は、終端でなく、持ち主の Worker がいない実行だけ（<see cref="IExecutionGraphProjectionRepository.ListLaggingExecutionIdsAsync"/>）。</para>
/// </remarks>
/// <param name="scopeFactory">スコープ付きのサービスを解決するためのファクトリ。</param>
/// <param name="queue">積む先の投影キュー。</param>
/// <param name="logger">ロガー。</param>
internal sealed class ExecutionProjectionCatchUpHostedService(
    IServiceScopeFactory scopeFactory,
    ExecutionProjectionUpdateQueueService queue,
    ILogger<ExecutionProjectionCatchUpHostedService> logger) : BackgroundService
{
    /// <summary>追いつきの周期。表示の遅れは 1 分ほどまで許すので、DB を頻繁に見に行かない。</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    /// <summary>Checkpoint の更新からこの時間がたった実行だけを対象にする。保存の直後に積んだ投影の完了を待つため。</summary>
    private static readonly TimeSpan MinimumLag = TimeSpan.FromSeconds(10);

    /// <summary>1 回に積む件数の上限。投影キューは 1 件ずつ処理するので、途中の進みの投影を長く待たせない。</summary>
    private const int BatchLimit = 100;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await EnqueueLaggingAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // 一時的な DB の失敗で追いつきを止めない。ログに残し、次の周期でやり直す
            catch (Exception exception)
            {
                logger.CatchUpIterationFailed(exception);
            }
#pragma warning restore CA1031
        }
    }

    /// <summary>遅れている実行を 1 回分だけ見つけて、投影キューに積む。</summary>
    /// <param name="ct">キャンセル。</param>
    /// <returns>積んだ件数。</returns>
    internal async Task<int> EnqueueLaggingAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<ICoreTransactionExecutor>();
        var graphs = scope.ServiceProvider.GetRequiredService<IExecutionGraphProjectionRepository>();

        var nowUtc = DateTime.UtcNow;
        var query = new LaggingProjectionQuery(
            nowUtc - MinimumLag,
            queue.GetDeferredExecutionIds(nowUtc),
            BatchLimit);
        var executionIds = await executor
            .ExecuteReadOnlyAsync((uow, innerCt) => graphs.ListLaggingExecutionIdsAsync(uow, query, innerCt), ct)
            .ConfigureAwait(false);

        foreach (var executionId in executionIds)
            await queue.EnqueueAsync(executionId, ct).ConfigureAwait(false);

        if (executionIds.Count > 0)
            logger.LaggingProjectionsEnqueued(executionIds.Count);
        return executionIds.Count;
    }
}
