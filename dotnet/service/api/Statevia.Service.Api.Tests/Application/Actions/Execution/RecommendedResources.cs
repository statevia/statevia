using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Service.Api.Tests.Application.Actions.Execution;

/// <summary>作者の推奨リソースを宣言した Action の登録情報を、Backend のテスト用に作る。</summary>
internal static class RecommendedResources
{
    /// <summary>推奨リソースだけを変えた登録情報を作る。</summary>
    /// <param name="resources">作者の推奨値。宣言しないときは <see langword="null"/>。</param>
    /// <returns>Catalog から引いたときと同じ形の登録情報。</returns>
    public static ActionRegistration CreateRegistration(ActionResourceRecommendation? resources) =>
        new(
            new ActionDescriptor
            {
                ActionId = "test.module.action",
                ModuleId = "test.module",
                Version = "1.0.0",
                TrustLevel = ActionTrustLevel.Community,
                Source = ActionSourceKind.Filesystem,
                Visibility = ActionVisibility.Tenant,
                OwnerTenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
            },
            new ActionCatalogEntry(
                ExecutionContract: new ActionExecutionContract(ActionDeliveryPolicy.Redeliver, Resources: resources)));
}
