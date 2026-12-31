using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Actions.Abstractions.Visibility;
using Statevia.Core.Engine.Abstractions;
using Statevia.Service.Api.Application.Actions.Catalog;

namespace Statevia.Service.Api.Application.Actions.Execution;

/// <summary>Action Catalog の宣言（<see cref="ActionExecutionContract"/>）から配送ポリシーを引く。</summary>
/// <remarks>版を固定した Module の Action は、その版の宣言だけを見る。ほかの版の宣言では代用しない。</remarks>
/// <param name="catalog">Action Catalog。</param>
/// <param name="visibility">Action のテナント可視性。呼び出しのとき（<see cref="DispatchingActionExecutor"/>）と同じ判定を使う。</param>
internal sealed class ActionDeliveryPolicyResolver(IActionCatalog catalog, IActionVisibilityResolver visibility) : IActionDeliveryPolicyResolver
{
    /// <inheritdoc />
    public ActionDeliveryPolicy Resolve(Guid tenantId, CompiledWorkflowDefinition definition, string stateName)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateName);

        if (!definition.StateActionBindings.TryGetValue(stateName, out var binding)
            || !catalog.TryGetBoundRegistration(binding, out var registration)
            || !visibility.CanUse(tenantId.ToString("D"), registration.Descriptor))
        {
            throw new ActionDeliveryPolicyUnavailableException(stateName);
        }

        return registration.Entry.ExecutionContract?.DeliveryPolicy ?? ActionDeliveryPolicy.Redeliver;
    }
}
