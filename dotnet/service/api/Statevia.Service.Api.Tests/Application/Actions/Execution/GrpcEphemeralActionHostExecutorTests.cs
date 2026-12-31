extern alias ActionHost;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Hosting;
using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Infrastructure.Modules;
using Statevia.Service.Api.Application.Actions.Execution;
using Statevia.Service.Api.Tests.Infrastructure;
using ActionHostOptions = ActionHost::Statevia.Service.ActionHost.ActionHostOptions;
using Statevia.Service.Api.Tests.Application.Actions.Modules;

namespace Statevia.Service.Api.Tests.Application.Actions.Execution;

/// <summary><see cref="GrpcEphemeralActionHostExecutor"/> の統合テスト（in-memory Action Host）。</summary>
[Collection(ProcessEnvironmentCollectionDefinition.Name)]
public sealed class GrpcEphemeralActionHostExecutorTests : IAsyncLifetime
{
    private readonly string _modulesRoot = CreateModulesRoot();
    private readonly string? _previousEnvironmentModulesPath =
        Environment.GetEnvironmentVariable(ModulePathResolver.EnvironmentVariable);
    private WebApplicationFactory<ActionHost::Program> _actionHostFactory = null!;
    private HttpClient _httpClient = null!;
    private string _baseUrl = null!;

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

        _httpClient = _actionHostFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });
        _baseUrl = _httpClient.BaseAddress!.ToString().TrimEnd('/');

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task DisposeAsync()
    {
        await _actionHostFactory.DisposeAsync();
        Environment.SetEnvironmentVariable(ModulePathResolver.EnvironmentVariable, _previousEnvironmentModulesPath);
    }

    /// <summary>短命 BaseUrl 向けに Action Host へ gRPC 実行できる。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenActionHostRunning_ReturnsSuccess()
    {
        // Arrange
        var sut = new GrpcEphemeralActionHostExecutor(_httpClient);
        using var inputDocument = System.Text.Json.JsonDocument.Parse("""{"message":"ephemeral"}""");
        var request = new ActionExecutionRequest
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-ephemeral-1",
            StateName = "Echo",
            ActionId = "test.module.echo",
            TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
            Input = inputDocument.RootElement.Clone(),
        };

        // Act
        var result = await sut.ExecuteAsync(_baseUrl, request, CancellationToken.None);

        // Assert
        Assert.True(result.Success, $"{result.ErrorCode}: {result.ErrorMessage}");
    }

    /// <summary>BaseUrl 未指定は引数検証で失敗する。</summary>
    [Fact]
    public async Task ExecuteAsync_WhenBaseUrlMissing_Throws()
    {
        // Arrange
        var sut = new GrpcEphemeralActionHostExecutor();
        var request = new ActionExecutionRequest
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-ephemeral-2",
            StateName = "Echo",
            ActionId = "test.module.echo",
            TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
        };

        // Act / Assert
        await Assert.ThrowsAsync<ArgumentException>(() =>
            sut.ExecuteAsync("  ", request, CancellationToken.None));
    }

    private static string CreateModulesRoot()
    {
        var modulesRoot = Path.Combine(Path.GetTempPath(), "statevia-ephemeral-test", Guid.NewGuid().ToString("N"));
        // 常駐 Host は {modulesRoot}/{tenantKey}/{moduleId}/ だけを Module として読む。
        TestModuleFiles.WriteModule(Path.Combine(modulesRoot, "default"));
        return modulesRoot;
    }
}
