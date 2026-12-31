using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Engine.Definition;
using System.Diagnostics.CodeAnalysis;

namespace Statevia.Service.Api.Application.Actions.Catalog;

/// <summary>コンパイル済み定義の Action の割り当てから、Catalog の登録を引く。</summary>
internal static class ActionCatalogBindingExtensions
{
    /// <summary>割り当てた Action の登録を取る。版を固定した Module の Action は、その版だけを引く。</summary>
    /// <param name="catalog">Action Catalog。</param>
    /// <param name="binding">State の Action の割り当て。</param>
    /// <param name="registration">取得した登録情報。</param>
    /// <returns>見つかれば <see langword="true"/>。見つからなければ <see langword="false"/> で、<paramref name="registration"/> は <see langword="null"/>。</returns>
    public static bool TryGetBoundRegistration(
        this IActionCatalog catalog,
        StateActionBinding binding,
        [NotNullWhen(true)] out ActionRegistration? registration)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(binding);

        return binding is
        {
            ResolvedModuleVersion: { Length: > 0 } version,
            ModuleId: { Length: > 0 } moduleId,
            ActionName: { Length: > 0 } actionName,
        }
            ? catalog.TryGetRegistration(moduleId, version, actionName, out registration)
            : catalog.TryGetRegistration(binding.LogicalActionId, out registration);
    }
}
