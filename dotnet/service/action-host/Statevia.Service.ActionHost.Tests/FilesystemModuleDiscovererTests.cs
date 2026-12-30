using Microsoft.Extensions.Logging.Abstractions;
using Statevia.Service.ActionHost.Modules;

namespace Statevia.Service.ActionHost.Tests;

/// <summary><see cref="FilesystemModuleDiscoverer"/> の単体テスト。</summary>
public sealed class FilesystemModuleDiscovererTests
{
    /// <summary>存在しない modules ルートは空一覧を返す。</summary>
    [Fact]
    public void Discover_WhenModulesRootMissing_ReturnsEmpty()
    {
        // Arrange
        var discoverer = new FilesystemModuleDiscoverer(NullLogger<FilesystemModuleDiscoverer>.Instance);
        var missingRoot = Path.Combine(Path.GetTempPath(), "statevia-action-host-test", Guid.NewGuid().ToString("N"));

        // Act
        var discovered = discoverer.Discover(missingRoot, CancellationToken.None);

        // Assert
        Assert.Empty(discovered);
    }

    /// <summary>テナント直下の子だけを渡す。<c>module.yaml</c> の有無は見ない（理由をログに残すのはローダー）。</summary>
    [Fact]
    public void Discover_ReturnsOnlyDirectChildrenOfTenantDirectories()
    {
        // Arrange
        var modulesRoot = CreateTempDirectory();
        var moduleDirectory = CreateModuleDirectory(modulesRoot, "default", "some.module");
        Directory.CreateDirectory(Path.Combine(moduleDirectory, "bin"));
        Directory.CreateDirectory(Path.Combine(modulesRoot, "flat.module"));
        var discoverer = new FilesystemModuleDiscoverer(NullLogger<FilesystemModuleDiscoverer>.Instance);

        // Act
        var discovered = discoverer.Discover(modulesRoot, CancellationToken.None);

        // Assert
        Assert.Equal(new DiscoveredModule("some.module", moduleDirectory), Assert.Single(discovered));
    }

    /// <summary>複数テナントの Module を同じ一覧へ載せる。</summary>
    [Fact]
    public void Discover_WhenMultipleTenantsHaveModules_ReturnsEachModule()
    {
        // Arrange
        var modulesRoot = CreateTempDirectory();
        CreateModuleDirectory(modulesRoot, "default", "alpha.module");
        CreateModuleDirectory(modulesRoot, "other", "beta.module");
        var discoverer = new FilesystemModuleDiscoverer(NullLogger<FilesystemModuleDiscoverer>.Instance);

        // Act
        var discovered = discoverer.Discover(modulesRoot, CancellationToken.None);

        // Assert
        Assert.Equal(2, discovered.Count);
        Assert.Contains(discovered, module => module.ModuleDirectoryName == "alpha.module");
        Assert.Contains(discovered, module => module.ModuleDirectoryName == "beta.module");
    }

    private static string CreateModuleDirectory(string modulesRoot, string tenantKey, string moduleDirectoryName) =>
        Directory.CreateDirectory(Path.Combine(modulesRoot, tenantKey, moduleDirectoryName)).FullName;

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "statevia-action-host-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
