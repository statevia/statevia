extern alias ActionHost;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Core.Actions.Abstractions.Visibility;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Execution;
using Statevia.Infrastructure.Actions.Grpc.Contracts;
using Statevia.Infrastructure.Modules;
using Statevia.Service.Api.Application.Actions.Catalog;
using Statevia.Service.Api.Application.Actions.Execution;
using Statevia.Service.Api.Application.Actions.Visibility;
using Statevia.Service.Api.Tests.Infrastructure;
using ActionHostOptions = ActionHost::Statevia.Service.ActionHost.ActionHostOptions;
using Statevia.Service.Api.Tests.Application.Actions.Modules;

namespace Statevia.Service.Api.Tests.Application.Actions.Execution;

/// <summary>Service API と Action Host の OutOfProcess 統合テスト。</summary>
[Collection(ProcessEnvironmentCollectionDefinition.Name)]
public sealed class OutOfProcessExecutionIntegrationTests : IAsyncLifetime
{
    private readonly string _modulesRoot = CreateModulesRoot();
    private readonly string? _previousEnvironmentModulesPath =
        Environment.GetEnvironmentVariable(ModulePathResolver.EnvironmentVariable);
    private WebApplicationFactory<ActionHost::Program> _actionHostFactory = null!;
    private GrpcChannel _channel = null!;

    /// <inheritdoc />
    public Task InitializeAsync()
    {
        // 環境変数は設定の ModulesPath より優先されるので、開発機の値を消してから Action Host を起動する。
        Environment.SetEnvironmentVariable(ModulePathResolver.EnvironmentVariable, null);
        _actionHostFactory = new WebApplicationFactory<ActionHost::Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseContentRoot(ActionExecutionTestSupport.ResolveActionHostContentRoot());
                builder.UseSetting($"{ActionHostOptions.SectionName}:ModulesPath", _modulesRoot);
            });

        var httpClient = _actionHostFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        _channel = GrpcChannel.ForAddress(httpClient.BaseAddress!, new GrpcChannelOptions
        {
            HttpClient = httpClient,
        });

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task DisposeAsync()
    {
        _channel.Dispose();
        await _actionHostFactory.DisposeAsync();
        Environment.SetEnvironmentVariable(ModulePathResolver.EnvironmentVariable, _previousEnvironmentModulesPath);
    }

    /// <summary>Production Policy の Community Module を Action Host 経由で実行できる。</summary>
    [Fact]
    public async Task ExecuteAsync_CommunityModuleInProduction_UsesActionHost()
    {
        // Arrange
        var catalog = new InMemoryActionCatalog();
        catalog.Register(
            new ActionDescriptor
            {
                ActionId = "test.module.echo",
                ModuleId = "test.module",
                Version = "1.0.0",
                TrustLevel = ActionTrustLevel.Community,
                Source = ActionSourceKind.Filesystem,
                Visibility = ActionVisibility.Tenant,
                OwnerTenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
            },
            new ActionCatalogEntry(InProcessFactory: _ => DefaultStateExecutor.Create(new EchoState())));

        var grpcClient = new ActionExecutionService.ActionExecutionServiceClient(_channel);
        var services = new ServiceCollection();
        services.AddSingleton(catalog);
        services.AddSingleton<IActionCatalog>(catalog);
        services.AddSingleton<IActionVisibilityResolver, DefaultActionVisibilityResolver>();
        services.AddSingleton<IActionExecutionPolicy, ConfigurableExecutionPolicy>();
        services.AddSingleton(Options.Create(new ExecutionPolicyOptions()));
        services.AddSingleton<IActionHostExecutionClient>(
            new GrpcTestActionHostExecutionClient(grpcClient));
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
            ExecutionId = "exec-oop-integration",
            StateName = "Echo",
        };
        var request = new ActionExecutionRequest
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-oop-integration",
            StateName = "Echo",
            ActionId = "test.module.echo",
            TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
        };
        var inputJson = """{"message":"from-service-api"}""";
        using var inputDocument = System.Text.Json.JsonDocument.Parse(inputJson);
        var runtimeInput = inputDocument.RootElement.Clone();

        // Act
        var result = await sut.ExecuteAsync(request, ctx, runtimeInput, CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.Equal(inputJson, result.Output?.GetRawText());
    }

    private sealed class EchoState : IState<object?, object?>
    {
        public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
            Task.FromResult(input);
    }

    private sealed class GrpcTestActionHostExecutionClient(
        ActionExecutionService.ActionExecutionServiceClient client) : IActionHostExecutionClient
    {
        public Task<ActionExecutionResult> ExecuteAsync(
            ActionExecutionRequest request,
            CancellationToken cancellationToken) =>
            ActionHostGrpcInvoker.ExecuteAsync(client, request, cancellationToken);
    }

    private static string CreateModulesRoot()
    {
        var modulesRoot = Path.Combine(Path.GetTempPath(), "statevia-oop-test", Guid.NewGuid().ToString("N"));
        // 常駐 Host は {modulesRoot}/{tenantKey}/{moduleId}/ だけを Module として読む。
        TestModuleFiles.WriteModule(Path.Combine(modulesRoot, "default"));
        return modulesRoot;
    }
}
