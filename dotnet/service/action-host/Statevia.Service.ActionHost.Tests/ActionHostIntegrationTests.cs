using Statevia.Infrastructure.Actions.Grpc.Contracts;

namespace Statevia.Service.ActionHost.Tests;

/// <summary>Action Host の gRPC 実行統合テスト。</summary>
public sealed class ActionExecutionGrpcIntegrationTests : IClassFixture<ActionHostWebApplicationFactory>
{
    private readonly ActionHostWebApplicationFactory _factory;

    /// <summary>新しいインスタンスを初期化する。</summary>
    public ActionExecutionGrpcIntegrationTests(ActionHostWebApplicationFactory factory) =>
        _factory = factory;

    /// <summary>load 済み Module Action を gRPC で実行できる。</summary>
    [Fact]
    public async Task ExecuteAction_WhenEchoModuleLoaded_ReturnsInputAsOutput()
    {
        // Arrange
        using var channel = _factory.CreateGrpcChannel();
        var client = new ActionExecutionService.ActionExecutionServiceClient(channel);
        var inputJson = """{"message":"hello-host"}""";
        var request = new ActionExecutionRpcRequest
        {
            ExecutionId = "exec-grpc-1",
            IdempotencyKey = "v1:grpc",
            Occurrence = 1,
            DeliveryCount = 1,
            StateName = "Echo",
            ActionId = "test.module.echo",
            TenantId = "00000000-0000-4000-8000-000000000001",
            InputJson = inputJson,
        };

        // Act
        var response = await client.ExecuteActionAsync(request);

        // Assert
        Assert.True(response.Success);
        Assert.Equal(inputJson, response.OutputJson);
    }

    /// <summary>未登録 actionId は失敗レスポンスを返す。</summary>
    [Fact]
    public async Task ExecuteAction_WhenUnknownAction_ReturnsFailure()
    {
        // Arrange
        using var channel = _factory.CreateGrpcChannel();
        var client = new ActionExecutionService.ActionExecutionServiceClient(channel);
        var request = new ActionExecutionRpcRequest
        {
            ExecutionId = "exec-grpc-2",
            IdempotencyKey = "v1:grpc",
            Occurrence = 1,
            DeliveryCount = 1,
            StateName = "Missing",
            ActionId = "missing.module.action",
            TenantId = "00000000-0000-4000-8000-000000000001",
        };

        // Act
        var response = await client.ExecuteActionAsync(request);

        // Assert
        Assert.False(response.Success);
        Assert.Equal("UnknownAction", response.ErrorCode);
    }

    /// <summary>期限切れ deadline は DeadlineExceeded を返す。</summary>
    [Fact]
    public async Task ExecuteAction_WhenDeadlinePassed_ReturnsDeadlineExceeded()
    {
        // Arrange
        using var channel = _factory.CreateGrpcChannel();
        var client = new ActionExecutionService.ActionExecutionServiceClient(channel);
        var request = new ActionExecutionRpcRequest
        {
            ExecutionId = "exec-grpc-deadline",
            IdempotencyKey = "v1:grpc",
            Occurrence = 1,
            DeliveryCount = 1,
            StateName = "Echo",
            ActionId = "test.module.echo",
            TenantId = "00000000-0000-4000-8000-000000000001",
            DeadlineUnixMs = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds(),
        };

        // Act
        var response = await client.ExecuteActionAsync(request);

        // Assert
        Assert.False(response.Success);
        Assert.Equal("DeadlineExceeded", response.ErrorCode);
    }

    /// <summary>ルート GET は稼働メッセージを返す。</summary>
    [Fact]
    public async Task GetRoot_ReturnsHostMessage()
    {
        // Arrange
        var client = _factory.CreateClient();

        // Act
        var body = await client.GetStringAsync("/");

        // Assert
        Assert.Contains("Statevia Action Host", body, StringComparison.Ordinal);
    }
}

internal static class TestModuleLayout
{
    /// <summary>ビルド済みのテスト用 Module を <c>{modulesRoot}/default/{moduleDirectoryName}/</c> へ配置する。</summary>
    /// <remarks>常駐 Action Host は直下をテナント段として読む。テストのテナントキーは <c>default</c>。</remarks>
    /// <param name="moduleDirectoryName">Module ディレクトリの名前。</param>
    /// <param name="modulesRoot">既存の modules ルート。未指定時は一時ディレクトリを作成する。</param>
    /// <param name="fixtureName">テスト用 Module のプロジェクト名。</param>
    /// <param name="assemblyFileName">配置する DLL の名前。<c>module.yaml</c> の <c>assembly</c> と同じにする。</param>
    /// <returns>modules ルート。</returns>
    public static string CopyBuiltModule(
        string moduleDirectoryName = "test.module",
        string? modulesRoot = null,
        string fixtureName = "TestActionModule",
        string assemblyFileName = "test.module.dll")
    {
        modulesRoot ??= CreateTempDirectory();
        var moduleDirectory = Directory.CreateDirectory(Path.Combine(modulesRoot, "default", moduleDirectoryName)).FullName;

        File.Copy(
            Path.Combine(AppContext.BaseDirectory, $"{fixtureName}.dll"),
            Path.Combine(moduleDirectory, assemblyFileName),
            overwrite: true);
        File.Copy(
            Path.Combine(AppContext.BaseDirectory, $"{fixtureName}.module.yaml"),
            Path.Combine(moduleDirectory, "module.yaml"),
            overwrite: true);
        return modulesRoot;
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "statevia-action-host-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
