using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Statevia.Core.Engine.Scheduler;
using Statevia.Runtime.Configuration;
using Statevia.Runtime.Services;
using Statevia.Service.Api.Application.Actions.Execution;
using Statevia.Service.Api.Configuration;
using Statevia.Service.Api.Hosting;
using Statevia.Service.Api.Services;

namespace Statevia.Service.Api.Tests.Hosting;

/// <summary>Options 分類 A（Validate / ValidateOnStart）の境界値テスト。</summary>
public sealed class OptionsValidationTests
{
    /// <summary>既定構成では Options 解決が成功する。</summary>
    [Fact]
    public void AddStateviaServiceApi_DefaultOptions_ResolveSuccessfully()
    {
        // Arrange
        using var provider = CreateProvider();

        // Act
        var projection = provider.GetRequiredService<IOptions<ExecutionProjectionQueueOptions>>().Value;
        var policy = provider.GetRequiredService<IOptions<ExecutionPolicyOptions>>().Value;
        var actionHost = provider.GetRequiredService<IOptions<ActionHostClientOptions>>().Value;
        var jwt = provider.GetRequiredService<IOptions<JwtAuthOptions>>().Value;

        // Assert
        Assert.True(projection.MaxGlobalQueueSize >= 1);
        Assert.InRange(
            policy.Sandbox.Docker.DefaultTimeoutSeconds,
            DockerSandboxOptions.MinDefaultTimeoutSeconds,
            DockerSandboxOptions.MaxDefaultTimeoutSeconds);
        Assert.Null(actionHost.BaseUrl);
        Assert.Empty(actionHost.Endpoints);
        Assert.False(string.IsNullOrWhiteSpace(jwt.SigningKey));
        var worker = provider.GetRequiredService<IOptions<WorkerRuntimeOptions>>().Value;
        Assert.Equal(WorkerRuntimeOptions.MinMaxConcurrency, worker.MaxConcurrency);
        Assert.Equal(WorkerRuntimeOptions.MinCancelConcurrency, worker.CancelConcurrency);
        Assert.Equal(4, worker.ActionParallelism);
        Assert.Equal(TimeSpan.FromMinutes(10), worker.NoProgressTimeout);
        Assert.Equal(20, worker.MaxAttempts);
        Assert.Equal(TimeSpan.FromMinutes(5), worker.DrainTimeout);
    }

    /// <summary>Worker MaxConcurrency が 0 だと Options 解決で失敗する。</summary>
    [Fact]
    public void WorkerRuntimeOptions_WhenMaxConcurrencyZero_Throws()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:Runtime:Worker:MaxConcurrency"] = "0"
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<WorkerRuntimeOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("MaxConcurrency", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Worker MaxConcurrency が上限超過だと Options 解決で失敗する。</summary>
    [Fact]
    public void WorkerRuntimeOptions_WhenMaxConcurrencyAboveMax_Throws()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:Runtime:Worker:MaxConcurrency"] = "65"
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<WorkerRuntimeOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("MaxConcurrency", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Worker MaxConcurrency に 4 をバインドできる。</summary>
    [Fact]
    public void WorkerRuntimeOptions_WhenMaxConcurrencyFour_Binds()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:Runtime:Worker:MaxConcurrency"] = "4"
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var worker = provider.GetRequiredService<IOptions<WorkerRuntimeOptions>>().Value;

        // Assert
        Assert.Equal(4, worker.MaxConcurrency);
    }

    /// <summary>Worker ActionParallelism が範囲（1〜64）の外だと、Worker ホストの起動が検証の失敗で止まる。</summary>
    /// <param name="actionParallelism">設定する Action の並列枠。</param>
    [Theory]
    [InlineData("-1")]
    [InlineData("0")]
    [InlineData("65")]
    public async Task AddStateviaWorkerHost_WhenActionParallelismOutOfRange_HostStartFails(string actionParallelism)
    {
        // Arrange
        var builder = new HostBuilder()
            .UseEnvironment(Environments.Development)
            .ConfigureServices(services => services.AddStateviaWorkerHost(BuildValidConfiguration(
                new Dictionary<string, string?>
                {
                    ["Statevia:Runtime:Worker:ActionParallelism"] = actionParallelism
                })));

        // Act（ホストの停止の猶予を決めるときに Worker の設定を読むので、組み立ての時点で止まる）
        var exception = await Assert.ThrowsAsync<OptionsValidationException>(async () =>
        {
            using var host = builder.Build();
            await host.StartAsync();
        });

        // Assert
        Assert.Contains("ActionParallelism", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Engine のスケジューラが同時に動かす数は、Worker を動かすプロセスでは ActionParallelism、
    /// 設定が無いときと Worker を動かさないプロセスでは 4 になる。MaxConcurrency の値には影響されない。
    /// </summary>
    /// <param name="actionParallelism">設定する Action の並列枠。null は未設定。</param>
    /// <param name="enableWorker">プロセス内 Worker を動かすか。</param>
    /// <param name="expected">同時に動く処理の数。</param>
    [Theory]
    [InlineData("1", "true", 1)]
    [InlineData("7", "true", 7)]
    [InlineData("64", "true", 64)]
    [InlineData(null, "true", 4)]
    [InlineData("7", "false", 4)]
    public async Task AddStateviaServiceApi_ActionParallelism_LimitsEngineScheduler(
        string? actionParallelism, string enableWorker, int expected)
    {
        // Arrange
        using var provider = CreateProvider(new Dictionary<string, string?>
        {
            ["Statevia:Runtime:EnableInProcessWorker"] = enableWorker,
            ["Statevia:Runtime:Worker:MaxConcurrency"] = "9",
            ["Statevia:Runtime:Worker:ActionParallelism"] = actionParallelism
        });
        var scheduler = provider.GetRequiredService<IScheduler>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;

        // Act（枠が空いていれば RunAsync は処理の最初の await まで同期で進むので、呼び終えた時点の数が枠になる）
        var tasks = Enumerable.Range(0, expected + 3)
            .Select(_ => scheduler.RunAsync(async _ =>
            {
                Interlocked.Increment(ref started);
                await release.Task;
                return 0;
            }))
            .ToArray();
        var startedBeforeRelease = Volatile.Read(ref started);
        release.SetResult();
        await Task.WhenAll(tasks);

        // Assert
        Assert.Equal(expected, startedBeforeRelease);
        Assert.Equal(expected + 3, started);
    }

    /// <summary>Worker MaxAttempts が 0 だと Options 解決で失敗する。</summary>
    [Fact]
    public void WorkerRuntimeOptions_WhenMaxAttemptsZero_Throws()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:Runtime:Worker:MaxAttempts"] = "0"
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<WorkerRuntimeOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("MaxAttempts", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>復元を続けてよい回数が範囲（1〜1000）の外だと、Options の解決で失敗する。</summary>
    /// <param name="value">設定する回数。</param>
    [Theory]
    [InlineData("0")]
    [InlineData("1001")]
    public void WorkerRuntimeOptions_WhenMaxConsecutiveRestoresOutOfRange_Throws(string value)
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:Runtime:Worker:MaxConsecutiveRestores"] = value
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<WorkerRuntimeOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("MaxConsecutiveRestores", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Worker に設定した復元の上限が、復元を数える処理の設定へ渡る。</summary>
    [Fact]
    public void ExecutionRestoreOptions_UsesWorkerSetting()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:Runtime:Worker:MaxConsecutiveRestores"] = "7"
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var restore = provider.GetRequiredService<IOptions<Statevia.Core.Application.Configuration.ExecutionRestoreOptions>>().Value;

        // Assert
        Assert.Equal(7, restore.MaxConsecutiveRestores);
    }

    /// <summary>Worker DrainTimeout が負の値か 1 時間を超えると Options 解決で失敗する。</summary>
    /// <param name="drainTimeout">設定するドレインの上限時間。</param>
    [Theory]
    [InlineData("-00:00:01")]
    [InlineData("01:00:01")]
    public void WorkerRuntimeOptions_WhenDrainTimeoutOutOfRange_Throws(string drainTimeout)
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:Runtime:Worker:DrainTimeout"] = drainTimeout
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<WorkerRuntimeOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("DrainTimeout", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Worker DrainTimeout に境界の 0（待たない）と 1 時間をバインドできる。</summary>
    /// <param name="drainTimeout">設定するドレインの上限時間。</param>
    [Theory]
    [InlineData("00:00:00")]
    [InlineData("01:00:00")]
    public void WorkerRuntimeOptions_WhenDrainTimeoutAtBoundary_Binds(string drainTimeout)
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:Runtime:Worker:DrainTimeout"] = drainTimeout
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var worker = provider.GetRequiredService<IOptions<WorkerRuntimeOptions>>().Value;

        // Assert
        Assert.Equal(TimeSpan.Parse(drainTimeout, System.Globalization.CultureInfo.InvariantCulture), worker.DrainTimeout);
    }

    /// <summary>Docker DefaultTimeoutSeconds が下限未満だと Options 解決で失敗する。</summary>
    [Fact]
    public void ExecutionPolicyOptions_WhenDefaultTimeoutSecondsBelowMin_Throws()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:ExecutionPolicy:Sandbox:Docker:DefaultTimeoutSeconds"] = "9"
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<ExecutionPolicyOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("DefaultTimeoutSeconds", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Sandbox TimeoutSeconds が下限未満だと Options 解決で失敗する。</summary>
    [Fact]
    public void ExecutionPolicyOptions_WhenSandboxTimeoutSecondsBelowMin_Throws()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:ExecutionPolicy:Sandbox:TimeoutSeconds"] = "9"
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<ExecutionPolicyOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("TimeoutSeconds", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Docker DefaultTimeoutSeconds が上限超過だと Options 解決で失敗する。</summary>
    [Fact]
    public void ExecutionPolicyOptions_WhenDefaultTimeoutSecondsAboveMax_Throws()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:ExecutionPolicy:Sandbox:Docker:DefaultTimeoutSeconds"] = "3601"
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<ExecutionPolicyOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("DefaultTimeoutSeconds", ex.Message, StringComparison.Ordinal);
        Assert.Contains(
            DockerSandboxOptions.MaxDefaultTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ex.Message,
            StringComparison.Ordinal);
    }

    /// <summary>Docker GrpcPort が well-known 帯だと Options 解決で失敗する。</summary>
    [Fact]
    public void ExecutionPolicyOptions_WhenGrpcPortBelowMin_Throws()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:ExecutionPolicy:Sandbox:Docker:GrpcPort"] = "80"
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<ExecutionPolicyOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("GrpcPort", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Docker NetworkMode none は起動時検証で拒否する。</summary>
    [Fact]
    public void ExecutionPolicyOptions_WhenNetworkModeNone_Throws()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:ExecutionPolicy:Sandbox:Docker:NetworkMode"] = "none"
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<ExecutionPolicyOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("NetworkMode", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Sandbox MemoryLimitMiB が運用下限未満だと Options 解決で失敗する。</summary>
    [Fact]
    public void ExecutionPolicyOptions_WhenMemoryLimitBelowMin_Throws()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:ExecutionPolicy:Sandbox:MemoryLimitMiB"] = "63"
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<ExecutionPolicyOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("MemoryLimitMiB", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Sandbox CpuLimit が運用下限未満だと Options 解決で失敗する。</summary>
    [Fact]
    public void ExecutionPolicyOptions_WhenCpuLimitBelowMin_Throws()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:ExecutionPolicy:Sandbox:CpuLimit"] = "0.1"
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<ExecutionPolicyOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("CpuLimit", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Sandbox MemoryLimitMiB が上限超過だと Options 解決で失敗する。</summary>
    [Fact]
    public void ExecutionPolicyOptions_WhenMemoryLimitAboveMax_Throws()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:ExecutionPolicy:Sandbox:MemoryLimitMiB"] = "8193"
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<ExecutionPolicyOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("MemoryLimitMiB", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Sandbox CpuLimit が上限超過だと Options 解決で失敗する。</summary>
    [Fact]
    public void ExecutionPolicyOptions_WhenCpuLimitAboveMax_Throws()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:ExecutionPolicy:Sandbox:CpuLimit"] = "8.1"
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<ExecutionPolicyOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("CpuLimit", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>ActionHost BaseUrl が相対 URI だと失敗する。</summary>
    [Fact]
    public void ActionHostClientOptions_WhenBaseUrlRelative_Throws()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:ActionHost:BaseUrl"] = "localhost:5001"
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<ActionHostClientOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("BaseUrl", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("localhost:5001", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>ActionHost BaseUrl だけならプールは 1 件で起動する。</summary>
    [Fact]
    public void ActionHostClientOptions_WhenOnlyBaseUrl_ResolvesSingleEndpoint()
    {
        // Arrange
        using var provider = CreateProvider(new Dictionary<string, string?>
        {
            ["Statevia:ActionHost:BaseUrl"] = "http://localhost:5001"
        });

        // Act
        var options = provider.GetRequiredService<IOptions<ActionHostClientOptions>>().Value;

        // Assert
        Assert.Equal(["http://localhost:5001"], options.ResolveEndpoints());
    }

    /// <summary>ActionHost Endpoints が複数の絶対 URI ならその一覧をプールにする。</summary>
    [Fact]
    public void ActionHostClientOptions_WhenEndpointsAreAbsolute_ResolvesAll()
    {
        // Arrange
        using var provider = CreateProvider(new Dictionary<string, string?>
        {
            ["Statevia:ActionHost:Endpoints:0"] = "http://localhost:5001",
            ["Statevia:ActionHost:Endpoints:1"] = "https://action-host-b:5001"
        });

        // Act
        var options = provider.GetRequiredService<IOptions<ActionHostClientOptions>>().Value;

        // Assert
        Assert.Equal(
            ["http://localhost:5001", "https://action-host-b:5001"],
            options.ResolveEndpoints());
    }

    /// <summary>BaseUrl と Endpoints の併記は起動失敗にし、URI はメッセージに出さない。</summary>
    [Fact]
    public void ActionHostClientOptions_WhenBaseUrlAndEndpointsBothSet_ThrowsWithoutUri()
    {
        // Arrange
        const string baseUrl = "http://localhost:5001";
        const string endpoint = "http://localhost:5002";
        using var provider = CreateProvider(new Dictionary<string, string?>
        {
            ["Statevia:ActionHost:BaseUrl"] = baseUrl,
            ["Statevia:ActionHost:Endpoints:0"] = endpoint
        });

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<ActionHostClientOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("must not both be set", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(baseUrl, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(endpoint, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Endpoints の不正 URI は起動失敗にし、値はメッセージに出さない。</summary>
    [Fact]
    public void ActionHostClientOptions_WhenEndpointIsRelative_ThrowsWithoutUri()
    {
        // Arrange
        const string endpoint = "localhost:5002";
        using var provider = CreateProvider(new Dictionary<string, string?>
        {
            ["Statevia:ActionHost:Endpoints:0"] = endpoint
        });

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<ActionHostClientOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("Endpoints", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(endpoint, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Retry MaxDelayMs が BaseDelayMs 未満だと失敗する。</summary>
    [Fact]
    public void EventDeliveryRetryOptions_WhenMaxDelayLessThanBase_Throws()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["EventDelivery:Retry:BaseDelayMs"] = "100",
            ["EventDelivery:Retry:MaxDelayMs"] = "10"
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () => _ = provider
            .GetRequiredService<IOptions<Statevia.Core.Application.Configuration.EventDeliveryRetryOptions>>()
            .Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("MaxDelayMs", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>JWT AccessTokenLifetimeMinutes が 0 以下だと失敗する。</summary>
    [Fact]
    public void JwtAuthOptions_WhenLifetimeMinutesInvalid_Throws()
    {
        // Arrange
        using var provider = CreateProvider(new Dictionary<string, string?>
        {
            ["Auth:Jwt:AccessTokenLifetimeMinutes"] = "0"
        });

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<JwtAuthOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("AccessTokenLifetimeMinutes", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>JWT SigningKey が空文字だと失敗する（未設定時のプロパティ既定値とは別契約）。</summary>
    [Fact]
    public void JwtAuthOptions_WhenSigningKeyEmpty_Throws()
    {
        // Arrange
        using var provider = CreateProvider(new Dictionary<string, string?>
        {
            ["Auth:Jwt:SigningKey"] = ""
        });

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<JwtAuthOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains("SigningKey", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Development では既定 SigningKey で起動検証が成功する。</summary>
    [Fact]
    public void JwtAuthOptions_WhenDevelopmentAndDefaultSigningKey_Resolves()
    {
        // Arrange
        using var provider = CreateProvider(environmentName: Environments.Development);

        // Act
        var jwt = provider.GetRequiredService<IOptions<JwtAuthOptions>>().Value;

        // Assert
        Assert.Equal(JwtAuthOptions.DevelopmentSigningKey, jwt.SigningKey);
    }

    /// <summary>Production / Staging では既定 SigningKey で起動検証が失敗し、メッセージに鍵値を出さない。</summary>
    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void JwtAuthOptions_WhenRestrictedEnvironmentAndDefaultSigningKey_Throws(string environmentName)
    {
        // Arrange
        using var provider = CreateProvider(environmentName: environmentName);

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<JwtAuthOptions>>().Value;

        // Assert
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains(JwtAuthOptions.RestrictedEnvironmentSigningKeyMessage, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(JwtAuthOptions.DevelopmentSigningKey, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Production / Staging では 32 文字未満の SigningKey で起動検証が失敗する。</summary>
    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void JwtAuthOptions_WhenRestrictedEnvironmentAndShortSigningKey_Throws(string environmentName)
    {
        // Arrange
        const string shortKey = "abcdefghijklmnopqrstuvwxyz12345";
        using var provider = CreateProvider(
            new Dictionary<string, string?>
            {
                ["Auth:Jwt:SigningKey"] = shortKey
            },
            environmentName);

        // Act
        var act = () => _ = provider.GetRequiredService<IOptions<JwtAuthOptions>>().Value;

        // Assert
        Assert.Equal(JwtAuthOptions.MinSigningKeyLength - 1, shortKey.Length);
        var ex = Assert.Throws<OptionsValidationException>(act);
        Assert.Contains(JwtAuthOptions.RestrictedEnvironmentSigningKeyMessage, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(shortKey, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Production / Staging では既定以外かつ 32 文字以上なら成功する。</summary>
    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void JwtAuthOptions_WhenRestrictedEnvironmentAndCustomLongSigningKey_Resolves(string environmentName)
    {
        // Arrange
        const string customKey = "test-signing-key-at-least-32-bytes-long!!";
        using var provider = CreateProvider(
            new Dictionary<string, string?>
            {
                ["Auth:Jwt:SigningKey"] = customKey
            },
            environmentName);

        // Act
        var jwt = provider.GetRequiredService<IOptions<JwtAuthOptions>>().Value;

        // Assert
        Assert.True(customKey.Length >= JwtAuthOptions.MinSigningKeyLength);
        Assert.Equal(customKey, jwt.SigningKey);
    }

    /// <summary>Development の Service API はマスター鍵未設定でも起動検証が成功する。</summary>
    [Fact]
    public void SecretProtectionOptions_WhenDevelopmentAndKeyUnset_StartupValidationSucceeds()
    {
        // Arrange
        using var provider = CreateProvider(environmentName: Environments.Development);

        // Act
        var exception = Record.Exception(ValidateOnStart);

        // Assert
        Assert.Null(exception);

        void ValidateOnStart()
        {
            foreach (var validator in provider.GetServices<IStartupValidator>())
                validator.Validate();
        }
    }

    /// <summary>Production の Service API はマスター鍵未設定で起動検証が失敗し、開発用鍵を出さない。</summary>
    [Fact]
    public void SecretProtectionOptions_WhenProductionAndKeyUnset_StartupValidationFails()
    {
        // Arrange
        using var provider = CreateProvider(
            new Dictionary<string, string?>
            {
                ["Auth:Jwt:SigningKey"] = "test-signing-key-at-least-32-bytes-long!!"
            },
            Environments.Production);

        // Act
        var exception = Assert.Throws<OptionsValidationException>(ValidateOnStart);

        // Assert
        Assert.Contains(SecretProtectionOptions.RestrictedEnvironmentKeyMessage, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretProtectionOptions.DevelopmentKeyAscii, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(SecretProtectionOptions.DevelopmentKeyBase64, exception.ToString(), StringComparison.Ordinal);

        void ValidateOnStart()
        {
            foreach (var validator in provider.GetServices<IStartupValidator>())
                validator.Validate();
        }
    }

    /// <summary>Production の Service API は開発用鍵で起動検証が失敗し、鍵の値を出さない。</summary>
    [Fact]
    public void SecretProtectionOptions_WhenProductionAndDevelopmentKey_StartupValidationFails()
    {
        // Arrange
        using var provider = CreateProvider(
            new Dictionary<string, string?>
            {
                ["Auth:Jwt:SigningKey"] = "test-signing-key-at-least-32-bytes-long!!",
                [$"{SecretProtectionOptions.SectionName}:EncryptionKey"] = SecretProtectionOptions.DevelopmentKeyBase64
            },
            Environments.Production);

        // Act
        var exception = Assert.Throws<OptionsValidationException>(ValidateOnStart);

        // Assert
        Assert.Contains(SecretProtectionOptions.RestrictedEnvironmentKeyMessage, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretProtectionOptions.DevelopmentKeyAscii, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(SecretProtectionOptions.DevelopmentKeyBase64, exception.ToString(), StringComparison.Ordinal);

        void ValidateOnStart()
        {
            foreach (var validator in provider.GetServices<IStartupValidator>())
                validator.Validate();
        }
    }

    /// <summary>Staging の Service API はマスター鍵未設定で起動検証が失敗する。</summary>
    [Fact]
    public void SecretProtectionOptions_WhenStagingAndKeyUnset_StartupValidationFails()
    {
        // Arrange
        using var provider = CreateProvider(
            new Dictionary<string, string?>
            {
                ["Auth:Jwt:SigningKey"] = "test-signing-key-at-least-32-bytes-long!!"
            },
            Environments.Staging);

        // Act
        var exception = Assert.Throws<OptionsValidationException>(ValidateOnStart);

        // Assert
        Assert.Contains(SecretProtectionOptions.RestrictedEnvironmentKeyMessage, exception.Message, StringComparison.Ordinal);

        void ValidateOnStart()
        {
            foreach (var validator in provider.GetServices<IStartupValidator>())
                validator.Validate();
        }
    }

    /// <summary>ValidateOnStart 登録により主要 Options が起動検証対象になる。</summary>
    [Fact]
    public void AddStateviaServiceApi_RegistersValidateOnStartForCriticalOptions()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration());

        // Act / Assert
        Assert.Contains(
            services,
            d => d.ServiceType.IsGenericType
                && d.ServiceType.GetGenericTypeDefinition() == typeof(IValidateOptions<>)
                && d.ServiceType.GenericTypeArguments[0] == typeof(ExecutionProjectionQueueOptions));
        Assert.Contains(
            services,
            d => d.ServiceType.IsGenericType
                && d.ServiceType.GetGenericTypeDefinition() == typeof(IValidateOptions<>)
                && d.ServiceType.GenericTypeArguments[0] == typeof(ExecutionPolicyOptions));
        Assert.Contains(
            services,
            d => d.ServiceType.IsGenericType
                && d.ServiceType.GetGenericTypeDefinition() == typeof(IValidateOptions<>)
                && d.ServiceType.GenericTypeArguments[0] == typeof(JwtAuthOptions));
        Assert.Contains(
            services,
            d => d.ServiceType.IsGenericType
                && d.ServiceType.GetGenericTypeDefinition() == typeof(IValidateOptions<>)
                && d.ServiceType.GenericTypeArguments[0] == typeof(RuntimeOptions));
        Assert.Contains(
            services,
            d => d.ServiceType.IsGenericType
                && d.ServiceType.GetGenericTypeDefinition() == typeof(IValidateOptions<>)
                && d.ServiceType.GenericTypeArguments[0] == typeof(WorkerRuntimeOptions));
    }

    /// <summary>Runtime フラグ Off のときプロセス内 Worker / Scheduler を登録しない。</summary>
    [Fact]
    public void AddStateviaServiceApi_DisablesInProcessRuntime_WhenFlagsAreFalse()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaServiceApi(BuildValidConfiguration(new Dictionary<string, string?>
        {
            ["Statevia:Runtime:EnableInProcessWorker"] = "false",
            ["Statevia:Runtime:EnableInProcessDelayWaitScheduler"] = "false",
            ["Statevia:Runtime:EnableInProcessOwnershipRecovery"] = "false",
            ["Statevia:Runtime:EnableInProcessScheduleDispatcher"] = "false",
            ["Statevia:Runtime:EnableInProcessCommandDedupPurge"] = "false"
        }));

        // Act / Assert
        Assert.DoesNotContain(
            services,
            d => d.ImplementationType == typeof(ExecutionWorkItemWorkerHostedService));
        Assert.DoesNotContain(
            services,
            d => d.ImplementationType == typeof(DelayWaitSchedulerHostedService));
        Assert.DoesNotContain(
            services,
            d => d.ImplementationType == typeof(ExecutionOwnershipRecoveryHostedService));
        Assert.DoesNotContain(
            services,
            d => d.ImplementationType == typeof(ExecutionScheduleDispatcherHostedService));
        Assert.DoesNotContain(
            services,
            d => d.ImplementationType == typeof(CommandDedupPurgeHostedService));
    }

    /// <summary>
    /// Worker ホストは、投影キュー → Engine の通知ハンドラの登録役 → Worker の順にホストサービスを登録する
    /// （起動はこの順、停止は逆順。Worker が実行を始める前にハンドラがそろい、止めるときは Worker が先に止まる）。
    /// </summary>
    [Fact]
    public void AddStateviaWorkerHost_RegistersEngineHandlerRegistrationBetweenProjectionQueueAndWorker()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddStateviaWorkerHost(BuildValidConfiguration());

        // Assert
        var descriptors = services.ToList();
        // 投影キューのホストサービスはファクトリで登録するので、型が分かるシングルトンの登録の位置で比べる（直後に並ぶ）。
        var queueIndex = descriptors.FindIndex(d => d.ServiceType == typeof(ExecutionProjectionUpdateQueueService));
        var registrarIndex = descriptors.FindIndex(d =>
            d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(EngineHandlerRegistrationService));
        var workerIndex = descriptors.FindIndex(d =>
            d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(ExecutionWorkItemWorkerHostedService));
        Assert.True(queueIndex >= 0 && registrarIndex > queueIndex && workerIndex > registrarIndex,
            $"queue={queueIndex}, registrar={registrarIndex}, worker={workerIndex}");
    }

    /// <summary>Worker ホストは実行系のみで API 向けサービスを登録しない。</summary>
    [Fact]
    public void AddStateviaWorkerHost_RegistersExecutionRuntimeWithoutApiHost()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaWorkerHost(BuildValidConfiguration());

        // Act / Assert
        Assert.Contains(
            services,
            d => d.ImplementationType == typeof(ExecutionWorkItemWorkerHostedService));
        Assert.DoesNotContain(
            services,
            d => d.ImplementationType == typeof(DelayWaitSchedulerHostedService));
        Assert.DoesNotContain(
            services,
            d => d.ImplementationType == typeof(ExecutionOwnershipRecoveryHostedService));
        Assert.DoesNotContain(
            services,
            d => d.ImplementationType == typeof(ExecutionScheduleDispatcherHostedService));
        Assert.DoesNotContain(
            services,
            d => d.ImplementationType == typeof(CommandDedupPurgeHostedService));
        Assert.DoesNotContain(
            services,
            d => d.ServiceType == typeof(Statevia.Service.Api.Services.IAuthService));
        Assert.DoesNotContain(
            services,
            d => d.ImplementationType == typeof(TenantBootstrapHostedService));
        Assert.DoesNotContain(
            services,
            d => d.ServiceType == typeof(Statevia.Infrastructure.Security.JwtTokenService));
        Assert.DoesNotContain(
            services,
            d => d.ServiceType.IsGenericType
                && d.ServiceType.GetGenericTypeDefinition() == typeof(IValidateOptions<>)
                && d.ServiceType.GenericTypeArguments[0] == typeof(JwtAuthOptions));
    }

    /// <summary>
    /// 専用 Worker は Production でも開発既定 JWT 鍵で起動検証しない（ASP.NET イメージ既定が Production）。
    /// </summary>
    [Fact]
    public void AddStateviaWorkerHost_WhenProductionAndDefaultSigningKey_StartupValidationSucceeds()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new JwtTestHostEnvironment(Environments.Production));
        services.AddStateviaWorkerHost(BuildValidConfiguration(new Dictionary<string, string?>
        {
            [$"{SecretProtectionOptions.SectionName}:EncryptionKey"] = Convert.ToBase64String(new byte[32])
        }));
        using var provider = services.BuildServiceProvider();

        // Act
        var act = () =>
        {
            foreach (var validator in provider.GetServices<IStartupValidator>())
                validator.Validate();
        };

        // Assert
        var exception = Record.Exception(act);
        Assert.Null(exception);
        Assert.Null(provider.GetService<Statevia.Infrastructure.Security.JwtTokenService>());
    }

    /// <summary>Production の専用 Worker はマスター鍵未設定で起動検証が失敗し、鍵の値を出さない。</summary>
    [Fact]
    public void AddStateviaWorkerHost_WhenProductionAndKeyUnset_StartupValidationFails()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new JwtTestHostEnvironment(Environments.Production));
        services.AddStateviaWorkerHost(BuildValidConfiguration());
        using var provider = services.BuildServiceProvider();

        // Act
        var exception = Assert.Throws<OptionsValidationException>(() =>
        {
            foreach (var validator in provider.GetServices<IStartupValidator>())
                validator.Validate();
        });

        // Assert
        Assert.Contains(SecretProtectionOptions.RestrictedEnvironmentKeyMessage, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretProtectionOptions.DevelopmentKeyAscii, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(SecretProtectionOptions.DevelopmentKeyBase64, exception.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Development の専用 Worker はマスター鍵未設定でも起動検証が成功する。</summary>
    [Fact]
    public void AddStateviaWorkerHost_WhenDevelopmentAndKeyUnset_StartupValidationSucceeds()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new JwtTestHostEnvironment(Environments.Development));
        services.AddStateviaWorkerHost(BuildValidConfiguration());
        using var provider = services.BuildServiceProvider();

        // Act
        var exception = Record.Exception(() =>
        {
            foreach (var validator in provider.GetServices<IStartupValidator>())
                validator.Validate();
        });

        // Assert
        Assert.Null(exception);
    }

    /// <summary>
    /// Options 解決用のプロバイダを構築する。JWT の環境別検証は <see cref="IHostEnvironment"/> に依存する。
    /// </summary>
    private static ServiceProvider CreateProvider(
        IReadOnlyDictionary<string, string?>? overrides = null,
        string environmentName = "Development")
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new JwtTestHostEnvironment(environmentName));
        services.AddStateviaServiceApi(BuildValidConfiguration(overrides));
        return services.BuildServiceProvider();
    }

    private static IConfiguration BuildValidConfiguration(IReadOnlyDictionary<string, string?>? overrides = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=test;Username=u;Password=p",
            ["ExecutionProjectionQueue:MaxGlobalQueueSize"] = "100",
            ["ExecutionProjectionQueue:ProjectionFlushDebounceMs"] = "50",
            ["EventDelivery:Retry:MaxAttempts"] = "3",
            ["EventDelivery:Retry:BaseDelayMs"] = "10",
            ["EventDelivery:Retry:MaxDelayMs"] = "100",
            ["EventDelivery:Retry:MaxTotalBackoffMs"] = "1000",
            ["EventDelivery:Retry:SerializablePersistenceMaxAttempts"] = "3"
        };

        if (overrides is not null)
        {
            foreach (var (key, value) in overrides)
            {
                values[key] = value;
            }
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    /// <summary>JWT Options 検証テスト用のホスト環境。</summary>
    /// <param name="environmentName">ホスト環境名。</param>
    private sealed class JwtTestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;

        public string ApplicationName { get; set; } = "Statevia.Service.Api.Tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
