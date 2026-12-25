using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Execution;
using Statevia.Service.Api.Application.Actions.Builtins;
using Statevia.Service.Api.Application.Actions.Execution;

namespace Statevia.Service.Api.Application.Definition;

/// <summary>状態定義の action に応じて <see cref="IStateExecutor"/> を解決する（Engine は状態名のみ参照）。</summary>
/// <remarks>wait の State は Engine が待機のノードとして持つので、実行器を返さない（呼ばれもしない）。</remarks>
internal sealed class ActionExecutorFactory : IStateExecutorFactory
{
    private readonly WorkflowDefinition _definition;
    private readonly IReadOnlyDictionary<string, StateActionBinding> _stateActionBindings;
    private readonly IActionCatalog _catalog;
    private readonly IActionExecutor _actionExecutor;
    private readonly ITenantContextAccessor _tenantContext;
    private readonly IReadOnlyDictionary<string, ActionBindingReferences> _nodeBindings;

    /// <summary>
    /// 定義と Catalog から状態実行器ファクトリを構築する。
    /// </summary>
    /// <param name="definition">コンパイル対象のワークフロー定義。</param>
    /// <param name="stateActionBindings">状態別 Action バインディング（版ピン付き）。</param>
    /// <param name="catalog">Action Catalog。</param>
    /// <param name="serviceProvider">Platform 実行層とテナント文脈の解決用。</param>
    /// <param name="nodeBindings">Nodes 形式の状態名から参照マップ。States 形式では空。</param>
    public ActionExecutorFactory(
        WorkflowDefinition definition,
        IReadOnlyDictionary<string, StateActionBinding> stateActionBindings,
        IActionCatalog catalog,
        IServiceProvider serviceProvider,
        IReadOnlyDictionary<string, ActionBindingReferences>? nodeBindings = null)
    {
        _definition = definition;
        _stateActionBindings = stateActionBindings;
        _catalog = catalog;
        _actionExecutor = serviceProvider.GetRequiredService<IActionExecutor>();
        _tenantContext = serviceProvider.GetRequiredService<ITenantContextAccessor>();
        _nodeBindings = nodeBindings ?? new Dictionary<string, ActionBindingReferences>(StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public IStateExecutor? GetExecutor(string stateName)
    {
        if (!_definition.States.TryGetValue(stateName, out var state))
        {
            return null;
        }

        if (!_stateActionBindings.TryGetValue(stateName, out var binding))
        {
            return null;
        }

        if (!CatalogRegistrationExists(binding))
        {
            return null;
        }

        var tenantId = _tenantContext.TenantId?.ToString("D")
            ?? throw new InvalidOperationException("Tenant context is required for action execution.");

        _nodeBindings.TryGetValue(stateName, out var nodeBindings);
        return new StateActionExecutorAdapter(
            binding.LogicalActionId,
            binding.ResolvedModuleVersion,
            tenantId,
            _actionExecutor,
            nodeBindings);
    }

    private bool CatalogRegistrationExists(StateActionBinding binding)
    {
        if (binding.ResolvedModuleVersion is { Length: > 0 } version
            && binding.ModuleId is { Length: > 0 } moduleId
            && binding.ActionName is { Length: > 0 } actionName)
        {
            return _catalog.TryGetRegistration(moduleId, version, actionName, out _);
        }

        return _catalog.Exists(binding.LogicalActionId);
    }
}
