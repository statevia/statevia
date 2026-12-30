using Microsoft.Extensions.Logging.Abstractions;
using Statevia.Infrastructure.Modules;

namespace Statevia.Service.Api.Tests.Application.Actions.Modules;

/// <summary><see cref="FilesystemModuleSource"/> の単体テスト。</summary>
public sealed class FilesystemModuleSourceTests
{
    /// <summary>テナント配下のディレクトリは、<c>module.yaml</c> が無くても渡す（ロード記録に理由を残すため）。</summary>
    [Fact]
    public async Task DiscoverAsync_WhenTenantScopedModule_ReturnsDiscoveredModule()
    {
        // Arrange
        var modulesRoot = CreateTempDirectory();
        var moduleDirectory = Path.Combine(modulesRoot, "acme-corp", "sample-module");
        Directory.CreateDirectory(moduleDirectory);

        var source = CreateSource(modulesRoot);
        ModuleDiscoveryContext.TenantKey = "acme-corp";
        try
        {
            // Act
            var discovered = await source.DiscoverAsync(CancellationToken.None);

            // Assert
            Assert.Single(discovered);
            Assert.Equal("sample-module", discovered[0].ModuleDirectoryName);
            Assert.Equal(Path.GetFullPath(moduleDirectory), discovered[0].ModuleDirectory);
            Assert.Equal("filesystem", discovered[0].SourceLabel);
        }
        finally
        {
            ModuleDiscoveryContext.Clear();
        }
    }

    /// <summary>テナントスコープ時、他テナント配下は列挙しない。</summary>
    [Fact]
    public async Task DiscoverAsync_WhenTenantScoped_IgnoresOtherTenantModules()
    {
        // Arrange
        var modulesRoot = CreateTempDirectory();
        var ownDirectory = Path.Combine(modulesRoot, "acme-corp", "own.module");
        var otherDirectory = Path.Combine(modulesRoot, "other", "other.module");
        Directory.CreateDirectory(ownDirectory);
        Directory.CreateDirectory(otherDirectory);
        await File.WriteAllTextAsync(Path.Combine(ownDirectory, "own.module.dll"), "a");
        await File.WriteAllTextAsync(Path.Combine(otherDirectory, "other.module.dll"), "b");

        var source = CreateSource(modulesRoot);
        ModuleDiscoveryContext.TenantKey = "acme-corp";
        try
        {
            // Act
            var discovered = await source.DiscoverAsync(CancellationToken.None);

            // Assert
            Assert.Single(discovered);
            Assert.Equal("own.module", discovered[0].ModuleDirectoryName);
        }
        finally
        {
            ModuleDiscoveryContext.Clear();
        }
    }

    /// <summary>ルート直下の module 相当ディレクトリは discover しない。</summary>
    [Fact]
    public async Task DiscoverAsync_WhenModuleAtSharedRoot_Skips()
    {
        // Arrange
        var modulesRoot = CreateTempDirectory();
        var moduleDirectory = Path.Combine(modulesRoot, "sample-module");
        Directory.CreateDirectory(moduleDirectory);
        await File.WriteAllTextAsync(Path.Combine(moduleDirectory, "sample-module.dll"), "placeholder");

        var source = CreateSource(modulesRoot);

        // Act
        var discovered = await source.DiscoverAsync(CancellationToken.None);

        // Assert
        Assert.Empty(discovered);
    }

    /// <summary>Module ディレクトリを、作った順ではなく名前の昇順で返す。</summary>
    [Fact]
    public async Task DiscoverAsync_WhenMultipleModules_ReturnsInDirectoryNameOrder()
    {
        // Arrange
        var modulesRoot = CreateTempDirectory();
        string[] createdOrder = ["module-c", "module-a", "module-d", "module-b"];
        Array.ForEach(createdOrder, name => Directory.CreateDirectory(Path.Combine(modulesRoot, "default", name)));
        var source = CreateSource(modulesRoot);
        ModuleDiscoveryContext.TenantKey = "default";

        // Act
        var discovered = await source.DiscoverAsync(CancellationToken.None);

        // Assert
        Assert.Equal(["module-a", "module-b", "module-c", "module-d"], discovered.Select(module => module.ModuleDirectoryName));
    }

    /// <summary>TenantKey 未設定時は discover しない。</summary>
    [Fact]
    public async Task DiscoverAsync_WhenTenantKeyUnset_ReturnsEmpty()
    {
        // Arrange
        var modulesRoot = CreateTempDirectory();
        var moduleDirectory = Path.Combine(modulesRoot, "default", "sample-module");
        Directory.CreateDirectory(moduleDirectory);
        await File.WriteAllTextAsync(Path.Combine(moduleDirectory, "sample-module.dll"), "placeholder");

        var source = CreateSource(modulesRoot);
        ModuleDiscoveryContext.Clear();

        // Act
        var discovered = await source.DiscoverAsync(CancellationToken.None);

        // Assert
        Assert.Empty(discovered);
    }

    /// <summary>modules ルートが存在しない場合は空で返す。</summary>
    [Fact]
    public async Task DiscoverAsync_WhenModulesRootMissing_ReturnsEmpty()
    {
        // Arrange
        var modulesRoot = Path.Combine(Path.GetTempPath(), "statevia-modules-test", Guid.NewGuid().ToString("N"));
        var source = CreateSource(modulesRoot);

        // Act
        var discovered = await source.DiscoverAsync(CancellationToken.None);

        // Assert
        Assert.Empty(discovered);
    }

    /// <summary>既定 Priority は中位値で、後方互換の基準点として固定されている。</summary>
    [Fact]
    public void Priority_ReturnsMidLevelDefault()
    {
        // Arrange
        var source = CreateSource(CreateTempDirectory());

        // Act
        var priority = source.Priority;

        // Assert
        Assert.Equal(100, priority);
    }

    private static FilesystemModuleSource CreateSource(string modulesRoot)
    {
        var provider = new StubModulePathProvider(modulesRoot);
        return new FilesystemModuleSource(provider, NullLogger<FilesystemModuleSource>.Instance);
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
