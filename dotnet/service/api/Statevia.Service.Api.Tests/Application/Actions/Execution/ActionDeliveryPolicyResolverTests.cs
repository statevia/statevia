using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Execution;
using Statevia.Service.Api.Application.Actions.Catalog;
using Statevia.Service.Api.Application.Actions.Execution;
using Statevia.Service.Api.Application.Actions.Visibility;

namespace Statevia.Service.Api.Tests.Application.Actions.Execution;

/// <summary><see cref="ActionDeliveryPolicyResolver"/> の単体テスト。</summary>
public sealed class ActionDeliveryPolicyResolverTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-4000-8000-000000000002");

    /// <summary>作者の宣言を返し、宣言が無ければ標準の redeliver にする。</summary>
    [Theory]
    [InlineData(ActionDeliveryPolicy.NoRedeliver, ActionDeliveryPolicy.NoRedeliver)]
    [InlineData(ActionDeliveryPolicy.Redeliver, ActionDeliveryPolicy.Redeliver)]
    [InlineData(null, ActionDeliveryPolicy.Redeliver)]
    public void Resolve_ReturnsDeclaredPolicyOrRedeliver(ActionDeliveryPolicy? declared, ActionDeliveryPolicy expected)
    {
        // Arrange
        var catalog = new InMemoryActionCatalog();
        Register(catalog, "1.0.0", declared);
        var sut = new ActionDeliveryPolicyResolver(catalog, new DefaultActionVisibilityResolver());

        // Act
        var policy = sut.Resolve(TenantId, DefinitionBoundTo("1.0.0"), "Charge");

        // Assert
        Assert.Equal(expected, policy);
    }

    /// <summary>定義が固定した版の宣言を使い、同じ Module の別の版の宣言は使わない。</summary>
    [Theory]
    [InlineData("1.0.0", ActionDeliveryPolicy.NoRedeliver)]
    [InlineData("2.0.0", ActionDeliveryPolicy.Redeliver)]
    public void Resolve_UsesPinnedModuleVersion(string version, ActionDeliveryPolicy expected)
    {
        // Arrange
        var catalog = new InMemoryActionCatalog();
        Register(catalog, "1.0.0", ActionDeliveryPolicy.NoRedeliver);
        Register(catalog, "2.0.0", ActionDeliveryPolicy.Redeliver);
        var sut = new ActionDeliveryPolicyResolver(catalog, new DefaultActionVisibilityResolver());

        // Act
        var policy = sut.Resolve(TenantId, DefinitionBoundTo(version), "Charge");

        // Assert
        Assert.Equal(expected, policy);
    }

    /// <summary>固定した版が Catalog に無いか、State に割り当てが無ければ、どちらのポリシーにも倒さず例外にする。例外は恒久の失敗に分類しない。</summary>
    [Theory]
    [InlineData("9.9.9", "Charge")]
    [InlineData("1.0.0", "Unknown")]
    public void Resolve_WhenRegistrationMissing_ThrowsTransientFailure(string version, string stateName)
    {
        // Arrange
        var catalog = new InMemoryActionCatalog();
        Register(catalog, "1.0.0", ActionDeliveryPolicy.NoRedeliver);
        var sut = new ActionDeliveryPolicyResolver(catalog, new DefaultActionVisibilityResolver());

        // Act
        var exception = Assert.Throws<ActionDeliveryPolicyUnavailableException>(
            () => sut.Resolve(TenantId, DefinitionBoundTo(version), stateName));

        // Assert
        Assert.Equal(stateName, exception.StateName);
        Assert.False(Statevia.Core.Application.Services.WorkItemFailureClassifier.IsPermanent(exception));
    }

    /// <summary>別のテナントに限った Module の宣言は使わず、確かめられない扱いにする。</summary>
    [Fact]
    public void Resolve_WhenModuleBelongsToAnotherTenant_Throws()
    {
        // Arrange
        var catalog = new InMemoryActionCatalog();
        Register(catalog, "1.0.0", ActionDeliveryPolicy.Redeliver, ownerTenantId: "00000000-0000-4000-8000-000000000003");
        var sut = new ActionDeliveryPolicyResolver(catalog, new DefaultActionVisibilityResolver());

        // Act
        void Act() => sut.Resolve(TenantId, DefinitionBoundTo("1.0.0"), "Charge");

        // Assert
        Assert.Throws<ActionDeliveryPolicyUnavailableException>(Act);
    }

    private static void Register(
        InMemoryActionCatalog catalog,
        string version,
        ActionDeliveryPolicy? declared,
        string? ownerTenantId = null) =>
        catalog.Register(
            new ActionDescriptor
            {
                ActionId = "test.module.charge",
                ModuleId = "test.module",
                Version = version,
                TrustLevel = ActionTrustLevel.Trusted,
                Source = ActionSourceKind.Filesystem,
                Visibility = ownerTenantId is null ? ActionVisibility.Builtin : ActionVisibility.Tenant,
                OwnerTenantId = ownerTenantId,
            },
            new ActionCatalogEntry(InProcessFactory: _ => new DefaultStateExecutor((_, _, _) => Task.FromResult<object?>(null)))
            {
                ExecutionContract = declared is { } policy ? new ActionExecutionContract(policy) : null,
            });

    private static CompiledWorkflowDefinition DefinitionBoundTo(string version) => new()
    {
        Name = "def",
        Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>(),
        ForkTable = new Dictionary<string, IReadOnlyList<string>>(),
        JoinTable = new Dictionary<string, IReadOnlyList<string>>(),
        WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(),
        InitialState = "Charge",
        StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>()),
        StateActionBindings = new Dictionary<string, StateActionBinding>
        {
            ["Charge"] = new("test.module.charge", version, "test.module", "charge"),
        },
    };
}
