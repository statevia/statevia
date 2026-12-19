using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Statevia.Core.Application.Configuration;
using Statevia.Core.Application.Infrastructure;
using Statevia.Service.Api.Hosting;
using System.Data;
using System.Data.Common;
using System.Runtime.ExceptionServices;

namespace Statevia.Service.Api.Persistence;

/// <summary>
/// <see cref="IExecutionMutationPersistence"/> の実装。
/// </summary>
internal sealed class ExecutionMutationPersistence : IExecutionMutationPersistence
{
    private readonly record struct SerializablePersistenceRetryProgress(
        int Attempt,
        int MaxAttempts,
        int TotalBackoffMs);

    /// <summary>
    /// 配送を <c>FAILED</c> にする補助の更新の上限。5 秒。
    /// </summary>
    /// <remarks>
    /// 取り消しで記録を終えるときは呼び出し元のトークンが発火済みなので、それを使うと補助の更新が必ず失敗し、配送が <c>RECEIVED</c> のまま残る。
    /// 1 件の UPDATE なので、DB が応答していれば 5 秒で足りる。取り消しの経路のロールバックも同じ上限で待つ。
    /// </remarks>
    private static readonly TimeSpan DeliveryFailureMarkTimeout = TimeSpan.FromSeconds(5);

    private readonly ICoreUnitOfWorkFactory _unitOfWorkFactory;
    private readonly IEventDeliveryDedupRepository _eventDeliveryDedup;
    private readonly IOptions<EventDeliveryRetryOptions> _eventDeliveryRetryOptions;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<ExecutionMutationPersistence> _logger;

    /// <summary>
    /// 新しいインスタンスを初期化する。
    /// </summary>
    /// <param name="unitOfWorkFactory">ユニットオブワークのファクトリ。</param>
    /// <param name="eventDeliveryDedup">イベント配送の冪等の記録のリポジトリ。</param>
    /// <param name="eventDeliveryRetryOptions">イベント配送の再試行の設定。</param>
    /// <param name="httpContextAccessor">相関 ID を読むための HTTP 文脈のアクセサー。</param>
    /// <param name="logger">ロガー。</param>
    public ExecutionMutationPersistence(
        ICoreUnitOfWorkFactory unitOfWorkFactory,
        IEventDeliveryDedupRepository eventDeliveryDedup,
        IOptions<EventDeliveryRetryOptions> eventDeliveryRetryOptions,
        IHttpContextAccessor httpContextAccessor,
        ILogger<ExecutionMutationPersistence> logger)
    {
        _unitOfWorkFactory = unitOfWorkFactory;
        _eventDeliveryDedup = eventDeliveryDedup;
        _eventDeliveryRetryOptions = eventDeliveryRetryOptions;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task ExecuteSerializableWithRetryAsync(
        Guid tenantId,
        Guid executionId,
        Guid clientEventId,
        Func<ICoreUnitOfWork, CancellationToken, Task> applyAsync,
        CancellationToken cancellationToken = default)
    {
        var retryOptions = _eventDeliveryRetryOptions.Value;
        var maxAttempts = Math.Max(1, retryOptions.SerializablePersistenceMaxAttempts);
        var totalBackoffMs = 0;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ICoreUnitOfWork createdUnitOfWork;
            try
            {
                createdUnitOfWork = await _unitOfWorkFactory.CreateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (EventDeliveryRetryPolicy.IsNonRetryableTimeoutOrCancellation(ex))
            {
                // 試行を始める前に取り消されたときも、配送を RECEIVED のまま残さない。
                await TryMarkEventDeliveryFailedAsync(tenantId, executionId, clientEventId).ConfigureAwait(false);
                throw;
            }

            await using var uow = createdUnitOfWork;

            async Task PersistFailureAsync(Exception failure)
            {
                await TryRollbackSerializableTransactionAsync(uow).ConfigureAwait(false);
                totalBackoffMs = await ApplySerializablePersistenceFailureAsync(
                    failure,
                    tenantId,
                    executionId,
                    clientEventId,
                    new SerializablePersistenceRetryProgress(attempt, maxAttempts, totalBackoffMs),
                    retryOptions,
                    cancellationToken).ConfigureAwait(false);
            }

            try
            {
                // トランザクションの開始も try の中に置き、取り消しなら配送を FAILED にする。
                await uow.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
                await applyAsync(uow, cancellationToken).ConfigureAwait(false);
                await uow.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (EventDeliveryRetryPolicy.IsNonRetryableTimeoutOrCancellation(ex))
            {
                await TryRollbackSerializableTransactionAsync(uow).ConfigureAwait(false);
                await TryMarkEventDeliveryFailedAsync(tenantId, executionId, clientEventId)
                    .ConfigureAwait(false);
                throw;
            }
            catch (DbUpdateException ex)
            {
                await PersistFailureAsync(ex).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                await PersistFailureAsync(ex).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                await PersistFailureAsync(ex).ConfigureAwait(false);
            }
            catch (DbException ex) when (EventDeliveryRetryPolicy.IsPostgresSerializableOrDeadlockConflict(ex))
            {
                // コミットと読み取りの直列化失敗は DbUpdateException に包まれず、プロバイダの例外のまま届く。
                await PersistFailureAsync(ex).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException("Serializable persistence retry loop ended unexpectedly.");
    }

    /// <summary>直列化のトランザクションをロールバックする。失敗は握り、配送を FAILED にする後続の処理へ進める。</summary>
    /// <remarks>
    /// 呼び出し元のトークンではなく <see cref="DeliveryFailureMarkTimeout"/> の上限で待つ。呼び出し元のトークンは発火済みのことがあり、
    /// それを使うとロールバックが取り消しの例外で抜けて、配送を <c>FAILED</c> にできない。DB が応答しないときも、ホストの停止の猶予を使い切らない。
    /// </remarks>
    private static async Task TryRollbackSerializableTransactionAsync(ICoreUnitOfWork uow)
    {
        try
        {
            using var timeout = new CancellationTokenSource(DeliveryFailureMarkTimeout);
            await uow.RollbackAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (DbException)
        {
            // 破損済みトランザクションのロールバックで起きうる競合は無視する。
        }
        catch (InvalidOperationException)
        {
            // 接続切断後など、既に破棄されたトランザクションのロールバック失敗は無視する。
        }
        catch (OperationCanceledException)
        {
            // 上限で打ち切ったロールバックは、接続の破棄でサーバー側が戻す。呼び出し元の例外を優先する。
        }
    }

    private async Task<int> ApplySerializablePersistenceFailureAsync(
        Exception ex,
        Guid tenantId,
        Guid executionId,
        Guid clientEventId,
        SerializablePersistenceRetryProgress retryProgress,
        EventDeliveryRetryOptions retryOptions,
        CancellationToken cancellationToken)
    {
        var conflict = EventDeliveryRetryPolicy.IsPostgresSerializableOrDeadlockConflict(ex);
        if (conflict && retryProgress.Attempt < retryProgress.MaxAttempts)
        {
            var failureIndex = retryProgress.Attempt - 1;
            var delayMs = EventDeliveryRetryPolicy.ComputeBackoffDelayMs(failureIndex, retryOptions, Random.Shared);
            if (retryOptions.MaxTotalBackoffMs > 0)
            {
                var remainingBudgetMs = retryOptions.MaxTotalBackoffMs - retryProgress.TotalBackoffMs;
                if (remainingBudgetMs <= 0)
                {
                    LogSerializablePersistRetry(
                        tenantId,
                        executionId,
                        clientEventId,
                        retryProgress.Attempt,
                        retryProgress.MaxAttempts,
                        delayMs: 0,
                        ex.Message);
                    await TryMarkEventDeliveryFailedAsync(tenantId, executionId, clientEventId)
                        .ConfigureAwait(false);
                    throw new InvalidOperationException(
                        "Serializable persistence retry stopped: total backoff budget exhausted.",
                        ex);
                }

                delayMs = Math.Min(delayMs, remainingBudgetMs);
            }

            var newTotalBackoffMs = retryProgress.TotalBackoffMs + delayMs;
            LogSerializablePersistRetry(
                tenantId,
                executionId,
                clientEventId,
                retryProgress.Attempt,
                retryProgress.MaxAttempts,
                delayMs,
                ex.Message);
            if (delayMs > 0)
            {
                try
                {
                    await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 再試行の待ちで取り消されたときも、配送を RECEIVED のまま残さない。
                    await TryMarkEventDeliveryFailedAsync(tenantId, executionId, clientEventId).ConfigureAwait(false);
                    throw;
                }
            }

            return newTotalBackoffMs;
        }

        if (conflict)
        {
            LogSerializablePersistRetry(
                tenantId,
                executionId,
                clientEventId,
                retryProgress.Attempt,
                retryProgress.MaxAttempts,
                delayMs: 0,
                ex.Message);
        }

        await TryMarkEventDeliveryFailedAsync(tenantId, executionId, clientEventId)
            .ConfigureAwait(false);
        ExceptionDispatchInfo.Capture(ex).Throw();
        return 0;
    }

    private void LogSerializablePersistRetry(
        Guid tenantId,
        Guid executionId,
        Guid clientEventId,
        int attempt,
        int maxAttempts,
        int delayMs,
        string failureMessage)
    {
        _logger.SerializablePersistRetry(new SerializablePersistRetryDetails
        {
            TraceId = GetTraceIdOrEmpty(),
            ExecutionId = executionId,
            TenantId = tenantId,
            ClientEventId = clientEventId,
            Attempt = attempt,
            MaxAttempts = maxAttempts,
            DelayMs = delayMs,
            FailureMessage = failureMessage,
        });
    }

    private string GetTraceIdOrEmpty()
    {
        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext?.Items.TryGetValue(RequestLogContext.TraceIdItemKey, out var traceId) == true
            && traceId is string traceIdString
            && !string.IsNullOrEmpty(traceIdString))
        {
            return traceIdString;
        }

        return string.Empty;
    }

    /// <summary>配送の記録を <c>FAILED</c> にする。呼び出し元のトークンではなく <see cref="DeliveryFailureMarkTimeout"/> の上限で書き、失敗は握る。</summary>
    private async Task TryMarkEventDeliveryFailedAsync(
        Guid tenantId,
        Guid executionId,
        Guid clientEventId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(DeliveryFailureMarkTimeout);
            var cancellationToken = timeout.Token;
            await using var uow = await _unitOfWorkFactory.CreateAsync(cancellationToken).ConfigureAwait(false);
            var nowUtc = DateTime.UtcNow;
            await _eventDeliveryDedup.TryUpdateStatusAsync(
                uow,
                tenantId,
                executionId,
                clientEventId,
                new EventDeliveryDedupStatusUpdate(
                    EventDeliveryDedupStatuses.Failed,
                    nowUtc,
                    AppliedAt: null,
                    ErrorCode: "persist_failed"),
                cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Do not catch general exception types — 補助更新の失敗は本例外に影響させない
        catch
        {
            // 意図的に飲み込む
        }
#pragma warning restore CA1031
    }
}
