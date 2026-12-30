using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Actions.Abstractions.Visibility;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Execution;
using Statevia.Infrastructure.Modules;
using Statevia.Service.Api.Application.Actions.Catalog;
using Statevia.Service.Api.Application.Definition;
using Statevia.Service.Api.Hosting;
using Statevia.Service.Api.Tests.Application.Actions.Execution;

namespace Statevia.Service.Api.Tests.Application.Actions.Modules;

/// <summary><see cref="ModuleHost"/> の load / guard / isolation テスト。</summary>
public sealed class ModuleHostTests
{
    private const string OwnerTenantId = "00000000-0000-4000-8000-000000000001";

    /// <summary>discover → load → Catalog 登録が行える。</summary>
    [Fact]
    public async Task LoadAsync_WhenValidModule_RegistersActions()
    {
        // Arrange
        var modulesRoot = CreateModulesRootWithTestModule();
        var host = CreateHost(modulesRoot);

        // Act
        await host.Host.LoadAsync(OwnerTenantId, CancellationToken.None, filesystemTenantKey: "default");

        // Assert
        Assert.True(host.Catalog.Exists("test.module.echo"));
        Assert.True(host.Catalog.TryGetDescriptor("test.module.echo", out var descriptor));
        Assert.Equal(ActionVisibility.Tenant, descriptor!.Visibility);
        Assert.Equal(OwnerTenantId, descriptor.OwnerTenantId);
        Assert.Equal(ActionTrustLevel.Community, descriptor.TrustLevel);
        Assert.Equal(ActionSourceKind.Filesystem, descriptor.Source);
        Assert.NotNull(descriptor.Publisher);
        Assert.Equal("test.module", descriptor.Publisher!.PublisherId);
        Assert.True(host.Catalog.TryGetPublication("test.module.echo", out var publication));
        Assert.NotNull(publication);
        Assert.Equal("test.module.echo", publication!.Descriptor.ActionId);
        var loadRecord = host.LoadCatalog.GetRecords().Single();
        Assert.Equal(ModuleLoadStatus.Loaded, loadRecord.Status);
        Assert.NotNull(loadRecord.ModuleDescriptor);
        Assert.Equal("test.module.echo", Assert.Single(loadRecord.ModuleDescriptor!.ActionIds));
    }

    /// <summary>同一 moduleId + version + action の重複登録時は skip する。</summary>
    [Fact]
    public async Task LoadAsync_WhenDuplicateActionId_SkipsAndKeepsExisting()
    {
        // Arrange
        var modulesRoot = CreateModulesRootWithTestModule();
        var host = CreateHost(modulesRoot);
        host.Catalog.Register(
            new ActionDescriptor
            {
                ActionId = "test.module.echo",
                ModuleId = "test.module",
                Version = "1.0.0",
                TrustLevel = ActionTrustLevel.Trusted,
                Source = ActionSourceKind.Builtin,
                Visibility = ActionVisibility.Builtin,
            },
            new ActionCatalogEntry(InProcessFactory: _ => DefaultStateExecutor.Create(new StubState())));

        // Act
        await host.Host.LoadAsync(OwnerTenantId, CancellationToken.None, filesystemTenantKey: "default");

        // Assert
        Assert.True(host.Catalog.TryGetDescriptor("test.module", "1.0.0", "echo", out var descriptor));
        Assert.Equal(ActionTrustLevel.Trusted, descriptor!.TrustLevel);
        Assert.Equal(ModuleLoadStatus.Duplicate, host.LoadCatalog.GetRecords().Single().Status);
    }

    /// <summary>壊れた module があっても他 module の load は継続する。</summary>
    [Fact]
    public async Task LoadAsync_WhenOneModuleFails_IsolatesFailure()
    {
        // Arrange
        var modulesRoot = CreateTempDirectory();
        var brokenDirectory = TestModuleFiles.WriteModule(Path.Combine(modulesRoot, "default"), "broken-module");
        await File.WriteAllTextAsync(Path.Combine(brokenDirectory, TestModuleFiles.AssemblyFileName), "not-a-dll");

        TestModuleFiles.WriteModule(Path.Combine(modulesRoot, "default"));

        var host = CreateHost(modulesRoot);

        // Act
        await host.Host.LoadAsync(OwnerTenantId, CancellationToken.None, filesystemTenantKey: "default");

        // Assert
        Assert.True(host.Catalog.Exists("test.module.echo"));
        Assert.Contains(host.LoadCatalog.GetRecords(), record => record.Status == ModuleLoadStatus.Failed);
        Assert.Contains(host.LoadCatalog.GetRecords(), record => record.Status == ModuleLoadStatus.Loaded);
    }

    /// <summary>壊れた module の失敗理由は固定の文で、例外の本文とファイルのパスを含まない。</summary>
    [Fact]
    public async Task LoadAsync_WhenModuleFails_RecordsMessageWithoutPath()
    {
        // Arrange
        var modulesRoot = CreateTempDirectory();
        var brokenDirectory = TestModuleFiles.WriteModule(Path.Combine(modulesRoot, "default"), "broken-module");
        await File.WriteAllTextAsync(Path.Combine(brokenDirectory, TestModuleFiles.AssemblyFileName), "not-a-dll");
        var host = CreateHost(modulesRoot);

        // Act
        await host.Host.LoadAsync(OwnerTenantId, CancellationToken.None, filesystemTenantKey: "default");

        // Assert
        var failed = Assert.Single(host.LoadCatalog.GetRecords(), record => record.Status == ModuleLoadStatus.Failed);
        Assert.Equal("Failed to load module assembly (BadImageFormatException)", failed.Message);
        Assert.DoesNotContain(modulesRoot, failed.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>plugin action を参照する定義がコンパイルできる。</summary>
    [Fact]
    public async Task LoadAsync_WhenDefinitionUsesPluginAction_CompilesForOwnerTenant()
    {
        // Arrange
        var modulesRoot = CreateModulesRootWithTestModule();
        var host = CreateHost(modulesRoot);
        await host.Host.LoadAsync(OwnerTenantId, CancellationToken.None, filesystemTenantKey: "default");
        DefinitionCompilerService.RegisterBuiltinActions(host.Catalog);

        var provider = ActionExecutionTestSupport.CreateProvider(
            host.Catalog,
            Guid.Parse(OwnerTenantId),
            tenantKey: "default");
        var compiler = new DefinitionCompilerService(
            host.Catalog,
            provider.GetRequiredService<IActionVisibilityResolver>(),
            new DefinitionLoadStrategy(
                new StateWorkflowDefinitionLoader(),
                new NodesWorkflowDefinitionLoader()),
            provider,
            NullLogger<DefinitionCompilerService>.Instance);
        const string yaml = """
            workflow:
              name: plugin-test
            states:
              start:
                action: test.module.echo
                on:
                  Completed:
                    end: true
            """;

        // Act
        var tenantId = Guid.Parse(OwnerTenantId);
        var (compiled, _) = compiler.ValidateAndCompile("plugin-test", yaml, tenantId);

        // Assert
        Assert.NotNull(compiled.StateExecutorFactory.GetExecutor("start"));
    }

    /// <summary>有効署名かつ信頼フィンガープリントの module は Verified で登録される。</summary>
    [Fact]
    public async Task LoadAsync_WhenValidSignatureTrusted_RegistersAsVerified()
    {
        // Arrange
        var modulesRoot = CreateModulesRootWithTestModule();
        var moduleDirectory = Path.Combine(modulesRoot, "default", "test.module");
        using var rsa = ModuleSignatureTestHelper.CreateSigningKey();
        ModuleSignatureTestHelper.WriteSignatureFile(moduleDirectory, rsa, signerName: "Statevia Official");
        var host = CreateHost(modulesRoot, new ModuleSigningOptions
        {
            TrustedSignerFingerprints = [ModuleSignatureTestHelper.ComputeFingerprint(rsa)],
        });

        // Act
        await host.Host.LoadAsync(OwnerTenantId, CancellationToken.None, filesystemTenantKey: "default");

        // Assert
        Assert.True(host.Catalog.TryGetDescriptor("test.module.echo", out var descriptor));
        Assert.Equal(ActionTrustLevel.Verified, descriptor!.TrustLevel);
        Assert.NotNull(descriptor.Signature);
        Assert.Equal("Statevia Official", descriptor.Signature!.SignerName);
    }

    /// <summary>有効署名だが未許可フィンガープリントの module は Signed で登録される。</summary>
    [Fact]
    public async Task LoadAsync_WhenValidSignatureUntrusted_RegistersAsSigned()
    {
        // Arrange
        var modulesRoot = CreateModulesRootWithTestModule();
        var moduleDirectory = Path.Combine(modulesRoot, "default", "test.module");
        using var rsa = ModuleSignatureTestHelper.CreateSigningKey();
        ModuleSignatureTestHelper.WriteSignatureFile(moduleDirectory, rsa);
        var host = CreateHost(modulesRoot, new ModuleSigningOptions
        {
            TrustedSignerFingerprints = ["00DEADBEEF"],
        });

        // Act
        await host.Host.LoadAsync(OwnerTenantId, CancellationToken.None, filesystemTenantKey: "default");

        // Assert
        Assert.True(host.Catalog.TryGetDescriptor("test.module.echo", out var descriptor));
        Assert.Equal(ActionTrustLevel.Signed, descriptor!.TrustLevel);
        Assert.NotNull(descriptor.Signature);
    }

    /// <summary>RequireSignature=true で署名なし module は登録 skip される。</summary>
    [Fact]
    public async Task LoadAsync_WhenSignatureRequiredAndMissing_SkipsModule()
    {
        // Arrange
        var modulesRoot = CreateModulesRootWithTestModule();
        var host = CreateHost(modulesRoot, new ModuleSigningOptions { RequireSignature = true });

        // Act
        await host.Host.LoadAsync(OwnerTenantId, CancellationToken.None, filesystemTenantKey: "default");

        // Assert
        Assert.False(host.Catalog.Exists("test.module.echo"));
        Assert.Equal(ModuleLoadStatus.Skipped, host.LoadCatalog.GetRecords().Single().Status);
    }

    /// <summary><c>module.yaml</c> が無い、または Module の違反があれば <c>Skipped</c> にし、理由の種類だけを残す。</summary>
    [Theory]
    [InlineData(null, "module.yaml was rejected (ManifestMissing)")]
    [InlineData("secretKey: secret-value", "module.yaml was rejected (UnknownKey, MissingValue)")]
    public async Task LoadAsync_WhenManifestRejected_RecordsSkippedWithReasonOnly(string? manifest, string expectedMessage)
    {
        // Arrange
        var modulesRoot = CreateModulesRootWithTestModule();
        var manifestPath = Path.Combine(modulesRoot, "default", "test.module", ModuleManifest.FileName);
        File.Delete(manifestPath);
        if (manifest is not null)
        {
            await File.WriteAllTextAsync(manifestPath, manifest);
        }

        var host = CreateHost(modulesRoot);

        // Act
        await host.Host.LoadAsync(OwnerTenantId, CancellationToken.None, filesystemTenantKey: "default");

        // Assert
        Assert.False(host.Catalog.Exists("test.module.echo"));
        var record = Assert.Single(host.LoadCatalog.GetRecords());
        Assert.Equal((ModuleLoadStatus.Skipped, expectedMessage), (record.Status, record.Message));
    }

    /// <summary>一部の Action だけの違反では、違反の無い Action を登録し、登録しなかった件数を残す。</summary>
    [Fact]
    public async Task LoadAsync_WhenSomeActionsAreInvalid_RegistersOnlyValidActions()
    {
        // Arrange
        var modulesRoot = CreateModulesRootWithTestModule();
        await File.AppendAllTextAsync(
            Path.Combine(modulesRoot, "default", "test.module", ModuleManifest.FileName),
            """

              - actionId: wrong.prefix.action
                execution:
                  entrypoint: { assembly: test.module.dll, type: Some.Type }
                publication:
                  displayName: Wrong prefix
                  inputSchema: { type: object }
                  outputSchema: { type: object }
              - actionId: test.module.missingtype
                execution:
                  entrypoint: { assembly: test.module.dll, type: Some.Missing.Type }
                publication:
                  displayName: Missing type
                  inputSchema: { type: object }
                  outputSchema: { type: object }
            """);
        var host = CreateHost(modulesRoot);

        // Act
        await host.Host.LoadAsync(OwnerTenantId, CancellationToken.None, filesystemTenantKey: "default");

        // Assert
        var record = Assert.Single(host.LoadCatalog.GetRecords());
        Assert.Equal(
            (ModuleLoadStatus.Loaded, "Registered 1 action(s), 2 skipped, 0 duplicate"),
            (record.Status, record.Message));
        Assert.Equal(["test.module.echo"], record.ModuleDescriptor!.ActionIds);
        Assert.False(host.Catalog.Exists("test.module.missingtype"));
    }

    /// <summary>CLI の検査を通った zip は、展開した後の scan で登録される。</summary>
    [Fact]
    public async Task LoadAsync_WhenInstalledFromZip_RegistersActions()
    {
        // Arrange
        var modulesRoot = CreateTempDirectory();
        var zipPath = Path.Combine(CreateTempDirectory(), "test.module.zip");
        await File.WriteAllBytesAsync(zipPath, TestModuleFiles.BuildZip());
        ModuleZipInstaller.Install(zipPath, Path.Combine(modulesRoot, "default"));
        var host = CreateHost(modulesRoot);

        // Act
        await host.Host.LoadAsync(OwnerTenantId, CancellationToken.None, filesystemTenantKey: "default");

        // Assert
        Assert.True(host.Catalog.Exists("test.module.echo"));
    }

    /// <summary>ロード記録の SHA-256 は、起動口の DLL 以外のファイルが変わっても変わる。</summary>
    [Fact]
    public async Task LoadAsync_WhenOtherFileDiffers_RecordsDifferentSha256()
    {
        // Arrange
        var modulesRoot = CreateTempDirectory();
        TestModuleFiles.WriteModule(Path.Combine(modulesRoot, "default"), "a");
        var changed = TestModuleFiles.WriteModule(Path.Combine(modulesRoot, "default"), "b");
        await File.AppendAllTextAsync(Path.Combine(changed, ModuleManifest.FileName), "\n# changed\n");
        var host = CreateHost(modulesRoot);

        // Act
        await host.Host.LoadAsync(OwnerTenantId, CancellationToken.None, filesystemTenantKey: "default");

        // Assert
        Assert.Equal(2, host.LoadCatalog.GetRecords().Select(record => record.Sha256).Distinct().Count());
    }

    private static TestModuleHost CreateHost(string modulesRoot, ModuleSigningOptions? signingOptions = null)
    {
        var catalog = new InMemoryActionCatalog();
        var loadCatalog = new ModuleLoadCatalog();
        var source = new FilesystemModuleSource(
            new StubModulePathProvider(modulesRoot),
            NullLogger<FilesystemModuleSource>.Instance);
        var verifier = new ModuleSignatureVerifier(
            Options.Create(signingOptions ?? new ModuleSigningOptions()),
            NullLogger<ModuleSignatureVerifier>.Instance);
        var host = new ModuleHost(
            source,
            catalog,
            loadCatalog,
            verifier,
            Options.Create(new ModuleHostOptions()),
            NullLogger<ModuleHost>.Instance);
        return new TestModuleHost(host, catalog, loadCatalog);
    }

    private static string CreateModulesRootWithTestModule()
    {
        var modulesRoot = CreateTempDirectory();
        TestModuleFiles.WriteModule(Path.Combine(modulesRoot, "default"));
        return modulesRoot;
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "statevia-modules-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class StubState : IState<object?, object?>
    {
        public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
            Task.FromResult<object?>(null);
    }

    private sealed class StubModulePathProvider(string modulesRoot) : IResolvedModulePathProvider
    {
        public string ModulesRoot { get; } = modulesRoot;
    }

    private sealed record TestModuleHost(ModuleHost Host, InMemoryActionCatalog Catalog, ModuleLoadCatalog LoadCatalog);
}
