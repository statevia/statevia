using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Infrastructure.Modules;
using Statevia.Service.Api.Application.Actions.Execution;

namespace Statevia.Service.Api.Tests.Application.Actions.Execution;

/// <summary><see cref="DockerSandboxRuntime"/> の単体テスト（fake Docker / Host）。</summary>
public sealed class DockerSandboxRuntimeTests
{
    /// <summary>正常系: コンテナ起動→Host 委譲→破棄の順で実行する。</summary>
    [Fact]
    public async Task RunAsync_WhenConfigured_StartsExecutesAndRemovesContainer()
    {
        // Arrange
        var docker = new FakeDockerContainerClient();
        var host = new FakeEphemeralActionHostExecutor
        {
            Result = new ActionExecutionResult { Success = true },
        };
        var sut = CreateSut(docker, host, CreateDockerOptions());

        // Act
        var result = await sut.RunAsync(CreateRequest(), new SandboxLimits(0.5, 256, TimeSpan.FromSeconds(30)), CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.Equal(1, docker.StartCount);
        Assert.Equal(1, docker.StopCount);
        Assert.NotNull(docker.LastStartRequest);
        Assert.Equal(0.5, docker.LastStartRequest.CpuLimit);
        Assert.Equal(256, docker.LastStartRequest.MemoryLimitMiB);
        Assert.Equal("bridge", docker.LastStartRequest.NetworkMode);
        Assert.Equal(host.LastBaseUrl, docker.StartedBaseUrl);
    }

    /// <summary>実行テナントのディレクトリだけを modules ルートの下のテナントキーへマウントし、環境変数用のルートはそのまま渡す。</summary>
    [Theory]
    [InlineData("/app/modules")]
    [InlineData("/app/modules/")]
    public async Task RunAsync_WhenModulesHostPathSet_MountsTenantDirectoryUnderModulesRoot(string modulesContainerPath)
    {
        // Arrange
        var docker = new FakeDockerContainerClient();
        var dockerOptions = CreateDockerOptions();
        dockerOptions.ModulesContainerPath = modulesContainerPath;
        var sut = CreateSut(docker, new FakeEphemeralActionHostExecutor(), dockerOptions);

        // Act
        await sut.RunAsync(CreateRequest(), new SandboxLimits(null, null, null), CancellationToken.None);

        // Assert
        Assert.NotNull(docker.LastStartRequest);
        Assert.Equal(
            new TenantModulesMount(
                TenantModulePath.ResolveTenantModulesRoot("/host/modules", "acme"),
                "/app/modules/acme"),
            docker.LastStartRequest.ModulesMount);
        Assert.Equal(modulesContainerPath, docker.LastStartRequest.ModulesContainerPath);
    }

    /// <summary>Image 未設定は SandboxRuntimeUnavailable。</summary>
    [Fact]
    public async Task RunAsync_WhenImageMissing_ReturnsUnavailable()
    {
        // Arrange
        var dockerOptions = CreateDockerOptions();
        dockerOptions.Image = null;
        var docker = new FakeDockerContainerClient();
        var sut = CreateSut(docker, new FakeEphemeralActionHostExecutor(), dockerOptions);

        // Act
        var result = await sut.RunAsync(CreateRequest(), new SandboxLimits(null, null, null), CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("SandboxRuntimeUnavailable", result.ErrorCode);
        Assert.Equal(0, docker.StartCount);
    }

    /// <summary>未知の ActionRuntimeProfile は拒否する。</summary>
    [Fact]
    public async Task RunAsync_WhenUnsupportedProfile_ReturnsUnavailable()
    {
        // Arrange
        var dockerOptions = CreateDockerOptions();
        dockerOptions.ActionRuntimeProfile = "python-3.12";
        var docker = new FakeDockerContainerClient();
        var sut = CreateSut(docker, new FakeEphemeralActionHostExecutor(), dockerOptions);

        // Act
        var result = await sut.RunAsync(CreateRequest(), new SandboxLimits(null, null, null), CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("SandboxRuntimeUnavailable", result.ErrorCode);
        Assert.Equal(0, docker.StartCount);
    }

    /// <summary>NetworkMode none は v1 非対応として拒否する。</summary>
    [Fact]
    public async Task RunAsync_WhenNetworkModeNone_ReturnsUnavailable()
    {
        // Arrange
        var dockerOptions = CreateDockerOptions();
        dockerOptions.NetworkMode = "none";
        var docker = new FakeDockerContainerClient();
        var sut = CreateSut(docker, new FakeEphemeralActionHostExecutor(), dockerOptions);

        // Act
        var result = await sut.RunAsync(CreateRequest(), new SandboxLimits(null, null, null), CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("SandboxRuntimeUnavailable", result.ErrorCode);
        Assert.Equal(0, docker.StartCount);
    }

    /// <summary>Docker 起動失敗は SandboxRuntimeUnavailable に正規化し、ホストは落とさない。</summary>
    [Fact]
    public async Task RunAsync_WhenDockerStartThrows_ReturnsUnavailable()
    {
        // Arrange
        var docker = new FakeDockerContainerClient { ThrowOnStart = true };
        var sut = CreateSut(docker, new FakeEphemeralActionHostExecutor(), CreateDockerOptions());

        // Act
        var result = await sut.RunAsync(CreateRequest(), new SandboxLimits(null, null, TimeSpan.FromSeconds(5)), CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("SandboxRuntimeUnavailable", result.ErrorCode);
        Assert.Equal(0, docker.StopCount);
    }

    /// <summary>テナントの Module ディレクトリが Docker ホストに無いときは失敗させ、ホストのパスを応答にもログにも出さない。</summary>
    [Fact]
    public async Task RunAsync_WhenTenantModulesDirectoryMissing_ReturnsTenantModulesUnavailableWithoutPath()
    {
        // Arrange
        const string leakedPath = "/srv/leak-marker/acme";
        var docker = new FakeDockerContainerClient
        {
            StartException = new TenantModulesDirectoryMissingException(new InvalidOperationException(leakedPath)),
        };
        var host = new FakeEphemeralActionHostExecutor();
        var logger = new ListLogger();
        var sut = CreateSut(docker, host, CreateDockerOptions(), logger);

        // Act
        var result = await sut.RunAsync(CreateRequest(), new SandboxLimits(null, null, null), CancellationToken.None);

        // Assert
        Assert.Equal((false, "SandboxTenantModulesUnavailable"), (result.Success, result.ErrorCode));
        Assert.DoesNotContain(leakedPath, result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0, host.CallCount);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Null(entry.Exception);
        Assert.DoesNotContain(leakedPath, entry.Message, StringComparison.Ordinal);
    }

    /// <summary>タイムアウトは SandboxTimeout とし、起動済みなら破棄する。</summary>
    [Fact]
    public async Task RunAsync_WhenTimedOut_ReturnsSandboxTimeoutAndRemoves()
    {
        // Arrange
        var docker = new FakeDockerContainerClient();
        var host = new FakeEphemeralActionHostExecutor
        {
            Delay = TimeSpan.FromSeconds(2),
            Result = new ActionExecutionResult { Success = true },
        };
        var sut = CreateSut(docker, host, CreateDockerOptions());

        // Act
        var result = await sut.RunAsync(
            CreateRequest(),
            new SandboxLimits(null, null, TimeSpan.FromMilliseconds(50)),
            CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("SandboxTimeout", result.ErrorCode);
        Assert.Equal(1, docker.StopCount);
    }

    /// <summary>gRPC の呼び出しと同じく、打ち切りを例外ではなく Cancelled の結果で返されても SandboxTimeout とする。</summary>
    [Fact]
    public async Task RunAsync_WhenHostReportsCancelledOnTimeout_ReturnsSandboxTimeout()
    {
        // Arrange
        var host = new FakeEphemeralActionHostExecutor
        {
            Delay = TimeSpan.FromSeconds(30),
            ReportsCancellationAsResult = true,
        };
        var sut = CreateSut(new FakeDockerContainerClient(), host, CreateDockerOptions());

        // Act
        var result = await sut.RunAsync(
            CreateRequest(),
            new SandboxLimits(null, null, TimeSpan.FromMilliseconds(50)),
            CancellationToken.None);

        // Assert
        Assert.Equal((false, "SandboxTimeout"), (result.Success, result.ErrorCode));
    }

    /// <summary>打ち切りの前に呼び出し元が取り消したときは、Cancelled の結果を SandboxTimeout にしない。</summary>
    [Fact]
    public async Task RunAsync_WhenHostReportsCancelledOnCallerCancel_ReturnsCancelled()
    {
        // Arrange
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var host = new FakeEphemeralActionHostExecutor
        {
            Delay = TimeSpan.FromSeconds(30),
            ReportsCancellationAsResult = true,
        };
        var sut = CreateSut(new FakeDockerContainerClient(), host, CreateDockerOptions());

        // Act
        var result = await sut.RunAsync(
            CreateRequest(),
            new SandboxLimits(null, null, TimeSpan.FromSeconds(60)),
            cts.Token);

        // Assert
        Assert.Equal((false, "Cancelled"), (result.Success, result.ErrorCode));
    }

    /// <summary>呼び出し元キャンセルは Cancelled を返す。</summary>
    [Fact]
    public async Task RunAsync_WhenCancelled_ReturnsCancelled()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        var docker = new FakeDockerContainerClient();
        var host = new FakeEphemeralActionHostExecutor { Delay = TimeSpan.FromSeconds(30) };
        var sut = CreateSut(docker, host, CreateDockerOptions());
        await cts.CancelAsync();

        // Act
        var result = await sut.RunAsync(
            CreateRequest(),
            new SandboxLimits(null, null, TimeSpan.FromSeconds(60)),
            cts.Token);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("Cancelled", result.ErrorCode);
    }

    /// <summary>破棄失敗でも実行結果は維持する。</summary>
    [Fact]
    public async Task RunAsync_WhenCleanupFails_StillReturnsSuccess()
    {
        // Arrange
        var docker = new FakeDockerContainerClient { ThrowOnStop = true };
        var host = new FakeEphemeralActionHostExecutor
        {
            Result = new ActionExecutionResult { Success = true },
        };
        var sut = CreateSut(docker, host, CreateDockerOptions());

        // Act
        var result = await sut.RunAsync(CreateRequest(), new SandboxLimits(null, null, TimeSpan.FromSeconds(5)), CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.Equal(1, docker.StopCount);
    }

    /// <summary>空白 NetworkMode / ModulesContainerPath は既定値へフォールバックし Warning を出す（分類 B）。</summary>
    [Fact]
    public async Task RunAsync_WhenOptionalDockerFieldsEmpty_AppliesDefaultsAndLogsWarning()
    {
        // Arrange
        var docker = new FakeDockerContainerClient();
        var host = new FakeEphemeralActionHostExecutor
        {
            Result = new ActionExecutionResult { Success = true },
        };
        var dockerOptions = CreateDockerOptions();
        dockerOptions.NetworkMode = "   ";
        dockerOptions.ModulesContainerPath = "   ";
        dockerOptions.DefaultTimeoutSeconds = 45;
        var logger = new ListLogger();
        var sut = CreateSut(docker, host, dockerOptions, logger);

        // Act
        var result = await sut.RunAsync(CreateRequest(), new SandboxLimits(null, null, null), CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.NotNull(docker.LastStartRequest);
        Assert.Equal("bridge", docker.LastStartRequest.NetworkMode);
        Assert.Equal(DockerSandboxOptions.DefaultModulesContainerPath, docker.LastStartRequest.ModulesContainerPath);
        Assert.Equal(DockerSandboxOptions.DefaultGrpcPort, docker.LastStartRequest.ContainerGrpcPort);
        Assert.Contains(
            logger.Entries,
            e => e.Level == LogLevel.Warning && e.Message.Contains("NetworkMode", StringComparison.Ordinal));
        Assert.Contains(
            logger.Entries,
            e => e.Level == LogLevel.Warning && e.Message.Contains("ModulesContainerPath", StringComparison.Ordinal));
    }

    /// <summary>前後空白付き NetworkMode none も実行時に拒否する。</summary>
    [Fact]
    public async Task RunAsync_WhenNetworkModeNoneWithWhitespace_FailsSafe()
    {
        // Arrange
        var docker = new FakeDockerContainerClient();
        var host = new FakeEphemeralActionHostExecutor();
        var dockerOptions = CreateDockerOptions();
        dockerOptions.NetworkMode = " none ";
        var sut = CreateSut(docker, host, dockerOptions);

        // Act
        var result = await sut.RunAsync(CreateRequest(), new SandboxLimits(null, null, null), CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("SandboxRuntimeUnavailable", result.ErrorCode);
        Assert.Equal(0, docker.StartCount);
    }

    /// <summary>分類 A の GrpcPort 範囲外は補正せず fail-safe する。</summary>
    [Fact]
    public async Task RunAsync_WhenGrpcPortOutOfRange_FailsSafe()
    {
        // Arrange
        var docker = new FakeDockerContainerClient();
        var host = new FakeEphemeralActionHostExecutor();
        var dockerOptions = CreateDockerOptions();
        dockerOptions.GrpcPort = 80;
        var sut = CreateSut(docker, host, dockerOptions);

        // Act
        var result = await sut.RunAsync(CreateRequest(), new SandboxLimits(null, null, null), CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("SandboxRuntimeUnavailable", result.ErrorCode);
        Assert.Equal(0, docker.StartCount);
    }

    /// <summary>分類 A の DefaultTimeoutSeconds 範囲外は補正せず fail-safe する。</summary>
    [Fact]
    public async Task RunAsync_WhenDefaultTimeoutSecondsOutOfRange_FailsSafe()
    {
        // Arrange
        var docker = new FakeDockerContainerClient();
        var host = new FakeEphemeralActionHostExecutor();
        var dockerOptions = CreateDockerOptions();
        dockerOptions.DefaultTimeoutSeconds = 9;
        var sut = CreateSut(docker, host, dockerOptions);

        // Act
        var result = await sut.RunAsync(CreateRequest(), new SandboxLimits(null, null, null), CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("SandboxRuntimeUnavailable", result.ErrorCode);
        Assert.Equal(0, docker.StartCount);
    }

    /// <summary>ModulesHostPath が無いときはマウントせず、テナント解決もしない。</summary>
    [Fact]
    public async Task RunAsync_WhenModulesHostPathMissing_DoesNotMountOrResolveTenant()
    {
        // Arrange
        var docker = new FakeDockerContainerClient();
        var tenantKeys = new FakeSandboxTenantKeyLookup("acme");
        var dockerOptions = CreateDockerOptions();
        dockerOptions.ModulesHostPath = null;
        var sut = CreateSut(docker, new FakeEphemeralActionHostExecutor(), dockerOptions, tenantKeys: tenantKeys);

        // Act
        var result = await sut.RunAsync(CreateRequest(), new SandboxLimits(null, null, null), CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.Equal(1, docker.StartCount);
        Assert.NotNull(docker.LastStartRequest);
        Assert.Null(docker.LastStartRequest.ModulesMount);
        Assert.Equal(0, tenantKeys.CallCount);
    }

    /// <summary>tenant_key を解決できないときは Docker を呼ばず、秘密をメッセージに出さない。</summary>
    [Fact]
    public async Task RunAsync_WhenTenantKeyMissing_ReturnsUnavailableWithoutStartingDocker()
    {
        // Arrange
        var docker = new FakeDockerContainerClient();
        var tenantKeys = new FakeSandboxTenantKeyLookup(null);
        var sut = CreateSut(docker, new FakeEphemeralActionHostExecutor(), CreateDockerOptions(), tenantKeys: tenantKeys);

        // Act
        var result = await sut.RunAsync(CreateRequest(), new SandboxLimits(null, null, null), CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("SandboxTenantModulesUnavailable", result.ErrorCode);
        Assert.Equal("Tenant modules directory is unavailable.", result.ErrorMessage);
        Assert.Equal(0, docker.StartCount);
    }

    /// <summary>tenant_key が modules ルートに解けないときは Docker を呼ばない。</summary>
    [Fact]
    public async Task RunAsync_WhenTenantKeyEscapesModulesRoot_ReturnsUnavailableWithoutStartingDocker()
    {
        // Arrange
        const string leakedKey = "LeakMarker";
        var docker = new FakeDockerContainerClient();
        var tenantKeys = new FakeSandboxTenantKeyLookup(leakedKey);
        var sut = CreateSut(docker, new FakeEphemeralActionHostExecutor(), CreateDockerOptions(), tenantKeys: tenantKeys);

        // Act
        var result = await sut.RunAsync(CreateRequest(), new SandboxLimits(null, null, null), CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("SandboxTenantModulesUnavailable", result.ErrorCode);
        Assert.Equal(0, docker.StartCount);
        Assert.DoesNotContain(leakedKey, result.ErrorMessage, StringComparison.Ordinal);
    }

    /// <summary>tenant_id が UUID でないときは解決せず Docker を呼ばない。</summary>
    [Fact]
    public async Task RunAsync_WhenTenantIdIsNotGuid_ReturnsUnavailableWithoutStartingDocker()
    {
        // Arrange
        var docker = new FakeDockerContainerClient();
        var tenantKeys = new FakeSandboxTenantKeyLookup("acme");
        var sut = CreateSut(docker, new FakeEphemeralActionHostExecutor(), CreateDockerOptions(), tenantKeys: tenantKeys);
        var request = CreateRequest() with { TenantId = "not-a-guid" };

        // Act
        var result = await sut.RunAsync(request, new SandboxLimits(null, null, null), CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("SandboxTenantModulesUnavailable", result.ErrorCode);
        Assert.Equal(0, docker.StartCount);
        Assert.Equal(0, tenantKeys.CallCount);
    }

    /// <summary>テナント解決がキャンセルされたときはコンテナを起動しない。</summary>
    [Fact]
    public async Task RunAsync_WhenTenantLookupIsCancelled_ReturnsCancelled()
    {
        // Arrange
        var docker = new FakeDockerContainerClient();
        var sut = CreateSut(
            docker,
            new FakeEphemeralActionHostExecutor(),
            CreateDockerOptions(),
            tenantKeys: new CancellingTenantKeyLookup());
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        // Act
        var result = await sut.RunAsync(
            CreateRequest(),
            new SandboxLimits(null, null, TimeSpan.FromSeconds(30)),
            cancellation.Token);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("Cancelled", result.ErrorCode);
        Assert.Equal(0, docker.StartCount);
    }

    /// <summary>一時的な Host 未起動のあとに成功したときはその結果を返す。</summary>
    [Fact]
    public async Task RunAsync_WhenHostIsTemporarilyUnavailable_RetriesThenSucceeds()
    {
        // Arrange
        var docker = new FakeDockerContainerClient();
        var host = new FakeEphemeralActionHostExecutor
        {
            Results =
            [
                new ActionExecutionResult
                {
                    Success = false,
                    ErrorCode = "ActionHostUnavailable",
                    ErrorMessage = "unavailable",
                },
                new ActionExecutionResult { Success = true },
            ],
        };
        var sut = CreateSut(docker, host, CreateDockerOptions());

        // Act
        var result = await sut.RunAsync(CreateRequest(), new SandboxLimits(null, null, TimeSpan.FromSeconds(30)), CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.Equal(2, host.CallCount);
        Assert.Equal(1, docker.StartCount);
    }

    private static DockerSandboxRuntime CreateSut(
        IDockerContainerClient docker,
        IEphemeralActionHostExecutor host,
        DockerSandboxOptions dockerOptions,
        ILogger<DockerSandboxRuntime>? logger = null,
        ISandboxTenantKeyLookup? tenantKeys = null)
    {
        var options = Options.Create(new ExecutionPolicyOptions
        {
            Sandbox = new SandboxOptions
            {
                ContainerProvider = "docker",
                Docker = dockerOptions,
            },
        });
        return new DockerSandboxRuntime(
            options,
            docker,
            host,
            tenantKeys ?? new FakeSandboxTenantKeyLookup("acme"),
            logger ?? NullLogger<DockerSandboxRuntime>.Instance);
    }

    private sealed class ListLogger : ILogger<DockerSandboxRuntime>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }

    private static DockerSandboxOptions CreateDockerOptions() =>
        new()
        {
            Image = "statevia/action-host:test",
            ActionRuntimeProfile = DockerSandboxOptions.DefaultActionRuntimeProfile,
            NetworkMode = "bridge",
            ModulesHostPath = "/host/modules",
            ModulesContainerPath = "/app/modules",
            GrpcPort = 5001,
        };

    private static ActionExecutionRequest CreateRequest() =>
        new()
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-docker-1",
            StateName = "A",
            ActionId = "test.module.action",
            TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
        };

    private sealed class CancellingTenantKeyLookup : ISandboxTenantKeyLookup
    {
        public Task<string?> FindTenantKeyAsync(Guid tenantId, CancellationToken cancellationToken)
        {
            _ = tenantId;
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private sealed class FakeSandboxTenantKeyLookup(string? tenantKey) : ISandboxTenantKeyLookup
    {
        public int CallCount { get; private set; }

        public Task<string?> FindTenantKeyAsync(Guid tenantId, CancellationToken cancellationToken)
        {
            _ = tenantId;
            _ = cancellationToken;
            CallCount++;
            return Task.FromResult(tenantKey);
        }
    }

    private sealed class FakeDockerContainerClient : IDockerContainerClient
    {
        public int StartCount { get; private set; }

        public int StopCount { get; private set; }

        public bool ThrowOnStart { get; init; }

        public Exception? StartException { get; init; }

        public bool ThrowOnStop { get; init; }

        public DockerContainerStartRequest? LastStartRequest { get; private set; }

        public string StartedBaseUrl { get; } = "http://127.0.0.1:18080";

        public Task<DockerStartedContainer> StartActionHostContainerAsync(
            DockerContainerStartRequest request,
            CancellationToken cancellationToken)
        {
            StartCount++;
            LastStartRequest = request;
            if (StartException is not null)
            {
                throw StartException;
            }

            if (ThrowOnStart)
            {
                throw new InvalidOperationException("simulated docker failure");
            }

            return Task.FromResult(new DockerStartedContainer("cid-1", StartedBaseUrl));
        }

        public Task StopAndRemoveAsync(string containerId, CancellationToken cancellationToken)
        {
            StopCount++;
            if (ThrowOnStop)
            {
                throw new InvalidOperationException("simulated cleanup failure");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class FakeEphemeralActionHostExecutor : IEphemeralActionHostExecutor
    {
        public ActionExecutionResult Result { get; init; } = new() { Success = true };

        public IReadOnlyList<ActionExecutionResult>? Results { get; init; }

        public int CallCount { get; private set; }

        public TimeSpan Delay { get; init; }

        /// <summary>取り消されたとき、例外ではなく Cancelled の結果を返すか。実際の gRPC 呼び出しと同じ動き。</summary>
        public bool ReportsCancellationAsResult { get; init; }

        public string? LastBaseUrl { get; private set; }

        public async Task<ActionExecutionResult> ExecuteAsync(
            string baseUrl,
            ActionExecutionRequest request,
            CancellationToken cancellationToken)
        {
            LastBaseUrl = baseUrl;
            CallCount++;
            if (Delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(Delay, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ReportsCancellationAsResult)
                {
                    return new ActionExecutionResult { Success = false, ErrorCode = "Cancelled" };
                }
            }

            if (Results is { Count: > 0 })
            {
                var index = Math.Min(CallCount - 1, Results.Count - 1);
                return Results[index];
            }

            return Result;
        }
    }
}
