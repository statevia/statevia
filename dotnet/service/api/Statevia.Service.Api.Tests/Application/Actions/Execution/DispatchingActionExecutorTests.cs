using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Core.Actions.Abstractions.Visibility;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Execution;
using Statevia.Service.Api.Application.Actions.Catalog;
using Statevia.Service.Api.Application.Actions.Execution;
using Statevia.Service.Api.Application.Actions.Visibility;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Application.Actions.Execution;

/// <summary><see cref="DispatchingActionExecutor"/> の単体テスト。</summary>
public sealed class DispatchingActionExecutorTests
{
    private sealed class EchoState : IState<object?, object?>
    {
        public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
            Task.FromResult(input);
    }

    /// <summary>常に指定 Mode を返す Policy スタブ。</summary>
    private sealed class FixedModePolicy(ActionExecutionMode mode) : IActionExecutionPolicy
    {
        public ActionExecutionMode Resolve(ActionExecutionContext context, ActionDescriptor descriptor) => mode;
    }

    /// <summary>Builtin action を DispatchingActionExecutor 経由で実行できる。</summary>
    [Fact]
    public async Task ExecuteAsync_BuiltinNoOp_Succeeds()
    {
        // Arrange
        var catalog = ActionExecutionTestSupport.CreateCatalogWithBuiltins();
        var provider = ActionExecutionTestSupport.CreateProvider(catalog);
        var sut = provider.GetRequiredService<IActionExecutor>();
        var ctx = new StateContext
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            Events = null!,
            Store = null!,
            ExecutionId = "exec-1",
            StateName = "A",
        };

        var request = new ActionExecutionRequest
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-1",
            StateName = "A",
            ActionId = "statevia.action.builtin.execution.noop",
            TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
        };

        // Act
        var result = await sut.ExecuteAsync(request, ctx, runtimeInput: null, CancellationToken.None);

        // Assert
        Assert.True(result.Success);
    }

    /// <summary>未登録 Action は UnknownAction を返す。</summary>
    [Fact]
    public async Task ExecuteAsync_UnknownAction_ReturnsFailure()
    {
        // Arrange
        var catalog = new InMemoryActionCatalog();
        var provider = ActionExecutionTestSupport.CreateProvider(catalog);
        var sut = provider.GetRequiredService<IActionExecutor>();
        var ctx = new StateContext
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            Events = null!,
            Store = null!,
            ExecutionId = "exec-1",
            StateName = "A",
        };
        var request = new ActionExecutionRequest
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-1",
            StateName = "A",
            ActionId = "missing.action",
            TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
        };

        // Act
        var result = await sut.ExecuteAsync(request, ctx, runtimeInput: null, CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("UnknownAction", result.ErrorCode);
    }

    /// <summary>他テナント Action は実行時に拒否する。</summary>
    [Fact]
    public async Task ExecuteAsync_OtherTenantAction_ReturnsNotVisible()
    {
        // Arrange
        var catalog = new InMemoryActionCatalog();
        catalog.Register(
            new ActionDescriptor
            {
                ActionId = "tenant.only.action",
                ModuleId = "test.module",
                Version = "1.0.0",
                Source = ActionSourceKind.Filesystem,
                Visibility = ActionVisibility.Tenant,
                OwnerTenantId = "22222222-2222-2222-2222-222222222222",
            },
            new ActionCatalogEntry(InProcessFactory: _ => DefaultStateExecutor.Create(new EchoState())));

        var provider = ActionExecutionTestSupport.CreateProvider(catalog);
        var sut = provider.GetRequiredService<IActionExecutor>();
        var ctx = new StateContext
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            Events = null!,
            Store = null!,
            ExecutionId = "exec-1",
            StateName = "A",
        };
        var request = new ActionExecutionRequest
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-1",
            StateName = "A",
            ActionId = "tenant.only.action",
            TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
        };

        // Act
        var result = await sut.ExecuteAsync(request, ctx, runtimeInput: 1, CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("ActionNotVisible", result.ErrorCode);
    }

    /// <summary>Policy が OutOfProcess を返す Action は Action Host 経由で実行する。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenPolicyRequiresOutOfProcess_UsesActionHost()
    {
        // Arrange
        var catalog = new InMemoryActionCatalog();
        catalog.Register(
            new ActionDescriptor
            {
                ActionId = "community.action",
                ModuleId = "test.module",
                Version = "1.0.0",
                TrustLevel = ActionTrustLevel.Community,
                Source = ActionSourceKind.Filesystem,
                Visibility = ActionVisibility.Tenant,
                OwnerTenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
            },
            new ActionCatalogEntry(InProcessFactory: _ => DefaultStateExecutor.Create(new EchoState())));

        var services = new ServiceCollection();
        services.AddSingleton(catalog);
        services.AddSingleton<IActionCatalog>(catalog);
        services.AddSingleton<IActionVisibilityResolver, DefaultActionVisibilityResolver>();
        services.AddSingleton<IActionExecutionPolicy, ConfigurableExecutionPolicy>();
        services.AddSingleton(Options.Create(new ExecutionPolicyOptions()));
        services.AddSingleton<IActionHostExecutionClient, ActionExecutionTestSupport.SuccessfulActionHostExecutionClient>();
        services.AddSingleton<IActionExecutionBackend, InProcessBackend>();
        services.AddSingleton<IActionExecutionBackend, OutOfProcessBackend>();
        services.AddSingleton<IActionExecutionBackendSelector, ActionExecutionBackendSelector>();
        services.AddSingleton<IHostEnvironment>(new ActionExecutionTestSupport.TestHostEnvironment
        {
            EnvironmentName = Environments.Production,
        });
        services.AddSingleton<IActionExecutor, DispatchingActionExecutor>();
        await using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IActionExecutor>();
        var ctx = new StateContext
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            Events = null!,
            Store = null!,
            ExecutionId = "exec-1",
            StateName = "A",
        };
        var request = new ActionExecutionRequest
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-1",
            StateName = "A",
            ActionId = "community.action",
            TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
            Input = System.Text.Json.JsonDocument.Parse("""{"ok":true}""").RootElement.Clone(),
        };

        // Act
        var result = await sut.ExecuteAsync(request, ctx, runtimeInput: null, CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.NotNull(result.Output);
    }

    /// <summary>テナントの下限が OutOfProcess や Container でも、組み込み Action は Action Host へ回らず実行できる。</summary>
    [Theory]
    [InlineData(ActionExecutionMode.OutOfProcess)]
    [InlineData(ActionExecutionMode.Container)]
    public async Task ExecuteAsync_WhenTenantFloorIsSet_RunsBuiltinInProcess(ActionExecutionMode minimumMode)
    {
        // Arrange
        var tenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D");
        var policyOptions = new ExecutionPolicyOptions
        {
            Tenants = { [tenantId] = new() { MinimumMode = minimumMode } },
        };
        var services = new ServiceCollection();
        services.AddSingleton(ActionExecutionTestSupport.CreateCatalogWithBuiltins());
        services.AddSingleton<IActionVisibilityResolver, DefaultActionVisibilityResolver>();
        services.AddSingleton<IExecutionPolicyProvider, TenantExecutionPolicyProvider>();
        services.AddSingleton<IActionExecutionPolicy, ConfigurableExecutionPolicy>();
        services.AddSingleton(Options.Create(policyOptions));
        services.AddSingleton<IActionHostExecutionClient, ActionExecutionTestSupport.UnconfiguredActionHostExecutionClient>();
        services.AddSingleton<IActionExecutionBackend, InProcessBackend>();
        services.AddSingleton<IActionExecutionBackend, OutOfProcessBackend>();
        services.AddSingleton<IActionExecutionBackendSelector, ActionExecutionBackendSelector>();
        services.AddSingleton<IHostEnvironment, ActionExecutionTestSupport.TestHostEnvironment>();
        services.AddSingleton<IActionExecutor, DispatchingActionExecutor>();
        await using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IActionExecutor>();
        var ctx = new StateContext
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            Events = null!,
            Store = null!,
            ExecutionId = "exec-1",
            StateName = "A",
        };
        var request = new ActionExecutionRequest
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-1",
            StateName = "A",
            ActionId = "statevia.action.builtin.execution.noop",
            TenantId = tenantId,
        };

        // Act
        var result = await sut.ExecuteAsync(request, ctx, runtimeInput: null, CancellationToken.None);

        // Assert
        Assert.True(result.Success);
    }

    /// <summary>Backend 未登録の Mode を Policy が返した場合は UnsupportedExecutionMode を返す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenNoBackendForResolvedMode_ReturnsUnsupported()
    {
        // Arrange
        var catalog = ActionExecutionTestSupport.CreateCatalogWithBuiltins();
        var services = new ServiceCollection();
        services.AddSingleton(catalog);
        services.AddSingleton(catalog);
        services.AddSingleton<IActionVisibilityResolver, DefaultActionVisibilityResolver>();
        services.AddSingleton<IActionExecutionPolicy>(new FixedModePolicy(ActionExecutionMode.Container));
        services.AddSingleton(Options.Create(new ExecutionPolicyOptions()));
        services.AddSingleton<IActionHostExecutionClient, ActionExecutionTestSupport.UnconfiguredActionHostExecutionClient>();
        services.AddSingleton<IActionExecutionBackend, InProcessBackend>();
        services.AddSingleton<IActionExecutionBackend, OutOfProcessBackend>();
        services.AddSingleton<IActionExecutionBackendSelector, ActionExecutionBackendSelector>();
        services.AddSingleton<IHostEnvironment, ActionExecutionTestSupport.TestHostEnvironment>();
        services.AddSingleton<IActionExecutor, DispatchingActionExecutor>();
        await using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IActionExecutor>();
        var ctx = new StateContext
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            Events = null!,
            Store = null!,
            ExecutionId = "exec-1",
            StateName = "A",
        };
        var request = new ActionExecutionRequest
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-1",
            StateName = "A",
            ActionId = "statevia.action.builtin.execution.noop",
            TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
        };

        // Act
        var result = await sut.ExecuteAsync(request, ctx, runtimeInput: null, CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("UnsupportedExecutionMode", result.ErrorCode);
    }

    /// <summary>Container Backend 登録済み・サンドボックス未構成なら SandboxRuntimeNotConfigured を返す。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenContainerBackendButSandboxUnconfigured_ReturnsSandboxRuntimeNotConfigured()
    {
        // Arrange
        var catalog = ActionExecutionTestSupport.CreateCatalogWithBuiltins();
        var services = new ServiceCollection();
        services.AddSingleton(catalog);
        services.AddSingleton<IActionVisibilityResolver, DefaultActionVisibilityResolver>();
        services.AddSingleton<IActionExecutionPolicy>(new FixedModePolicy(ActionExecutionMode.Container));
        services.AddSingleton(Options.Create(new ExecutionPolicyOptions()));
        services.AddSingleton<IActionHostExecutionClient, ActionExecutionTestSupport.UnconfiguredActionHostExecutionClient>();
        services.AddSingleton<IActionExecutionBackend, InProcessBackend>();
        services.AddSingleton<IActionExecutionBackend, OutOfProcessBackend>();
        services.AddSingleton<ITenantLimitResolver>(new FixedTenantLimitResolver());
        services.AddSingleton<IActionExecutionBackend, ContainerActionBackend>();
        services.AddSingleton<IActionExecutionBackend, WasmActionBackend>();
        services.AddSingleton<IActionExecutionBackendSelector, ActionExecutionBackendSelector>();
        services.AddSingleton<IHostEnvironment, ActionExecutionTestSupport.TestHostEnvironment>();
        services.AddSingleton<IActionExecutor, DispatchingActionExecutor>();
        await using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<IActionExecutor>();
        var ctx = new StateContext
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            Events = null!,
            Store = null!,
            ExecutionId = "exec-1",
            StateName = "A",
        };
        var request = new ActionExecutionRequest
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-1",
            StateName = "A",
            ActionId = "statevia.action.builtin.execution.noop",
            TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
        };

        // Act
        var result = await sut.ExecuteAsync(request, ctx, runtimeInput: null, CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("SandboxRuntimeNotConfigured", result.ErrorCode);
    }
}
