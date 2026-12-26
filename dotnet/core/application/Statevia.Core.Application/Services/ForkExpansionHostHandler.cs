using Microsoft.Extensions.Logging;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Application.Services;

/// <summary>
/// Engine Fork 展開イベントを <see cref="IForkChildExecutionCoordinator"/> に接続する。
/// </summary>
/// <remarks>
/// <para>成功時は親を checkpoint 保存のうえ Unload し、Join 待ち中はメモリに常駐させない。</para>
/// <para>展開が上限まで失敗したときは、展開の処理が親を Failed にしてある。checkpoint を保存すると、Engine に残る Running の断面を投影へ書き、
/// Failed を上書きして親を取り残すので、保存せずに Unload だけする。所有の解放は、Unload を見て終わる Worker のセッションが行う。</para>
/// </remarks>
/// <param name="executor">Core のトランザクション実行。</param>
/// <param name="executions">親 execution の読み取り。</param>
/// <param name="definitions">親が使う定義の版の読み取り。</param>
/// <param name="compiler">保存済みの版からのコンパイル済み定義の復元。</param>
/// <param name="coordinator">子 execution の作成と、上限まで失敗した親の後始末。</param>
/// <param name="executionService">展開に成功した親の checkpoint 保存と Unload。</param>
/// <param name="engine">展開に失敗した親の Unload。</param>
/// <param name="logger">構造化ログ。</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Major Code Smell",
    "S107:Methods should not have too many parameters",
    Justification = "DI による明示的コンストラクタ注入。")]
public sealed class ForkExpansionHostHandler(
    ICoreTransactionExecutor executor,
    IExecutionRepository executions,
    IDefinitionRepository definitions,
    IDefinitionCompilerService compiler,
    IForkChildExecutionCoordinator coordinator,
    IExecutionService executionService,
    IExecutionEngine engine,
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
            // 先に DB へ触れず、すぐ Unload する。Running の断面が残る間に投影の更新が動くと、Failed を上書きする。
            engine.AbortAndUnload(evt.ExecutionId);
            return;
        }

        // Join 待ちの間、親を Engine に常駐させない。
        await executionService
            .PersistCheckpointAndUnloadByEngineIdAsync(evt.ExecutionId, evt.SourceNodeId, ct)
            .ConfigureAwait(false);
    }
}
