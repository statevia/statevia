using Microsoft.Extensions.Logging;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Application.Services;

/// <summary>
/// Engine Fork 展開イベントを <see cref="IForkChildExecutionCoordinator"/> に接続する。
/// </summary>
/// <remarks>
/// <para>成功時は親を checkpoint 保存のうえ Unload し、Join 待ち中はメモリに常駐させない。</para>
/// <para>展開が上限まで失敗したときは、展開の処理が親を Failed にしてある。checkpoint を保存すると、Engine に残る Running の断面を投影へ書き、
/// Failed を上書きして親を取り残すので、保存せずに所有を解放して Unload する。</para>
/// </remarks>
public sealed class ForkExpansionHostHandler(
    ICoreTransactionExecutor executor,
    IExecutionRepository executions,
    IDefinitionRepository definitions,
    IDefinitionCompilerService compiler,
    IForkChildExecutionCoordinator coordinator,
    IExecutionService executionService,
    ILogger<ForkExpansionHostHandler> logger) : IForkExpansionHostHandler
{
    /// <inheritdoc />
    public async Task HandleAsync(ForkExpansionEvent evt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (!Guid.TryParse(evt.ExecutionId, out var parentExecutionId))
        {
            logger.ForkExpansionSkippedInvalidExecutionId(evt.ExecutionId);
            return;
        }

        var parent = await executor.ExecuteReadOnlyAsync(
                (uow, innerCt) => executions.GetByExecutionIdAsync(uow, parentExecutionId, innerCt),
                ct)
            .ConfigureAwait(false);
        if (parent is null)
        {
            logger.ForkExpansionSkippedParentNotFound(parentExecutionId);
            return;
        }

        if (string.IsNullOrWhiteSpace(parent.SecuritySnapshotJson))
            throw new InvalidOperationException(
                $"Parent execution {parentExecutionId:D} has no security snapshot to inherit.");

        var versionRow = await executor.ExecuteReadOnlyAsync(
                (uow, innerCt) => definitions.GetVersionForExecutionByIdAsync(
                    uow,
                    parent.TenantId,
                    parent.DefinitionVersionId,
                    innerCt),
                ct)
            .ConfigureAwait(false);
        if (versionRow is null)
            throw new InvalidOperationException(
                $"Definition version {parent.DefinitionVersionId:D} not found for parent {parentExecutionId:D}.");

        var compiled = compiler.RestoreFromStoredVersion(versionRow.SourceYaml, versionRow.CompiledJson);
        var branches = evt.Branches
            .Select(b => new ForkBranchExpansion(b.BranchState, b.MappedInput))
            .ToList();

        var request = new ForkExpansionRequest(
            ParentExecutionId: parentExecutionId,
            TenantId: parent.TenantId,
            DefinitionId: parent.DefinitionId,
            DefinitionVersionId: parent.DefinitionVersionId,
            DefinitionVersion: versionRow.Version,
            DefinitionDisplayId: parent.DefinitionId.ToString("D"),
            SecuritySnapshotJson: parent.SecuritySnapshotJson,
            CompiledDefinition: compiled,
            ForkNodeId: evt.SourceNodeId,
            Branches: branches,
            WorkflowInput: evt.WorkflowInput,
            ParentContext: evt.ParentContext);

        var result = await coordinator.ExpandForkAsync(request, ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            logger.ForkExpansionFailedParentMarkedFailed(parentExecutionId, evt.SourceNodeId, parent.TenantId);
            try
            {
                await executionService.EndOwnedSessionAsync(parentExecutionId, ct).ConfigureAwait(false);
            }
            finally
            {
                // 所有の解放に失敗しても Engine に Running の断面を残さない（後の投影の更新が Failed を上書きする）。
                await executionService.AbandonLocalOwnedSessionAsync(parentExecutionId).ConfigureAwait(false);
            }

            return;
        }

        // Join 待ちの間、親を Engine に常駐させない。
        await executionService
            .PersistCheckpointAndUnloadByEngineIdAsync(evt.ExecutionId, evt.SourceNodeId, ct)
            .ConfigureAwait(false);
    }
}
