using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Statevia.Service.ActionHost.Modules;

namespace Statevia.Service.ActionHost.Tests;

/// <summary><see cref="ActionHostModuleLoader"/> の統合テスト。</summary>
public sealed class ActionHostModuleLoaderTests
{
    /// <summary>有効な module を load すると Action が登録される。</summary>
    [Fact]
    public void LoadAll_WhenValidModulePresent_RegistersActions()
    {
        // Arrange
        using var factory = new ActionHostWebApplicationFactory();
        var registry = factory.Services.GetRequiredService<ActionHostActionRegistry>();

        // Act
        // StartupService が起動時に load 済み
        var loaded = registry.TryGet("test.module.echo", out var registration);

        // Assert
        Assert.True(loaded);
        Assert.NotNull(registration);
        Assert.Equal("test.module", registration.ModuleId);
    }

    /// <summary>同一 actionId の二重登録はスキップされる。</summary>
    [Fact]
    public void LoadAll_WhenDuplicateActionExists_KeepsFirstRegistration()
    {
        // Arrange
        var modulesRoot = TestModuleLayout.CopyBuiltModule("test.module");
        TestModuleLayout.CopyBuiltModule("test.module.copy", modulesRoot);
        using var factory = ActionHostWebApplicationFactory.ForModulesRoot(modulesRoot);
        var registry = factory.Services.GetRequiredService<ActionHostActionRegistry>();

        // Act
        var count = registry.Count;

        // Assert
        Assert.Equal(1, count);
        Assert.True(registry.TryGet("test.module.echo", out _));
    }

    /// <summary><c>module.yaml</c> の無い Module は登録しない。</summary>
    [Fact]
    public void LoadAll_WhenManifestMissing_SkipsModule()
    {
        // Arrange
        var modulesRoot = TestModuleLayout.CopyBuiltModule();
        File.Delete(Path.Combine(modulesRoot, "default", "test.module", "module.yaml"));
        using var factory = ActionHostWebApplicationFactory.ForModulesRoot(modulesRoot);
        var registry = factory.Services.GetRequiredService<ActionHostActionRegistry>();

        // Act
        var count = registry.Count;

        // Assert
        Assert.Equal(0, count);
    }

    /// <summary>実行器は、実行のたびに新しく作る。</summary>
    [Fact]
    public void LoadAll_RegistersFactoryThatCreatesNewExecutorEachTime()
    {
        // Arrange
        using var factory = new ActionHostWebApplicationFactory();
        var registry = factory.Services.GetRequiredService<ActionHostActionRegistry>();
        Assert.True(registry.TryGet("test.module.echo", out var registration));

        // Act
        var first = registration!.CreateExecutor();
        var second = registration.CreateExecutor();

        // Assert
        Assert.NotSame(first, second);
    }

    /// <summary>不正な Action 登録はスキップされ、有効な Action のみ登録される。</summary>
    [Fact]
    public void LoadAll_WhenMalformedModulePresent_RegistersOnlyValidActions()
    {
        // Arrange
        var modulesRoot = TestModuleLayout.CopyBuiltModule(
            "malformed.module",
            fixtureName: "MalformedActionModule",
            assemblyFileName: "malformed.module.dll");
        using var factory = ActionHostWebApplicationFactory.ForModulesRoot(modulesRoot);
        var registry = factory.Services.GetRequiredService<ActionHostActionRegistry>();

        // Act
        var count = registry.Count;

        // Assert
        Assert.Equal(1, count);
        Assert.True(registry.TryGet("malformed.module.good", out _));
        Assert.False(registry.TryGet("wrong.prefix.action", out _));
    }

    /// <summary>起動口の型に公開コンストラクタが無い Action は登録しない。</summary>
    [Fact]
    public void LoadAll_WhenEntrypointHasNoPublicConstructor_SkipsAction()
    {
        // Arrange
        var modulesRoot = TestModuleLayout.CopyBuiltModule(
            "private.ctor",
            fixtureName: "PrivateCtorActionModule",
            assemblyFileName: "private.ctor.dll");
        using var factory = ActionHostWebApplicationFactory.ForModulesRoot(modulesRoot);
        var registry = factory.Services.GetRequiredService<ActionHostActionRegistry>();

        // Act
        var count = registry.Count;

        // Assert
        Assert.Equal(0, count);
    }

    /// <summary>破損 DLL は load 失敗としてスキップされる。</summary>
    [Fact]
    public void LoadAll_WhenCorruptDllPresent_SkipsModule()
    {
        // Arrange
        var modulesRoot = TestModuleLayout.CopyBuiltModule();
        File.WriteAllText(Path.Combine(modulesRoot, "default", "test.module", "test.module.dll"), "not-a-valid-assembly");
        using var factory = ActionHostWebApplicationFactory.ForModulesRoot(modulesRoot);
        var registry = factory.Services.GetRequiredService<ActionHostActionRegistry>();

        // Act
        var count = registry.Count;

        // Assert
        Assert.Equal(0, count);
    }

    /// <summary>ModulesPath 未設定時は環境変数から modules ルートを解決する。</summary>
    [Fact]
    public void LoadAll_WhenModulesPathUnset_UsesEnvironmentVariable()
    {
        // Arrange
        var modulesRoot = TestModuleLayout.CopyBuiltModule("test.module");
        using var factory = ActionHostWebApplicationFactory.ForEnvironmentModulesRoot(modulesRoot);
        var registry = factory.Services.GetRequiredService<ActionHostActionRegistry>();

        // Act
        var loaded = registry.TryGet("test.module.echo", out _);

        // Assert
        Assert.True(loaded);
    }

    /// <summary>設定の ModulesPath と環境変数の両方があるときは、環境変数の modules ルートを読む。</summary>
    [Fact]
    public void LoadAll_WhenModulesPathAndEnvironmentVariableSet_PrefersEnvironmentVariable()
    {
        // Arrange
        var environmentModulesRoot = TestModuleLayout.CopyBuiltModule("test.module");
        var configuredModulesRoot = TestModuleLayout.CopyBuiltModule(
            "malformed.module",
            fixtureName: "MalformedActionModule",
            assemblyFileName: "malformed.module.dll");
        using var factory = ActionHostWebApplicationFactory.ForEnvironmentModulesRoot(
            environmentModulesRoot,
            configuredModulesRoot);
        var registry = factory.Services.GetRequiredService<ActionHostActionRegistry>();

        // Act
        var environmentModuleLoaded = registry.TryGet("test.module.echo", out _);
        var configuredModuleLoaded = registry.TryGet("malformed.module.good", out _);

        // Assert
        Assert.True(environmentModuleLoaded);
        Assert.False(configuredModuleLoaded);
    }

    /// <summary>相対 ModulesPath は content root 基準で解決される。</summary>
    [Fact]
    public void LoadAll_WhenRelativeModulesPathConfigured_RegistersActions()
    {
        // Arrange
        var contentRoot = CreateTempDirectory();
        const string relativeModulesDirectory = "relative-modules";
        using var factory = ActionHostWebApplicationFactory.ForRelativeModulesRoot(
            contentRoot,
            relativeModulesDirectory);
        var registry = factory.Services.GetRequiredService<ActionHostActionRegistry>();

        // Act
        var loaded = registry.TryGet("test.module.echo", out _);

        // Assert
        Assert.True(loaded);
    }

    /// <summary>ListenUrl 設定は Options にバインドされる。</summary>
    [Fact]
    public void Configure_WhenListenUrlSet_ExposesOptionValue()
    {
        // Arrange
        const string listenUrl = "http://127.0.0.1:5999";
        using var factory = ActionHostWebApplicationFactory.WithListenUrl(listenUrl);
        var options = factory.Services.GetRequiredService<IOptions<ActionHostOptions>>().Value;

        // Act
        var configuredListenUrl = options.ListenUrl;

        // Assert
        Assert.Equal(listenUrl, configuredListenUrl);
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "statevia-action-host-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
