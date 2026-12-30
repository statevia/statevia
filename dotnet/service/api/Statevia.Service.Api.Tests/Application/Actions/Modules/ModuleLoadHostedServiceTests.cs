using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Statevia.Infrastructure.Modules;
using Statevia.Service.Api.Application.Actions.Catalog;
using Statevia.Service.Api.Hosting;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Application.Actions.Modules;

/// <summary><see cref="ModuleLoadHostedService"/> の add-only watcher テスト。</summary>
public sealed class ModuleLoadHostedServiceTests
{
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
        var loadCatalog = new ModuleLoadCatalog();
        var source = new FilesystemModuleSource(
            new StubModulePathProvider(modulesRoot),
            NullLogger<FilesystemModuleSource>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton(database.Factory);
        services.AddSingleton<IIdGenerator, DefaultIdGenerator>();
        services.AddScoped<IPlatformDataAccess, PlatformDataAccess>();
        using var provider = services.BuildServiceProvider();
        var verifier = new ModuleSignatureVerifier(
            Options.Create(new ModuleSigningOptions()),
            NullLogger<ModuleSignatureVerifier>.Instance);
        var moduleHost = new ModuleHost(
            source,
            catalog,
            loadCatalog,
            verifier,
            Options.Create(new ModuleHostOptions()),
            NullLogger<ModuleHost>.Instance);
        var dependencies = new ModuleLoadHostedServiceDependencies(
            moduleHost,
            new StubModulePathProvider(modulesRoot));
        using var hostedService = new ModuleLoadHostedService(
            dependencies,
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ModuleHostOptions()),
            NullLogger<ModuleLoadHostedService>.Instance);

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

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "statevia-modules-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class StubModulePathProvider(string modulesRoot) : IResolvedModulePathProvider
    {
        public string ModulesRoot { get; } = modulesRoot;
    }
}
