using Microsoft.Extensions.Logging;

namespace Statevia.Core.Application.Services;

/// <summary>
/// 所有を失って止まった実行を、保存済みのステップから続ける。
/// </summary>
/// <remarks>
/// <see cref="ExecutionService"/> から委譲される。Engine に載せるところまでを行う。続きの記録はステップごとの保存が、
/// 待機や終端に着いた後の始末は Worker のセッション（<see cref="ExecutionOwnershipService"/>）が行う。
/// </remarks>
/// <param name="executions">executions 永続化。</param>
/// <param name="authorization">横断認可。</param>
/// <param name="tenantContext">テナント文脈。</param>
/// <param name="executor">トランザクション実行。</param>
/// <param name="engineSession">Engine への復元。</param>
/// <param name="logger">構造化ログ。</param>
internal sealed class ExecutionRecoveryService(
    IExecutionRepository executions,
    ExecutionAuthorizationGuard authorization,
    ITenantContextAccessor tenantContext,
    ICoreTransactionExecutor executor,
    ExecutionEngineSession engineSession,
    ILogger<ExecutionRecoveryService> logger)
{
    /// <summary>
    /// 保存済みの Checkpoint から Engine に載せて続ける（待機は消費しない）。
    /// </summary>
    /// <remarks>終端の実行と、保存済みのステップが無い実行では何もしない。後者はまだ始まっていないので、開始の work item が始める。</remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="requestContext">HTTP / Worker 文脈。</param>
    /// <param name="ct">キャンセル。</param>
    /// <exception cref="NotFoundException">実行が見つからないとき。</exception>
    /// <returns>復旧が終わると完了するタスク。</returns>
    public async Task RecoverExecutionAsync(
        Guid executionId,
        CommandRequestContext requestContext,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requestContext);
        await authorization.EnsureExecutionsWriteAsync(ct).ConfigureAwait(false);

        var tenantId = tenantContext.GetRequiredTenantId();
        var execution = await executor.ExecuteReadOnlyAsync(
            (uow, innerCt) => executions.GetByIdAsync(uow, tenantId, executionId, innerCt),
            ct).ConfigureAwait(false);
        if (execution is null)
            throw new NotFoundException(ExecutionValidationMessages.ExecutionNotFound);

        await authorization.EnsureExecutionMutationWriteAsync(execution, ct).ConfigureAwait(false);
        await authorization.EnsureCanMutateOnExecutionProjectAsync(tenantId, execution.DefinitionId, ct)
            .ConfigureAwait(false);

        if (ExecutionProjectionStatuses.IsTerminal(execution.Status))
            return;

        if (!await engineSession.HasSavedStepAsync(executionId, ct).ConfigureAwait(false))
        {
            logger.RecoverySkippedBeforeFirstStep(executionId, tenantId);
            return;
        }

        await engineSession.EnsureEngineRuntimeLoadedForMutationAsync(executionId, execution, ct).ConfigureAwait(false);
    }
}
