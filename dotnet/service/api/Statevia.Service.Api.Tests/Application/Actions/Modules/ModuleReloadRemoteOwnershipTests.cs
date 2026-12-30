using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Infrastructure.Modules;
using Statevia.Service.Api.Application.Actions.Catalog;
using Statevia.Service.Api.Application.Actions.Modules;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Application.Actions.Modules;

/// <summary>
/// 明示 reload で、全体で共有するリモートの取得元（OCI / S3 / Git）の Module の所有テナントが変わらないことのテスト。
/// </summary>
public sealed class ModuleReloadRemoteOwnershipTests : IDisposable
{
    private const string OtherTenantKey = "acme-corp";
    private const string RemoteSourceLabel = "oci:registry.example/modules/remote:1.0.0";
    private const string RemoteModuleName = "remote.module";
    private const string EchoActionId = "test.module.echo";

    private static readonly Guid DefaultTenantId = Guid.Parse("00000000-0000-4000-8000-000000000001");
    private static readonly Guid OtherTenantId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid ConfiguredOwnerTenantId = Guid.Parse("22222222-2222-4222-8222-222222222222");

    private readonly string _workDirectory =
        Path.Combine(Path.GetTempPath(), "statevia-modules-test", Guid.NewGuid().ToString("N"));

    private readonly StubRemoteModuleSource _remoteSource = new();
    private readonly ModuleLoadCatalog _loadCatalog = new();
    private readonly InMemoryActionCatalog _actionCatalog = new();
    private readonly ServiceProvider _provider;

    /// <summary>filesystem とリモートを集約した ModuleHost を組み立てる。</summary>
    public ModuleReloadRemoteOwnershipTests()
    {
        Directory.CreateDirectory(ModulesRoot);

        var filesystemSource = new FilesystemModuleSource(
            new StubModulePathProvider(ModulesRoot),
            NullLogger<FilesystemModuleSource>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        services.AddSingleton<IModuleSource>(new CompositeModuleSource(
            [filesystemSource, _remoteSource],
            NullLogger<CompositeModuleSource>.Instance));
        services.AddSingleton<IActionCatalog>(_actionCatalog);
        services.AddSingleton(_loadCatalog);
        services.AddSingleton<IModuleSignatureVerifier, ModuleSignatureVerifier>();
        services.AddSingleton<ModuleHost>();
        _provider = services.BuildServiceProvider();
    }

    private string ModulesRoot => Path.Combine(_workDirectory, "modules");

    /// <inheritdoc />
    /// <remarks>ロードした DLL はテストのプロセスが終わるまで消せないので、一時ディレクトリは残す。</remarks>
    public void Dispose() => _provider.Dispose();

    /// <summary>ロードに失敗したリモートの記録は、別のテナントが reload しても default テナントの所有のまま変わらない。</summary>
    [Fact]
    public async Task ReloadAsync_WhenOtherTenantReloads_KeepsRemoteRecordOfDefaultTenant()
    {
        // Arrange
        _remoteSource.Modules = [CreateBrokenRemoteModule()];
        await CreateService(DefaultTenantId, "default").ReloadAsync(CancellationToken.None);
        var before = Assert.Single(_loadCatalog.GetRecords());
        var otherTenantService = CreateService(OtherTenantId, OtherTenantKey);

        // Act
        await otherTenantService.ReloadAsync(CancellationToken.None);

        // Assert
        Assert.Equal(ModuleLoadStatus.Failed, before.Status);
        Assert.Equal(DefaultTenantId.ToString("D"), before.OwnerTenantId);
        Assert.Same(before, Assert.Single(_loadCatalog.GetRecords()));
        Assert.Empty(otherTenantService.ListModules());
    }

    /// <summary>リモートの取得元が復旧した直後に別のテナントが reload しても、そのテナントの所有で Action を登録しない。</summary>
    [Fact]
    public async Task ReloadAsync_WhenOtherTenantReloadsAfterRemoteRecovered_DoesNotRegisterRemoteAction()
    {
        // Arrange
        await CreateService(DefaultTenantId, "default").ReloadAsync(CancellationToken.None);
        _remoteSource.Modules = [CreateLoadableRemoteModule()];

        // Act
        await CreateService(OtherTenantId, OtherTenantKey).ReloadAsync(CancellationToken.None);

        // Assert
        Assert.False(_actionCatalog.Exists(EchoActionId));
        Assert.Empty(_loadCatalog.GetRecords());
    }

    /// <summary>default テナントの reload は、復旧したリモートの Module を default テナントの所有で登録する。</summary>
    [Fact]
    public async Task ReloadAsync_WhenDefaultTenantReloads_LoadsRemoteModuleAsDefaultTenant()
    {
        // Arrange
        _remoteSource.Modules = [CreateLoadableRemoteModule()];

        // Act
        await CreateService(DefaultTenantId, "default").ReloadAsync(CancellationToken.None);

        // Assert
        Assert.True(_actionCatalog.Exists(EchoActionId));
        var record = Assert.Single(_loadCatalog.GetRecords());
        Assert.Equal(ModuleLoadStatus.Loaded, record.Status);
        Assert.Equal(DefaultTenantId.ToString("D"), record.OwnerTenantId);
    }

    /// <summary>別のテナントの reload は、そのテナントのディレクトリにある Module を今までどおり読み込む。</summary>
    [Fact]
    public async Task ReloadAsync_WhenOtherTenantReloads_StillLoadsOwnFilesystemModules()
    {
        // Arrange
        var ownModuleDirectory = TestModuleFiles.WriteModule(Path.Combine(ModulesRoot, OtherTenantKey));
        _remoteSource.Modules = [CreateBrokenRemoteModule()];

        // Act
        await CreateService(OtherTenantId, OtherTenantKey).ReloadAsync(CancellationToken.None);

        // Assert
        var record = Assert.Single(_loadCatalog.GetRecords());
        Assert.Equal(ownModuleDirectory, record.ModuleDirectory);
        Assert.Equal(ModuleLoadStatus.Loaded, record.Status);
        Assert.Equal(OtherTenantId.ToString("D"), record.OwnerTenantId);
    }

    /// <summary>OwnerTenantId を固定した構成では、default テナントの reload がリモートを固定の所有者で記録する。</summary>
    [Fact]
    public async Task ReloadAsync_WhenOwnerConfiguredAndDefaultTenantReloads_RecordsRemoteAsConfiguredOwner()
    {
        // Arrange
        _remoteSource.Modules = [CreateBrokenRemoteModule()];
        var service = CreateService(DefaultTenantId, "default", ConfiguredOwnerTenantId);

        // Act
        await service.ReloadAsync(CancellationToken.None);

        // Assert
        var record = Assert.Single(_loadCatalog.GetRecords());
        Assert.Equal(ConfiguredOwnerTenantId.ToString("D"), record.OwnerTenantId);
    }

    /// <summary>OwnerTenantId を固定した構成でも、別のテナントの reload はリモートの記録に触れない。</summary>
    [Fact]
    public async Task ReloadAsync_WhenOwnerConfiguredAndOtherTenantReloads_KeepsRemoteRecord()
    {
        // Arrange
        _remoteSource.Modules = [CreateBrokenRemoteModule()];
        await CreateService(DefaultTenantId, "default", ConfiguredOwnerTenantId).ReloadAsync(CancellationToken.None);
        var before = Assert.Single(_loadCatalog.GetRecords());

        // Act
        await CreateService(OtherTenantId, OtherTenantKey, ConfiguredOwnerTenantId).ReloadAsync(CancellationToken.None);

        // Assert
        Assert.Same(before, Assert.Single(_loadCatalog.GetRecords()));
    }

    private ModuleManagementService CreateService(Guid tenantId, string tenantKey, Guid? configuredOwner = null) =>
        new(
            _provider.GetRequiredService<ModuleHost>(),
            _loadCatalog,
            _provider.GetRequiredService<IServiceScopeFactory>(),
            new FixedTenantContextAccessor(
                new TenantContextState(tenantId, tenantKey, PrincipalId: null, TenantLifecycle.Active)),
            Options.Create(new ModuleHostOptions { OwnerTenantId = configuredOwner?.ToString("D") }));

    private string RemoteCacheRoot => Path.Combine(_workDirectory, "remote-cache");

    /// <summary>起動口の DLL が DLL として読めない、リモート由来の Module。ロードは Failed になる。</summary>
    private DiscoveredModule CreateBrokenRemoteModule()
    {
        var module = CreateLoadableRemoteModule();
        File.WriteAllText(Path.Combine(module.ModuleDirectory, TestModuleFiles.AssemblyFileName), "not an assembly");
        return module;
    }

    /// <summary>ロードできる、リモート由来の Module。</summary>
    private DiscoveredModule CreateLoadableRemoteModule() =>
        new(RemoteModuleName, TestModuleFiles.WriteModule(RemoteCacheRoot, RemoteModuleName), RemoteSourceLabel);

    /// <summary>取得元の停止と復旧を、返す Module の差し替えで表すリモート Source。</summary>
    private sealed class StubRemoteModuleSource : IModuleSource
    {
        public IReadOnlyList<DiscoveredModule> Modules { get; set; } = [];

        /// <inheritdoc />
        public int Priority => 200;

        /// <inheritdoc />
        public Task<IReadOnlyList<DiscoveredModule>> DiscoverAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Modules);
    }

    private sealed class StubModulePathProvider(string modulesRoot) : IResolvedModulePathProvider
    {
        public string ModulesRoot { get; } = modulesRoot;
    }
}
