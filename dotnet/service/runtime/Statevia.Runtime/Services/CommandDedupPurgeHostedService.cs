using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Statevia.Core.Application.Contracts.Persistence;

namespace Statevia.Runtime.Services;

/// <summary>保持時間を過ぎた冪等キーの記録（<c>command_dedup</c>）を、定期的に小分けで消す。</summary>
/// <remarks>
/// <para>
/// 1 回のトランザクションで消すのは <see cref="BatchLimit"/> 件まで。上限いっぱいなら残りがある可能性が高いため、
/// 待たずに次を消す。上限未満なら <see cref="IdlePollInterval"/> だけ待つ。
/// </para>
/// <para>
/// 複数のプロセスで同時に動いてもよい。排他は <see cref="ICommandDedupRepository.DeleteExpiredAsync"/> の
/// <c>FOR UPDATE SKIP LOCKED</c> で担保する。
/// </para>
/// <para>期限切れの記録は読み取りでも無効として扱うので、削除が遅れたり失敗したりしても、重複の判定は変わらない。</para>
/// </remarks>
/// <param name="scopeFactory">イテレーションごとの scope。</param>
/// <param name="logger">構造化ログ。</param>
public sealed class CommandDedupPurgeHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<CommandDedupPurgeHostedService> logger) : BackgroundService
{
    /// <summary>消すものが無くなってから、次に確かめるまでの間隔。保持時間（24 時間）に比べて十分短く、ログと問い合わせを増やさない長さにする。</summary>
    internal static readonly TimeSpan IdlePollInterval = TimeSpan.FromMinutes(5);

    /// <summary>1 回のトランザクションで消す件数の上限。ロックの保持を短くするため。</summary>
    internal const int BatchLimit = 1000;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var waitBeforeNextPoll = true;
            try
            {
                using var scope = scopeFactory.CreateScope();
                var executor = scope.ServiceProvider.GetRequiredService<ICoreTransactionExecutor>();
                var dedup = scope.ServiceProvider.GetRequiredService<ICommandDedupRepository>();
                var count = await executor.ExecuteReadCommittedAsync(
                    (uow, ct) => dedup.DeleteExpiredAsync(uow, DateTime.UtcNow, BatchLimit, ct),
                    stoppingToken).ConfigureAwait(false);
                if (count > 0)
                    logger.ExpiredCommandDedupPurged(count);
                waitBeforeNextPoll = count < BatchLimit;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031
            catch (Exception exception)
            {
                logger.PurgeIterationFailed(exception);
                waitBeforeNextPoll = true;
            }
#pragma warning restore CA1031
            if (waitBeforeNextPoll)
                await Task.Delay(IdlePollInterval, stoppingToken).ConfigureAwait(false);
        }
    }
}
