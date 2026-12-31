using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Scheduling;
using Statevia.Infrastructure.Persistence;
using Statevia.Runtime.DependencyInjection;
using Statevia.Runtime.Services;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>Runtime DI 拡張の薄い登録テスト（Runtime カバレッジ用）。</summary>
public sealed class RuntimeServiceCollectionExtensionsTests
{
    /// <summary>scheduler / worker hosted service が ServiceDescriptor として登録される。</summary>
    [Fact]
    public void AddRuntimeHostedServices_RegistersExpectedBackgroundServiceDescriptors()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddStateviaRuntimeSchedulers();
        services.AddStateviaRuntimeWorkerHostedService();
        services.AddStateviaRuntimeOptions(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Statevia:Runtime:WorkerEnabled"] = "true"
        }).Build());

        // Assert
        var hostedImplementations = services
            .Where(descriptor => descriptor.ServiceType == typeof(IHostedService))
            .Select(descriptor => descriptor.ImplementationType)
            .ToList();
        Assert.Contains(typeof(DelayWaitSchedulerHostedService), hostedImplementations);
        Assert.Contains(typeof(ExecutionOwnershipRecoveryHostedService), hostedImplementations);
        Assert.Contains(typeof(ExecutionScheduleDispatcherHostedService), hostedImplementations);
        Assert.Contains(typeof(CommandDedupPurgeHostedService), hostedImplementations);
        Assert.Contains(typeof(ExecutionWorkItemWorkerHostedService), hostedImplementations);
    }

    /// <summary>Worker を登録すると、既定のドレインの上限時間（5 分）に 50 秒を足した値がホストの停止の猶予になる。</summary>
    [Fact]
    public void AddStateviaRuntimeWorkerHostedService_WithDefaultDrainTimeout_ExtendsHostShutdownTimeout()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaRuntimeOptions(new ConfigurationBuilder().Build());

        // Act
        services.AddStateviaRuntimeWorkerHostedService();
        using var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IOptions<HostOptions>>().Value;

        // Assert
        Assert.Equal(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(50), host.ShutdownTimeout);
    }

    /// <summary>ドレインの上限時間を変えると、ホストの停止の猶予もそれに合わせて延びる。</summary>
    [Fact]
    public void AddStateviaRuntimeWorkerHostedService_WithLongerDrainTimeout_FollowsDrainTimeout()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaRuntimeOptions(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Statevia:Runtime:Worker:DrainTimeout"] = "00:20:00"
        }).Build());

        // Act
        services.AddStateviaRuntimeWorkerHostedService();
        using var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IOptions<HostOptions>>().Value;

        // Assert
        Assert.Equal(TimeSpan.FromMinutes(20) + TimeSpan.FromSeconds(50), host.ShutdownTimeout);
    }

    /// <summary>運用者がドレインより長い停止の猶予を設定していれば、その値を残す（Worker の登録より後に設定しても縮めない）。</summary>
    [Fact]
    public void AddStateviaRuntimeWorkerHostedService_WhenHostShutdownTimeoutAlreadyLonger_KeepsConfiguredValue()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaRuntimeOptions(new ConfigurationBuilder().Build());
        services.AddStateviaRuntimeWorkerHostedService();

        // Act
        services.Configure<HostOptions>(static options => options.ShutdownTimeout = TimeSpan.FromMinutes(15));
        using var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IOptions<HostOptions>>().Value;

        // Assert
        Assert.Equal(TimeSpan.FromMinutes(15), host.ShutdownTimeout);
    }

    /// <summary>運用者がドレインより短い停止の猶予を設定していても、ドレインの上限時間 + 50 秒まで延ばす。</summary>
    [Fact]
    public void AddStateviaRuntimeWorkerHostedService_WhenHostShutdownTimeoutShorter_ExtendsToDrainTimeout()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddStateviaRuntimeOptions(new ConfigurationBuilder().Build());
        services.AddStateviaRuntimeWorkerHostedService();

        // Act
        services.Configure<HostOptions>(static options => options.ShutdownTimeout = TimeSpan.FromSeconds(10));
        using var provider = services.BuildServiceProvider();
        var host = provider.GetRequiredService<IOptions<HostOptions>>().Value;

        // Assert
        Assert.Equal(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(50), host.ShutdownTimeout);
    }

    /// <summary>AddStateviaSchedulerHost は Common（IIdGenerator）・Persistence・Scheduler を登録する。</summary>
    [Fact]
    public void AddStateviaSchedulerHost_WithConnectionString_RegistersSchedulers()
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=127.0.0.1;Database=statevia;Username=x;Password=y"
        }).Build();

        // Act
        services.AddStateviaSchedulerHost(configuration);

        // Assert
        var hostedImplementations = services
            .Where(descriptor => descriptor.ServiceType == typeof(IHostedService))
            .Select(descriptor => descriptor.ImplementationType)
            .ToList();
        Assert.Contains(typeof(DelayWaitSchedulerHostedService), hostedImplementations);
        Assert.Contains(typeof(ExecutionOwnershipRecoveryHostedService), hostedImplementations);
        Assert.Contains(typeof(ExecutionScheduleDispatcherHostedService), hostedImplementations);
        Assert.Contains(typeof(CommandDedupPurgeHostedService), hostedImplementations);
        Assert.Contains(services, static descriptor => descriptor.ServiceType == typeof(IIdGenerator));
        var tenantAccessor = Assert.Single(services, static descriptor => descriptor.ServiceType == typeof(ITenantContextAccessor));
        Assert.NotEqual(typeof(NullTenantContextAccessor), tenantAccessor.ImplementationType);
        Assert.IsNotType<NullTenantContextAccessor>(tenantAccessor.ImplementationInstance);
    }

    /// <summary>Sandbox の秒数が実効 Action タイムアウトになる。</summary>
    [Fact]
    public void AddStateviaRuntimeOptions_WhenSandboxTimeoutSet_UsesThatValue()
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Statevia:ExecutionPolicy:Sandbox:TimeoutSeconds"] = "30"
        }).Build();

        // Act
        services.AddStateviaRuntimeOptions(configuration);
        using var provider = services.BuildServiceProvider();
        var settings = provider.GetRequiredService<EffectiveActionTimeoutSettings>();

        // Assert
        Assert.True(settings.TryResolve(out var timeout));
        Assert.Equal(TimeSpan.FromSeconds(30), timeout);
    }

    /// <summary>Sandbox が無いときは Docker 既定秒数を使う。</summary>
    [Fact]
    public void AddStateviaRuntimeOptions_WhenSandboxTimeoutMissing_UsesDockerDefault()
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Statevia:ExecutionPolicy:Sandbox:Docker:DefaultTimeoutSeconds"] = "90"
        }).Build();

        // Act
        services.AddStateviaRuntimeOptions(configuration);
        using var provider = services.BuildServiceProvider();
        var settings = provider.GetRequiredService<EffectiveActionTimeoutSettings>();

        // Assert
        Assert.True(settings.TryResolve(out var timeout));
        Assert.Equal(TimeSpan.FromSeconds(90), timeout);
    }

    /// <summary>null 引数は ArgumentNullException になる。</summary>
    [Fact]
    public void AddRuntimeExtensions_NullArguments_Throw()
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();

        // Act + Assert
        Assert.Throws<ArgumentNullException>(
            () => RuntimeServiceCollectionExtensions.AddStateviaSchedulerHost(null!, configuration));
        Assert.Throws<ArgumentNullException>(() => services.AddStateviaSchedulerHost(null!));
        Assert.Throws<ArgumentNullException>(
            () => RuntimeServiceCollectionExtensions.AddStateviaRuntimeSchedulers(null!));
        Assert.Throws<ArgumentNullException>(
            () => RuntimeServiceCollectionExtensions.AddStateviaRuntimeWorkerHostedService(null!));
        Assert.Throws<ArgumentNullException>(
            () => RuntimeServiceCollectionExtensions.AddStateviaRuntimeOptions(null!, configuration));
        Assert.Throws<ArgumentNullException>(() => services.AddStateviaRuntimeOptions(null!));
    }

    /// <summary>設定済みの既定がデプロイ天井を超える構成は、テナント上限の Options の検証で失敗する（起動失敗）。</summary>
    [Fact]
    public void AddStateviaTenantLimits_WhenDefaultExceedsCeiling_FailsValidation()
    {
        // Arrange
        using var provider = BuildTenantLimitProvider(new Dictionary<string, string?>
        {
            ["Statevia:ExecutionPolicy:Sandbox:MemoryLimitMiB"] = "2048",
            ["Statevia:ExecutionPolicy:LimitCeiling:MemoryLimitMiB"] = "1024"
        });

        // Act
        var exception = Record.Exception(() => provider.GetRequiredService<IOptions<TenantLimitCeilingOptions>>().Value);

        // Assert
        var validation = Assert.IsType<OptionsValidationException>(exception);
        Assert.Contains(
            "Statevia:ExecutionPolicy:Sandbox:MemoryLimitMiB must not exceed Statevia:ExecutionPolicy:LimitCeiling:MemoryLimitMiB.",
            validation.Failures);
    }

    /// <summary>天井と既定の矛盾が無ければ、設定の値からデプロイ既定と天井を組む。</summary>
    [Fact]
    public void AddStateviaTenantLimits_WhenConsistent_BuildsDeploymentFromConfiguration()
    {
        // Arrange
        using var provider = BuildTenantLimitProvider(new Dictionary<string, string?>
        {
            ["Statevia:ExecutionPolicy:Sandbox:CpuLimit"] = "0.5",
            ["Statevia:ExecutionPolicy:Sandbox:Docker:DefaultTimeoutSeconds"] = "90",
            ["Statevia:ExecutionPolicy:LimitCeiling:CpuLimit"] = "2"
        });

        // Act
        var deployment = provider.GetRequiredService<TenantLimitDeployment>();

        // Assert
        Assert.Equal(new TenantLimitDeploymentValue(0.5m, 0.5m, 2m), deployment.For(TenantLimitCatalog.SandboxCpu));
        Assert.Equal(90m, deployment.For(TenantLimitCatalog.SandboxTimeoutSeconds).Default);
    }

    /// <summary>スナップショットは 1 つのインスタンスを、実効値の解決と hosted service の両方に登録する。</summary>
    [Fact]
    public void AddStateviaTenantLimits_RegistersSnapshotAsResolverAndHostedService()
    {
        // Arrange
        using var provider = BuildTenantLimitProvider([]);

        // Act
        var resolver = provider.GetRequiredService<ITenantLimitResolver>();
        var hostedServices = provider.GetServices<IHostedService>();

        // Assert
        var snapshot = Assert.IsType<TenantLimitSnapshot>(resolver);
        Assert.Contains(snapshot, hostedServices);
    }

    private static ServiceProvider BuildTenantLimitProvider(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddStateviaTenantLimits(configuration);
        return services.BuildServiceProvider();
    }
}
