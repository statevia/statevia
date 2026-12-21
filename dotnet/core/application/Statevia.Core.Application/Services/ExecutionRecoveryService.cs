using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Application.Services;

/// <summary>
/// 所有喪失後の hydrate 再開（Wait 非消費）。
/// </summary>
/// <remarks>
/// <para><see cref="ExecutionService"/> Facade から委譲される。Recover は Engine を hydrate し、実行の状態と待機を記録して、投影を積む。</para>
/// <para>durable Wait のみ残る場合は Persist+Unload して Worker Await を解放する。</para>
/// </remarks>
/// <param name="engine">実行エンジン。</param>
/// <param name="executions">executions 永続化。</param>
/// <param name="authorization">横断認可。</param>
/// <param name="tenantContext">テナント文脈。</param>
/// <param name="executor">トランザクション実行。</param>
/// <param name="engineSession">Engine Load / hydrate。</param>
/// <param name="waitEvents">Wait quiesce 待機。</param>
/// <param name="projection">投影オーケストレータ。</param>
/// <param name="checkpoints">checkpoint の Persist+Unload。</param>
/// <param name="progressRecorder">載せた後の実行の記録。</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
internal sealed class ExecutionRecoveryService(
    IExecutionEngine engine,
    IExecutionRepository executions,
    ExecutionAuthorizationGuard authorization,
    ITenantContextAccessor tenantContext,
    ICoreTransactionExecutor executor,
    ExecutionEngineSession engineSession,
    ExecutionWaitEventService waitEvents,
    ExecutionProjectionOrchestrator projection,
    ExecutionCheckpointService checkpoints,
    ExecutionProgressRecorder progressRecorder)
{
    /// <summary>
    /// 所有喪失後に checkpoint から Engine を hydrate し、実行の記録を今の断面に合わせる（Wait は消費しない）。
    /// </summary>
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

        if (ExecutionLifecycleCommandService.IsTerminalExecutionProjectionStatus(execution.Status))
            return;

        // Engine を動かす前に控える。動かした後だと、待機の保存で所有を手放した後の値（null）になり得る。
        var graphSource = projection.GetGraphSourceOrNull(executionId);

        // Worker が BeginOwnedSession 済み前提。hydrate 後、完了フロンティア／PendingWaits から継続する。
        await engineSession.EnsureEngineRuntimeLoadedForMutationAsync(executionId, execution, ct).ConfigureAwait(false);

        var engineId = executionId.ToString();
        // ImportCheckpoint が起動した継続（Wait 復元または完了フロンティア遷移）が落ち着くのを待つ。
        await waitEvents.WaitForEngineQuiescedAfterWaitAsync(engineId, ct).ConfigureAwait(false);

        // 断面を取ってからコミットするまでに、待機の保存に追い越されないようにする。
        using (await ExecutionCheckpointService.EnterSaveGateAsync(executionId, ct).ConfigureAwait(false))
        {
            var result = await executor.ExecuteReadCommittedAsync(
                (uow, innerCt) => progressRecorder.RecordFromEngineAsync(
                    uow,
                    executionId,
                    graphSource,
                    resolvedWaitNodeId: null,
                    innerCt),
                ct).ConfigureAwait(false);
            if (result is ExecutionProgressResult.NotLoaded)
            {
                throw new InvalidOperationException(
                    $"Cannot record execution '{executionId}' after recovery: the engine is no longer loaded.");
            }
        }

        await projection.EnqueueAsync(executionId, ct).ConfigureAwait(false);

        // Wait 復元のみで継続が無い場合、ここで Unload しないと Worker Await が解放されない。
        var restored = engine.ExportCheckpoint(engineId);
        if (restored is { PendingWaits.Count: > 0 }
            && !ExecutionOwnershipService.HasRunningNonWaitNodes(engine.ExportExecutionGraph(engineId)))
        {
            await checkpoints.PersistCheckpointAndUnloadByEngineIdAsync(engineId, restored.PendingWaits[0].NodeId, ct)
                .ConfigureAwait(false);
        }
    }
}
