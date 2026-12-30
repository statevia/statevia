using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Statevia.Infrastructure.Modules;
using Statevia.Service.Api.Application.Actions.Catalog;
using Statevia.Service.Api.Hosting;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Application.Actions.Modules;

/// <summary><see cref="ModuleLoadHostedService"/> の起動時のロードと add-only watcher のテスト。</summary>
public sealed class ModuleLoadHostedServiceTests
{
    private const int RemoteSourcesSkippedEventId = 64006;
    private const string RemoteSourceLabel = "oci:registry.example/modules/remote:1.0.0";
    private const string EchoActionId = "test.module.echo";

    private static readonly Guid ConfiguredOwnerTenantId = Guid.Parse("22222222-2222-4222-8222-222222222222");

    /// <summary>起動後に新規 module 追加で load される。</summary>
    /// <remarks>
    /// watcher は Created 後に 500ms debounce してから load する。
    /// カバレッジ実行などで DLL コピーが遅いと固定 Delay では不足するため、条件成立までポーリングする。
    /// </remarks>
    [Fact]
    public async Task StartAsync_WhenNewModuleAdded_LoadsModule()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var modulesRoot = CreateTempDirectory();
        var catalog = new InMemoryActionCatalog();
        using var provider = CreateProvider(database);
        using var hostedService = CreateHostedService(provider, modulesRoot, catalog, new ModuleLoadCatalog());

        await hostedService.StartAsync(CancellationToken.None);

        // Act
        TestModuleFiles.WriteModule(Path.Combine(modulesRoot, "default"));
        var loaded = await WaitUntilAsync(
            () => catalog.Exists("test.module.echo"),
            TimeSpan.FromSeconds(10));

        // Assert
        Assert.True(loaded);
        await hostedService.StopAsync(CancellationToken.None);
    }

    /// <summary>default テナントが Active なら、リモートの Module を default テナントの所有で登録し、警告を残さない。</summary>
    [Fact]
    public async Task StartAsync_WhenDefaultTenantActive_LoadsRemoteModuleAsDefaultTenant()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var catalog = new InMemoryActionCatalog();
        var loadCatalog = new ModuleLoadCatalog();
        var logger = new ListLogger();
        using var provider = CreateProvider(database);
        using var hostedService = CreateHostedService(
            provider, CreateTempDirectory(), catalog, loadCatalog, CreateRemoteSource(), logger);

        // Act
        await hostedService.StartAsync(CancellationToken.None);

        // Assert
        Assert.True(catalog.Exists(EchoActionId));
        var record = Assert.Single(loadCatalog.GetRecords());
        Assert.Equal(ModuleLoadStatus.Loaded, record.Status);
        Assert.Equal(TestTenantIds.DefaultTenantId.ToString("D"), record.OwnerTenantId);
        Assert.DoesNotContain(logger.Entries, entry => entry.EventId == RemoteSourcesSkippedEventId);
    }

    /// <summary>default テナントが Active でなければ、リモートの Module をほかのテナントの所有にせず、読まずに警告を残す。</summary>
    [Fact]
    public async Task StartAsync_WhenDefaultTenantNotActive_SkipsRemoteModulesAndLogsWarning()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        await SuspendDefaultTenantAsync(database);
        var catalog = new InMemoryActionCatalog();
        var loadCatalog = new ModuleLoadCatalog();
        var remoteSource = CreateRemoteSource();
        var logger = new ListLogger();
        using var provider = CreateProvider(database);
        using var hostedService = CreateHostedService(
            provider, CreateTempDirectory(), catalog, loadCatalog, remoteSource, logger);

        // Act
        await hostedService.StartAsync(CancellationToken.None);

        // Assert
        Assert.False(remoteSource.WasDiscovered);
        Assert.False(catalog.Exists(EchoActionId));
        Assert.Empty(loadCatalog.GetRecords());
        var entry = Assert.Single(logger.Entries);
        Assert.Equal((RemoteSourcesSkippedEventId, LogLevel.Warning), entry);
    }

    /// <summary>default テナントが Active でなくても、ほかのテナントは自分のディレクトリの Module を今までどおり読み込む。</summary>
    [Fact]
    public async Task StartAsync_WhenDefaultTenantNotActive_StillLoadsFilesystemModulesOfActiveTenant()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        await SuspendDefaultTenantAsync(database);
        var modulesRoot = CreateTempDirectory();
        var ownModuleDirectory = TestModuleFiles.WriteModule(Path.Combine(modulesRoot, "t1"));
        var loadCatalog = new ModuleLoadCatalog();
        using var provider = CreateProvider(database);
        using var hostedService = CreateHostedService(
            provider, modulesRoot, new InMemoryActionCatalog(), loadCatalog, CreateRemoteSource());

        // Act
        await hostedService.StartAsync(CancellationToken.None);

        // Assert
        var record = Assert.Single(loadCatalog.GetRecords());
        Assert.Equal(ownModuleDirectory, record.ModuleDirectory);
        Assert.Equal(TestTenantIds.T1TenantId.ToString("D"), record.OwnerTenantId);
    }

    /// <summary>OwnerTenantId を固定した構成では、default テナントが Active でなくても、リモートを固定の所有者で登録する。</summary>
    [Fact]
    public async Task StartAsync_WhenOwnerConfiguredAndDefaultTenantNotActive_LoadsRemoteModuleAsConfiguredOwner()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        await SuspendDefaultTenantAsync(database);
        var loadCatalog = new ModuleLoadCatalog();
        var logger = new ListLogger();
        using var provider = CreateProvider(database);
        using var hostedService = CreateHostedService(
            provider,
            CreateTempDirectory(),
            new InMemoryActionCatalog(),
            loadCatalog,
            CreateRemoteSource(),
            logger,
            ConfiguredOwnerTenantId);

        // Act
        await hostedService.StartAsync(CancellationToken.None);

        // Assert
        var record = Assert.Single(loadCatalog.GetRecords());
        Assert.Equal(ModuleLoadStatus.Loaded, record.Status);
        Assert.Equal(ConfiguredOwnerTenantId.ToString("D"), record.OwnerTenantId);
        Assert.Empty(logger.Entries);
    }

    /// <summary>テナント配下パスから tenant_key を推定する。</summary>
    [Fact]
    public void TryResolveTenantKeyFromPath_WhenTenantLayout_ReturnsTenantKey()
    {
        // Arrange
        var modulesRoot = CreateTempDirectory();
        var tenantDir = Path.Combine(modulesRoot, "acme-corp");
        Directory.CreateDirectory(tenantDir);

        // Act
        var key = ModuleLoadHostedService.TryResolveTenantKeyFromPath(
            modulesRoot,
            Path.Combine(tenantDir, "sample.module", "sample.module.dll"));

        // Assert
        Assert.Equal("acme-corp", key);
    }

    /// <summary>テナントのディレクトリ自体のパスからも tenant_key を推定する。中身の作成が通知されないことがあるため。</summary>
    [Fact]
    public void TryResolveTenantKeyFromPath_WhenTenantDirectory_ReturnsTenantKey()
    {
        // Arrange
        var modulesRoot = CreateTempDirectory();
        var tenantDir = Path.Combine(modulesRoot, "acme-corp");
        Directory.CreateDirectory(tenantDir);

        // Act
        var key = ModuleLoadHostedService.TryResolveTenantKeyFromPath(modulesRoot, tenantDir);

        // Assert
        Assert.Equal("acme-corp", key);
    }

    /// <summary>modules ルート自体と、modules ルート直下のファイルは無視する。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("stray.dll")]
    public async Task TryResolveTenantKeyFromPath_WhenNotInTenantDirectory_ReturnsNull(string relativePath)
    {
        // Arrange
        var modulesRoot = CreateTempDirectory();
        await File.WriteAllTextAsync(Path.Combine(modulesRoot, "stray.dll"), "placeholder");

        // Act
        var key = ModuleLoadHostedService.TryResolveTenantKeyFromPath(
            modulesRoot,
            Path.Combine(modulesRoot, relativePath));

        // Assert
        Assert.Null(key);
    }

    /// <summary>条件が満たされるか、タイムアウトまで短間隔でポーリングする。</summary>
    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(100);
        }

        return condition();
    }

    private static ServiceProvider CreateProvider(SqliteTestDatabase database)
    {
        var services = new ServiceCollection();
        services.AddSingleton(database.Factory);
        services.AddSingleton<IIdGenerator, DefaultIdGenerator>();
        services.AddScoped<IPlatformDataAccess, PlatformDataAccess>();
        return services.BuildServiceProvider();
    }

    /// <summary>filesystem と、渡されたときはリモートも集約した ModuleHost で、テスト対象を組み立てる。</summary>
    private static ModuleLoadHostedService CreateHostedService(
        ServiceProvider provider,
        string modulesRoot,
        InMemoryActionCatalog catalog,
        ModuleLoadCatalog loadCatalog,
        StubRemoteModuleSource? remoteSource = null,
        ILogger<ModuleLoadHostedService>? logger = null,
        Guid? configuredOwner = null)
    {
        var pathProvider = new StubModulePathProvider(modulesRoot);
        var filesystemSource = new FilesystemModuleSource(pathProvider, NullLogger<FilesystemModuleSource>.Instance);
        IModuleSource[] sources = remoteSource is null ? [filesystemSource] : [filesystemSource, remoteSource];
        var options = Options.Create(new ModuleHostOptions { OwnerTenantId = configuredOwner?.ToString("D") });
        var moduleHost = new ModuleHost(
            new CompositeModuleSource(sources, NullLogger<CompositeModuleSource>.Instance),
            catalog,
            loadCatalog,
            new ModuleSignatureVerifier(
                Options.Create(new ModuleSigningOptions()),
                NullLogger<ModuleSignatureVerifier>.Instance),
            options,
            NullLogger<ModuleHost>.Instance);
        return new ModuleLoadHostedService(
            new ModuleLoadHostedServiceDependencies(moduleHost, pathProvider),
            provider.GetRequiredService<IServiceScopeFactory>(),
            options,
            logger ?? NullLogger<ModuleLoadHostedService>.Instance);
    }

    /// <summary>ロードできる Module を 1 つ返すリモート Source を作る。</summary>
    private static StubRemoteModuleSource CreateRemoteSource()
    {
        const string moduleName = "remote.module";
        var moduleDirectory = TestModuleFiles.WriteModule(CreateTempDirectory(), moduleName);
        return new StubRemoteModuleSource(new DiscoveredModule(moduleName, moduleDirectory, RemoteSourceLabel));
    }

    private static async Task SuspendDefaultTenantAsync(SqliteTestDatabase database)
    {
        await using var db = await database.Factory.CreateDbContextAsync();
        var updated = await db.Tenants
            .IgnoreQueryFilters()
            .Where(tenant => tenant.TenantId == TestTenantIds.DefaultTenantId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(tenant => tenant.Lifecycle, TenantLifecycle.Suspended));
        Assert.Equal(1, updated);
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "statevia-modules-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>決まった Module を返し、discover されたかを覚えるリモート Source。</summary>
    private sealed class StubRemoteModuleSource(DiscoveredModule module) : IModuleSource
    {
        /// <summary>リモートとして discover されたか。</summary>
        public bool WasDiscovered { get; private set; }

        /// <inheritdoc />
        public int Priority => 200;

        /// <inheritdoc />
        public Task<IReadOnlyList<DiscoveredModule>> DiscoverAsync(CancellationToken cancellationToken)
        {
            WasDiscovered = true;
            return Task.FromResult<IReadOnlyList<DiscoveredModule>>([module]);
        }
    }

    private sealed class ListLogger : ILogger<ModuleLoadHostedService>
    {
        public List<(int EventId, LogLevel Level)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((eventId.Id, logLevel));
    }

    private sealed class StubModulePathProvider(string modulesRoot) : IResolvedModulePathProvider
    {
        public string ModulesRoot { get; } = modulesRoot;
    }
}
