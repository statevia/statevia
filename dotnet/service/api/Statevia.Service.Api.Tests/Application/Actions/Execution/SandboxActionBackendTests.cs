using Microsoft.Extensions.Options;
using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Service.Api.Application.Actions.Execution;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Application.Actions.Execution;

/// <summary>サンドボックス系 Backend（<see cref="ContainerActionBackend"/> / <see cref="WasmActionBackend"/>）の単体テスト。</summary>
public sealed class SandboxActionBackendTests
{
    /// <summary>Container Backend は Container 契約を公開する。</summary>
    [Fact]
    public void ContainerMetadata_ExposesContainerContract()
    {
        // Arrange
        var sut = new ContainerActionBackend([], CreateOptions(new SandboxOptions()), new FixedTenantLimitResolver());

        // Act / Assert
        Assert.Equal(ActionExecutionMode.Container, sut.Mode);
        Assert.Equal("container", sut.ProviderKey);
    }

    /// <summary>Wasm Backend は Wasm 契約を公開する。</summary>
    [Fact]
    public void WasmMetadata_ExposesWasmContract()
    {
        // Arrange
        var sut = new WasmActionBackend([], CreateOptions(new SandboxOptions()), new FixedTenantLimitResolver());

        // Act / Assert
        Assert.Equal(ActionExecutionMode.Wasm, sut.Mode);
        Assert.Equal("wasm", sut.ProviderKey);
    }

    /// <summary>Provider 未指定（既定）の Container 実行は SandboxRuntimeNotConfigured で失敗する。</summary>
    [Fact]
    public async Task Container_WhenProviderNotConfigured_ReturnsSandboxRuntimeNotConfigured()
    {
        // Arrange
        var sut = new ContainerActionBackend([], CreateOptions(new SandboxOptions()), new FixedTenantLimitResolver());

        // Act
        var result = await sut.ExecuteAsync(CreateInvocation(), CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("SandboxRuntimeNotConfigured", result.ErrorCode);
    }

    /// <summary>Provider 指定済みでも該当ランタイム未登録なら SandboxRuntimeNotConfigured。</summary>
    [Fact]
    public async Task Container_WhenRuntimeNotRegistered_ReturnsSandboxRuntimeNotConfigured()
    {
        // Arrange
        var sandbox = new SandboxOptions { ContainerProvider = "missing" };
        var sut = new ContainerActionBackend(
            [new RecordingSandboxRuntime("docker")],
            CreateOptions(sandbox),
            new FixedTenantLimitResolver());

        // Act
        var result = await sut.ExecuteAsync(CreateInvocation(), CancellationToken.None);

        // Assert
        Assert.False(result.Success);
        Assert.Equal("SandboxRuntimeNotConfigured", result.ErrorCode);
    }

    /// <summary>Container は設定された ProviderKey のランタイムへ入力・上限を渡して委譲する。</summary>
    [Fact]
    public async Task Container_WhenRuntimeConfigured_DelegatesWithRuntimeInputAndLimits()
    {
        // Arrange
        var runtime = new RecordingSandboxRuntime("docker");
        var sandbox = new SandboxOptions
        {
            ContainerProvider = "docker",
            CpuLimit = 0.5,
            MemoryLimitMiB = 256,
            TimeoutSeconds = 30,
        };
        var sut = new ContainerActionBackend([runtime], CreateOptions(sandbox), new FixedTenantLimitResolver());

        // Act
        var result = await sut.ExecuteAsync(CreateInvocation(runtimeInput: new { value = 1 }), CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.NotNull(runtime.LastRequest);
        Assert.NotNull(runtime.LastRequest!.Input);
        Assert.NotNull(runtime.LastLimits);
        Assert.Equal(0.5, runtime.LastLimits!.CpuLimit);
        Assert.Equal(256, runtime.LastLimits.MemoryLimitMiB);
        Assert.Equal(TimeSpan.FromSeconds(30), runtime.LastLimits.Timeout);
    }

    /// <summary>テナントにメモリ・CPU・タイムアウトの上書きがあれば、その開始には Sandbox 設定ではなく実効値を渡す。</summary>
    [Fact]
    public async Task Container_WhenTenantHasOverrides_PassesEffectiveValues()
    {
        // Arrange
        var runtime = new RecordingSandboxRuntime("docker");
        var limits = new FixedTenantLimitResolver();
        limits.SetOverride(ActionExecutionTestSupport.DefaultTenantId, TenantLimitCatalog.SandboxMemoryMiB, 512m);
        limits.SetOverride(ActionExecutionTestSupport.DefaultTenantId, TenantLimitCatalog.SandboxCpu, 1.5m);
        limits.SetOverride(ActionExecutionTestSupport.DefaultTenantId, TenantLimitCatalog.SandboxTimeoutSeconds, 120m);
        var sut = new ContainerActionBackend([runtime], CreateOptions(ConfiguredSandbox()), limits);

        // Act
        await sut.ExecuteAsync(CreateInvocation(), CancellationToken.None);

        // Assert
        Assert.Equal(new SandboxLimits(1.5, 512, TimeSpan.FromSeconds(120)), runtime.LastLimits);
    }

    /// <summary>別のテナントの上書きは効かず、上書きの無いテナントの開始は Sandbox 設定のまま。</summary>
    [Fact]
    public async Task Container_WhenOnlyOtherTenantHasOverrides_PassesSandboxOptions()
    {
        // Arrange
        var runtime = new RecordingSandboxRuntime("docker");
        var limits = new FixedTenantLimitResolver();
        limits.SetOverride(Guid.NewGuid(), TenantLimitCatalog.SandboxMemoryMiB, 512m);
        limits.SetOverride(Guid.NewGuid(), TenantLimitCatalog.SandboxTimeoutSeconds, 120m);
        var sut = new ContainerActionBackend([runtime], CreateOptions(ConfiguredSandbox()), limits);

        // Act
        await sut.ExecuteAsync(CreateInvocation(), CancellationToken.None);

        // Assert
        Assert.Equal(new SandboxLimits(0.5, 256, TimeSpan.FromSeconds(30)), runtime.LastLimits);
    }

    /// <summary>Sandbox 設定が無く天井キーだけがあるメモリと CPU は天井を渡し、設定の無いタイムアウトはランタイム既定のまま渡さない。</summary>
    [Fact]
    public async Task Container_WhenOnlyCeilingConfigured_PassesCeilingForMemoryAndCpu()
    {
        // Arrange
        var runtime = new RecordingSandboxRuntime("docker");
        var deployment = TenantLimitDeployment.Create(
            null,
            null,
            null,
            60,
            new TenantLimitCeilingOptions { MemoryLimitMiB = 1024, CpuLimit = 2m });
        var sut = new ContainerActionBackend(
            [runtime],
            CreateOptions(new SandboxOptions { ContainerProvider = "docker" }),
            new FixedTenantLimitResolver(deployment));

        // Act
        await sut.ExecuteAsync(CreateInvocation(), CancellationToken.None);

        // Assert
        Assert.Equal(new SandboxLimits(2.0, 1024, null), runtime.LastLimits);
    }

    /// <summary>制限は開始のたびに組む。上書きを変えても、それより前の開始に渡した制限は変わらない。</summary>
    [Fact]
    public async Task Container_WhenOverrideChangesBetweenStarts_KeepsEarlierStartLimits()
    {
        // Arrange
        var runtime = new RecordingSandboxRuntime("docker");
        var limits = new FixedTenantLimitResolver();
        limits.SetOverride(ActionExecutionTestSupport.DefaultTenantId, TenantLimitCatalog.SandboxTimeoutSeconds, 120m);
        var sut = new ContainerActionBackend([runtime], CreateOptions(ConfiguredSandbox()), limits);
        await sut.ExecuteAsync(CreateInvocation(), CancellationToken.None);

        // Act
        limits.SetOverride(ActionExecutionTestSupport.DefaultTenantId, TenantLimitCatalog.SandboxTimeoutSeconds, 300m);
        await sut.ExecuteAsync(CreateInvocation(), CancellationToken.None);

        // Assert
        Assert.Equal(
            [TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(300)],
            runtime.AllLimits.Select(recorded => recorded.Timeout));
    }

    /// <summary>タイムアウトだけを上書きしたテナントは、タイムアウトだけが実効値になり、CPU とメモリは Sandbox 設定のまま。</summary>
    [Fact]
    public async Task Container_WhenOnlyTimeoutOverridden_KeepsSandboxCpuAndMemory()
    {
        // Arrange
        var runtime = new RecordingSandboxRuntime("docker");
        var limits = new FixedTenantLimitResolver();
        limits.SetOverride(ActionExecutionTestSupport.DefaultTenantId, TenantLimitCatalog.SandboxTimeoutSeconds, 120m);
        var sut = new ContainerActionBackend([runtime], CreateOptions(ConfiguredSandbox()), limits);

        // Act
        await sut.ExecuteAsync(CreateInvocation(), CancellationToken.None);

        // Assert
        Assert.Equal(new SandboxLimits(0.5, 256, TimeSpan.FromSeconds(120)), runtime.LastLimits);
    }

    /// <summary>WASM の開始にも、テナントの上書きの実効値を渡す。</summary>
    [Fact]
    public async Task Wasm_WhenTenantHasOverrides_PassesEffectiveValues()
    {
        // Arrange
        var runtime = new RecordingSandboxRuntime("wasmtime");
        var limits = new FixedTenantLimitResolver();
        limits.SetOverride(ActionExecutionTestSupport.DefaultTenantId, TenantLimitCatalog.SandboxMemoryMiB, 512m);
        var sut = new WasmActionBackend([runtime], CreateOptions(new SandboxOptions { WasmProvider = "wasmtime", MemoryLimitMiB = 256 }), limits);

        // Act
        await sut.ExecuteAsync(CreateInvocation(), CancellationToken.None);

        // Assert
        Assert.Equal(new SandboxLimits(null, 512, null), runtime.LastLimits);
    }

    /// <summary>作者の推奨値が設定の制限より小さければ、推奨値を渡す。</summary>
    [Fact]
    public async Task Container_WhenRecommendationBelowLimits_PassesRecommendation()
    {
        // Arrange
        var recommendation = new ActionResourceRecommendation(Cpu: 0.4, MemoryMiB: 128, TimeoutSeconds: 20);

        // Act
        var limits = await RunContainerAsync(ConfiguredSandbox(), recommendation);

        // Assert
        Assert.Equal(new SandboxLimits(0.4, 128, TimeSpan.FromSeconds(20)), limits);
    }

    /// <summary>作者の推奨値が設定の制限を超えていれば、制限のまま渡す。</summary>
    [Fact]
    public async Task Container_WhenRecommendationAboveLimits_KeepsLimits()
    {
        // Arrange
        var recommendation = new ActionResourceRecommendation(Cpu: 4, MemoryMiB: 4096, TimeoutSeconds: 600);

        // Act
        var limits = await RunContainerAsync(ConfiguredSandbox(), recommendation);

        // Assert
        Assert.Equal(new SandboxLimits(0.5, 256, TimeSpan.FromSeconds(30)), limits);
    }

    /// <summary>作者の推奨値がテナントの上書きを超えていれば、上書きのまま渡す。</summary>
    [Fact]
    public async Task Container_WhenRecommendationAboveTenantOverride_KeepsOverride()
    {
        // Arrange
        var tenantLimits = new FixedTenantLimitResolver();
        tenantLimits.SetOverride(ActionExecutionTestSupport.DefaultTenantId, TenantLimitCatalog.SandboxCpu, 0.25m);
        tenantLimits.SetOverride(ActionExecutionTestSupport.DefaultTenantId, TenantLimitCatalog.SandboxMemoryMiB, 64m);
        tenantLimits.SetOverride(ActionExecutionTestSupport.DefaultTenantId, TenantLimitCatalog.SandboxTimeoutSeconds, 10m);
        var recommendation = new ActionResourceRecommendation(Cpu: 0.4, MemoryMiB: 128, TimeoutSeconds: 20);

        // Act
        var limits = await RunContainerAsync(ConfiguredSandbox(), recommendation, tenantLimits);

        // Assert
        Assert.Equal(new SandboxLimits(0.25, 64, TimeSpan.FromSeconds(10)), limits);
    }

    /// <summary>作者の推奨値がコード下限より小さければ、下限まで引き上げる。</summary>
    [Fact]
    public async Task Container_WhenRecommendationBelowMinimum_RaisesToMinimum()
    {
        // Arrange
        var recommendation = new ActionResourceRecommendation(Cpu: 0.01, MemoryMiB: 1, TimeoutSeconds: 1);

        // Act
        var limits = await RunContainerAsync(ConfiguredSandbox(), recommendation);

        // Assert
        Assert.Equal(new SandboxLimits(0.25, 64, TimeSpan.FromSeconds(10)), limits);
    }

    /// <summary>作者が一部だけを推奨したとき、推奨の無い項目は設定の制限のまま。</summary>
    [Fact]
    public async Task Container_WhenOnlyMemoryRecommended_KeepsOtherLimits()
    {
        // Arrange
        var recommendation = new ActionResourceRecommendation(MemoryMiB: 128);

        // Act
        var limits = await RunContainerAsync(ConfiguredSandbox(), recommendation);

        // Assert
        Assert.Equal(new SandboxLimits(0.5, 128, TimeSpan.FromSeconds(30)), limits);
    }

    /// <summary>作者の宣言が無ければ、設定の無い項目を含めて開始の制限は変わらない。</summary>
    [Fact]
    public async Task Container_WhenNoRecommendation_KeepsUnsetLimits()
    {
        // Arrange
        var sandbox = new SandboxOptions { ContainerProvider = "docker" };

        // Act
        var limits = await RunContainerAsync(sandbox, recommendation: null);

        // Assert
        Assert.Equal(new SandboxLimits(null, null, null), limits);
    }

    /// <summary>メモリと CPU の制限が無いときは推奨値を渡し、コード絶対天井は超えない。</summary>
    [Theory]
    [InlineData(2.0, 1024, 2.0, 1024)]
    [InlineData(1000.0, int.MaxValue, 8.0, 8192)]
    [InlineData(double.PositiveInfinity, 1024, 8.0, 1024)]
    public async Task Container_WhenNoCpuAndMemoryLimits_CapsRecommendationAtCodeCeiling(
        double cpu, int memoryMiB, double expectedCpu, int expectedMemoryMiB)
    {
        // Arrange
        var sandbox = new SandboxOptions { ContainerProvider = "docker" };

        // Act
        var limits = await RunContainerAsync(sandbox, new ActionResourceRecommendation(cpu, memoryMiB));

        // Assert
        Assert.Equal(new SandboxLimits(expectedCpu, expectedMemoryMiB, null), limits);
    }

    /// <summary>タイムアウトの設定が無いとき、推奨値は Docker 既定秒（60 秒）までしか効かない。</summary>
    [Theory]
    [InlineData(20, 20)]
    [InlineData(600, 60)]
    public async Task Container_WhenNoTimeoutConfigured_CapsRecommendationAtDockerDefault(int recommended, int expected)
    {
        // Arrange
        var sandbox = new SandboxOptions { ContainerProvider = "docker" };

        // Act
        var limits = await RunContainerAsync(sandbox, new ActionResourceRecommendation(TimeoutSeconds: recommended));

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(expected), limits.Timeout);
    }

    /// <summary>要求のテナント ID が UUID として読めなければ、ランタイムを呼ばずに失敗の結果を返す。</summary>
    [Fact]
    public async Task Container_WhenTenantIdInvalid_ReturnsFailureWithoutRunning()
    {
        // Arrange
        var runtime = new RecordingSandboxRuntime("docker");
        var sut = new ContainerActionBackend([runtime], CreateOptions(ConfiguredSandbox()), new FixedTenantLimitResolver());
        var invocation = CreateInvocation();
        var invalid = invocation with
        {
            Request = new ActionExecutionRequest
            {
                IdempotencyKey = "v1:test",
                Occurrence = 1,
                DeliveryCount = 1,
                ExecutionId = invocation.Request.ExecutionId,
                StateName = invocation.Request.StateName,
                ActionId = invocation.Request.ActionId,
                TenantId = "not-a-uuid",
            }
        };

        // Act
        var result = await sut.ExecuteAsync(invalid, CancellationToken.None);

        // Assert
        Assert.Equal((false, ActionExecutionErrorCodes.ActionExecutionFailed), (result.Success, result.ErrorCode));
        Assert.Null(runtime.LastRequest);
    }

    /// <summary>Wasm は WasmProvider 設定に従ってランタイムへ委譲する。</summary>
    [Fact]
    public async Task Wasm_WhenRuntimeConfigured_DelegatesToRuntime()
    {
        // Arrange
        var runtime = new RecordingSandboxRuntime("wasmtime");
        var sandbox = new SandboxOptions { WasmProvider = "wasmtime" };
        var sut = new WasmActionBackend([runtime], CreateOptions(sandbox), new FixedTenantLimitResolver());

        // Act
        var result = await sut.ExecuteAsync(CreateInvocation(), CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.NotNull(runtime.LastRequest);
    }

    /// <summary>Container のランタイムと、CPU 0.5・メモリ 256 MiB・タイムアウト 30 秒を設定した Sandbox 設定。</summary>
    private static SandboxOptions ConfiguredSandbox() =>
        new()
        {
            ContainerProvider = "docker",
            CpuLimit = 0.5,
            MemoryLimitMiB = 256,
            TimeoutSeconds = 30,
        };

    /// <summary>推奨値を宣言した Action を Container で 1 回動かし、ランタイムへ渡った制限を返す。</summary>
    private static async Task<SandboxLimits> RunContainerAsync(
        SandboxOptions sandbox,
        ActionResourceRecommendation? recommendation,
        FixedTenantLimitResolver? tenantLimits = null)
    {
        var runtime = new RecordingSandboxRuntime("docker");
        var sut = new ContainerActionBackend([runtime], CreateOptions(sandbox), tenantLimits ?? new FixedTenantLimitResolver());
        await sut.ExecuteAsync(
            CreateInvocation() with { Registration = RecommendedResources.CreateRegistration(recommendation) },
            CancellationToken.None);
        return runtime.LastLimits!;
    }

    private static IOptions<ExecutionPolicyOptions> CreateOptions(SandboxOptions sandbox) =>
        Options.Create(new ExecutionPolicyOptions { Sandbox = sandbox });

    private static ActionBackendInvocation CreateInvocation(object? runtimeInput = null)
    {
        var request = new ActionExecutionRequest
        {
            IdempotencyKey = "v1:test",
            Occurrence = 1,
            DeliveryCount = 1,
            ExecutionId = "exec-sandbox-1",
            StateName = "A",
            ActionId = "test.module.action",
            TenantId = ActionExecutionTestSupport.DefaultTenantId.ToString("D"),
        };
        return new ActionBackendInvocation(request, runtimeInput);
    }

    private sealed class RecordingSandboxRuntime : IActionSandboxRuntime
    {
        public RecordingSandboxRuntime(string providerKey) => ProviderKey = providerKey;

        public string ProviderKey { get; }

        public ActionExecutionRequest? LastRequest { get; private set; }

        public SandboxLimits? LastLimits { get; private set; }

        public List<SandboxLimits> AllLimits { get; } = [];

        public Task<ActionExecutionResult> RunAsync(
            ActionExecutionRequest request,
            SandboxLimits limits,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastLimits = limits;
            AllLimits.Add(limits);
            return Task.FromResult(new ActionExecutionResult { Success = true });
        }
    }
}
