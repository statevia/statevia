using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Statevia.Service.Api.Contracts;
using Statevia.Service.Api.Hosting;
using Statevia.Service.Api.Tests.Infrastructure;
using System.Text.Json;

namespace Statevia.Service.Api.Tests.Hosting;

/// <summary><see cref="ServiceCollectionExtensions"/> の DI 登録テスト。</summary>
[Collection(ProcessEnvironmentCollectionDefinition.Name)]
public sealed class ServiceCollectionExtensionsTests
{
    /// <summary>Service API の主要サービスが登録される。</summary>
    [Fact]
    public void AddStateviaServiceApi_RegistersCoreServices()
    {
        // Arrange
        var services = new ServiceCollection();
        var config = BuildConfiguration();

        // Act
        services.AddStateviaServiceApi(config);

        // Assert
        Assert.Contains(services, d => d.ServiceType == typeof(IExecutionService));
        Assert.Contains(services, d => d.ServiceType == typeof(IDefinitionSchemaService));
        Assert.Contains(services, d => d.ServiceType == typeof(ICommandDedupService));
    }

    /// <summary>本番環境では HTTP 本文ログが既定オフになる。</summary>
    [Fact]
    public void AddStateviaServiceApi_Production_DisablesHttpBodyLoggingByDefault()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(Environments.Production));
        var config = BuildConfiguration();

        // Act
        services.AddStateviaServiceApi(config);
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<RequestLogOptions>>().Value;

        // Assert
        Assert.False(options.LogRequestBody);
        Assert.False(options.LogResponseBody);
    }

    /// <summary>STATEVIA_LOG_HTTP_BODIES=true で本番でも本文ログを有効化する。</summary>
    [Fact]
    public void AddStateviaServiceApi_StateviaLogHttpBodies_EnablesBodyLoggingInProduction()
    {
        // Arrange
        Environment.SetEnvironmentVariable("STATEVIA_LOG_HTTP_BODIES", "true");
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(Environments.Production));
            var config = BuildConfiguration();

            // Act
            services.AddStateviaServiceApi(config);
            using var provider = services.BuildServiceProvider();
            var options = provider.GetRequiredService<IOptions<RequestLogOptions>>().Value;

            // Assert
            Assert.True(options.LogRequestBody);
            Assert.True(options.LogResponseBody);
        }
        finally
        {
            Environment.SetEnvironmentVariable("STATEVIA_LOG_HTTP_BODIES", null);
        }
    }

    /// <summary>モデル検証失敗時に 422 と details を返すファクトリが登録される。</summary>
    [Fact]
    public void AddStateviaServiceApi_InvalidModelState_ReturnsValidationErrorResponse()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment(Environments.Development));
        services.AddStateviaServiceApi(BuildConfiguration());
        using var provider = services.BuildServiceProvider();
        var apiBehavior = provider.GetRequiredService<IOptions<ApiBehaviorOptions>>().Value;
        var http = new DefaultHttpContext();
        var modelState = new ModelStateDictionary();
        modelState.AddModelError("DefinitionId", "required");
        var context = new ActionContext(
            http,
            new Microsoft.AspNetCore.Routing.RouteData(),
            new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor(),
            modelState);

        // Act
        var result = apiBehavior.InvalidModelStateResponseFactory!(context);

        // Assert
        var objectResult = Assert.IsType<UnprocessableEntityObjectResult>(result);
        var payload = Assert.IsType<ErrorResponse>(objectResult.Value);
        Assert.Equal("VALIDATION_ERROR", payload.Error.Code);
        Assert.Equal("required", payload.Error.Message);
        var details = Assert.IsAssignableFrom<IEnumerable<object>>(payload.Error.Details);
        var detailJson = System.Text.Json.JsonSerializer.Serialize(details);
        using var doc = System.Text.Json.JsonDocument.Parse(detailJson);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(1, doc.RootElement.GetArrayLength());
        Assert.Equal("definitionId", doc.RootElement[0].GetProperty("field").GetString());
        Assert.Equal("required", doc.RootElement[0].GetProperty("message").GetString());
    }

    private static IConfiguration BuildConfiguration() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=test;Username=u;Password=p",
                ["ExecutionProjectionQueue:MaxGlobalQueueSize"] = "100",
                ["ExecutionProjectionQueue:ProjectionFlushDebounceMs"] = "50",
                ["ExecutionProjectionQueue:MaxRetryAttempts"] = "3",
                ["ExecutionProjectionQueue:RetryBaseDelayMs"] = "10",
                ["ExecutionProjectionQueue:RetryMaxDelayMs"] = "100",
                ["EventDelivery:Retry:MaxAttempts"] = "3",
                ["EventDelivery:Retry:BaseDelayMs"] = "10",
                ["EventDelivery:Retry:MaxDelayMs"] = "100",
                ["EventDelivery:Retry:MaxTotalBackoffMs"] = "1000",
                ["EventDelivery:Retry:SerializablePersistenceMaxAttempts"] = "3"
            })
            .Build();

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public TestHostEnvironment(string environmentName) => EnvironmentName = environmentName;

        public string EnvironmentName { get; set; }

        public string ApplicationName { get; set; } = "Statevia.Service.Api.Tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
