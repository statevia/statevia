using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Statevia.Infrastructure.Modules;
using Statevia.Service.Api.Application.Actions.Catalog;

namespace Statevia.Service.Api.Tests.Application.Actions.Modules;

/// <summary><see cref="OciModuleSource"/> の materialize・射影・隔離、および取得→load 結合の単体テスト。</summary>
public sealed class OciModuleSourceTests
{
    private const string OwnerTenantId = "00000000-0000-4000-8000-000000000001";

    /// <summary>設定された artifact を materialize し、oci ラベル付きで discover する。</summary>
    [Fact]
    public async Task DiscoverAsync_WhenArtifactConfigured_MaterializesAndProjects()
    {
        // Arrange
        var fetcher = new FakeOciArtifactFetcher();
        fetcher.SetModule("ghcr.io", "myorg/test.module", "1.0.0", TestModuleFiles.BuildZip(), "sha256:abc123");
        var sut = CreateSut(fetcher, new OciModuleSourceOptions
        {
            Enabled = true,
            Artifacts =
            [
                new OciModuleArtifactOptions
                {
                    Registry = "ghcr.io",
                    Repository = "myorg/test.module",
                    Reference = "1.0.0",
                },
            ],
        });

        // Act
        var discovered = await sut.DiscoverAsync(CancellationToken.None);

        // Assert
        var module = Assert.Single(discovered);
        Assert.Equal("test.module", module.ModuleDirectoryName);
        Assert.True(File.Exists(Path.Combine(module.ModuleDirectory, ModuleManifest.FileName)));
        Assert.Equal("oci:ghcr.io/myorg/test.module:1.0.0", module.SourceLabel);
    }

    /// <summary>artifact 未設定なら取得を行わず空を返す。</summary>
    [Fact]
    public async Task DiscoverAsync_WhenNoArtifacts_ReturnsEmpty()
    {
        // Arrange
        var sut = CreateSut(new FakeOciArtifactFetcher(), new OciModuleSourceOptions { Enabled = true });

        // Act
        var discovered = await sut.DiscoverAsync(CancellationToken.None);

        // Assert
        Assert.Empty(discovered);
    }

    /// <summary>registry / repository / reference が欠落した artifact は取得せず skip する。</summary>
    [Fact]
    public async Task DiscoverAsync_WhenConfigIncomplete_SkipsArtifact()
    {
        // Arrange
        var fetcher = new FakeOciArtifactFetcher();
        var sut = CreateSut(fetcher, new OciModuleSourceOptions
        {
            Enabled = true,
            Artifacts = [new OciModuleArtifactOptions { Registry = "ghcr.io", Reference = "1.0.0" }],
        });

        // Act
        var discovered = await sut.DiscoverAsync(CancellationToken.None);

        // Assert
        Assert.Empty(discovered);
        Assert.Equal(0, fetcher.FetchCount);
    }

    /// <summary>1 artifact の取得失敗は他 artifact の materialize を妨げない。</summary>
    [Fact]
    public async Task DiscoverAsync_WhenOneArtifactFails_IsolatesFailure()
    {
        // Arrange
        var fetcher = new FakeOciArtifactFetcher();
        fetcher.SetFailure("ghcr.io", "myorg/broken", "1.0.0");
        fetcher.SetModule("ghcr.io", "myorg/test.module", "1.0.0", TestModuleFiles.BuildZip(), "sha256:def456");
        var sut = CreateSut(fetcher, new OciModuleSourceOptions
        {
            Enabled = true,
            Artifacts =
            [
                new OciModuleArtifactOptions { Registry = "ghcr.io", Repository = "myorg/broken", Reference = "1.0.0" },
                new OciModuleArtifactOptions { Registry = "ghcr.io", Repository = "myorg/test.module", Reference = "1.0.0" },
            ],
        });

        // Act
        var discovered = await sut.DiscoverAsync(CancellationToken.None);

        // Assert
        var module = Assert.Single(discovered);
        Assert.Equal("test.module", module.ModuleDirectoryName);
    }

    /// <summary>Priority は設定値を返す。</summary>
    [Fact]
    public void Priority_ReturnsConfiguredValue()
    {
        // Arrange
        var sut = CreateSut(new FakeOciArtifactFetcher(), new OciModuleSourceOptions { Enabled = true, Priority = 42 });

        // Act / Assert
        Assert.Equal(42, sut.Priority);
    }

    /// <summary>OCI 取得 → materialize → ModuleHost load → Catalog 登録までが通る。</summary>
    [Fact]
    public async Task DiscoverAsync_ThenModuleHostLoad_RegistersActions()
    {
        // Arrange
        var fetcher = new FakeOciArtifactFetcher();
        fetcher.SetModule("ghcr.io", "myorg/test.module", "1.0.0", TestModuleFiles.BuildZip(), "sha256:feed01");
        var sut = CreateSut(fetcher, new OciModuleSourceOptions
        {
            Enabled = true,
            Artifacts =
            [
                new OciModuleArtifactOptions { Registry = "ghcr.io", Repository = "myorg/test.module", Reference = "1.0.0" },
            ],
        });
        var catalog = new InMemoryActionCatalog();
        var host = CreateModuleHost(catalog);

        // Act
        var discovered = await sut.DiscoverAsync(CancellationToken.None);
        foreach (var module in discovered)
        {
            host.LoadDiscoveredModule(module, OwnerTenantId);
        }

        // Assert
        Assert.True(catalog.Exists("test.module.echo"));
    }

    /// <summary>同一 digest がキャッシュ済みなら 2 回目の discover でレイヤ blob 取得をスキップする。</summary>
    [Fact]
    public async Task DiscoverAsync_WhenDigestCached_SkipsLayerBlobFetch()
    {
        // Arrange
        var fetcher = new FakeOciArtifactFetcher();
        fetcher.SetModule("ghcr.io", "myorg/test.module", "1.0.0", TestModuleFiles.BuildZip(), "sha256:cache01");
        var cacheRoot = CreateTempDirectory();
        var options = new OciModuleSourceOptions
        {
            Enabled = true,
            CacheRoot = cacheRoot,
            Artifacts =
            [
                new OciModuleArtifactOptions { Registry = "ghcr.io", Repository = "myorg/test.module", Reference = "1.0.0" },
            ],
        };
        var sut = CreateSut(fetcher, options);

        // Act
        var first = await sut.DiscoverAsync(CancellationToken.None);
        var second = await sut.DiscoverAsync(CancellationToken.None);

        // Assert
        Assert.Single(first);
        Assert.Single(second);
        Assert.Equal(2, fetcher.ResolveCount);
        Assert.Equal(1, fetcher.FetchCount);
        Assert.Equal(first[0].ModuleDirectory, second[0].ModuleDirectory);
    }

    /// <summary>digest 参照でキャッシュ済みなら Resolve / Fetch とも呼ばず再利用する。</summary>
    [Fact]
    public async Task DiscoverAsync_WhenDigestReferenceCached_SkipsResolveAndFetch()
    {
        // Arrange
        const string digest = "sha256:direct01";
        var fetcher = new FakeOciArtifactFetcher();
        fetcher.SetModule("ghcr.io", "myorg/test.module", digest, TestModuleFiles.BuildZip(), digest);
        var cacheRoot = CreateTempDirectory();
        var options = new OciModuleSourceOptions
        {
            Enabled = true,
            CacheRoot = cacheRoot,
            Artifacts =
            [
                new OciModuleArtifactOptions { Registry = "ghcr.io", Repository = "myorg/test.module", Reference = digest },
            ],
        };
        var sut = CreateSut(fetcher, options);

        // Act — 1 回目で materialize、2 回目は digest 参照のため Resolve も Fetch も不要
        _ = await sut.DiscoverAsync(CancellationToken.None);
        fetcher.ResetCounts();
        var second = await sut.DiscoverAsync(CancellationToken.None);

        // Assert
        Assert.Single(second);
        Assert.Equal(0, fetcher.ResolveCount);
        Assert.Equal(0, fetcher.FetchCount);
    }

    /// <summary>直下にファイルを置いた zip は、何度取得しても、リポジトリ名の同じディレクトリに展開する。</summary>
    [Fact]
    public async Task DiscoverAsync_WhenFlatZipRefetched_UsesSameDirectory()
    {
        // Arrange
        var fetcher = new FakeOciArtifactFetcher();
        fetcher.SetModule(
            "ghcr.io", "myorg/test.module", "1.0.0", TestModuleFiles.BuildZip(includeManifest: false, flat: true), "sha256:flat01");
        var sut = CreateSut(fetcher, new OciModuleSourceOptions
        {
            Enabled = true,
            Artifacts =
            [
                new OciModuleArtifactOptions
                {
                    Registry = "ghcr.io",
                    Repository = "myorg/test.module",
                    Reference = "1.0.0",
                },
            ],
        });

        // Act
        var first = Assert.Single(await sut.DiscoverAsync(CancellationToken.None));
        var second = Assert.Single(await sut.DiscoverAsync(CancellationToken.None));

        // Assert
        Assert.Equal("test.module", first.ModuleDirectoryName);
        Assert.Equal(first.ModuleDirectory, second.ModuleDirectory);
    }

    /// <summary><c>module.yaml</c> の無い Module も渡し、ModuleHost がロード記録に理由を残す。</summary>
    [Fact]
    public async Task DiscoverAsync_WhenManifestMissing_LetsModuleHostRecordReason()
    {
        // Arrange
        var fetcher = new FakeOciArtifactFetcher();
        fetcher.SetModule("ghcr.io", "myorg/test.module", "1.0.0", TestModuleFiles.BuildZip(includeManifest: false), "sha256:nomanifest01");
        var sut = CreateSut(fetcher, new OciModuleSourceOptions
        {
            Enabled = true,
            Artifacts =
            [
                new OciModuleArtifactOptions
                {
                    Registry = "ghcr.io",
                    Repository = "myorg/test.module",
                    Reference = "1.0.0",
                },
            ],
        });
        var loadCatalog = new ModuleLoadCatalog();
        var host = CreateModuleHost(new InMemoryActionCatalog(), loadCatalog);

        // Act
        var module = Assert.Single(await sut.DiscoverAsync(CancellationToken.None));
        host.LoadDiscoveredModule(module, OwnerTenantId);

        // Assert
        var record = Assert.Single(loadCatalog.GetRecords());
        Assert.Equal(ModuleLoadStatus.Skipped, record.Status);
        Assert.Equal("module.yaml was rejected (ManifestMissing)", record.Message);
    }

    private static OciModuleSource CreateSut(IOciArtifactFetcher fetcher, OciModuleSourceOptions options)
    {
        options.CacheRoot ??= CreateTempDirectory();
        return new OciModuleSource(
            Options.Create(options),
            fetcher,
            new StubHostEnvironment(CreateTempDirectory()),
            NullLogger<OciModuleSource>.Instance);
    }

    private static ModuleHost CreateModuleHost(InMemoryActionCatalog catalog, ModuleLoadCatalog? loadCatalog = null)
    {
        var verifier = new ModuleSignatureVerifier(
            Options.Create(new ModuleSigningOptions()),
            NullLogger<ModuleSignatureVerifier>.Instance);
        return new ModuleHost(
            new EmptyModuleSource(),
            catalog,
            loadCatalog ?? new ModuleLoadCatalog(),
            verifier,
            Options.Create(new ModuleHostOptions()),
            NullLogger<ModuleHost>.Instance);
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "statevia-oci-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class FakeOciArtifactFetcher : IOciArtifactFetcher
    {
        private readonly Dictionary<string, OciFetchedModule> _modules = new(StringComparer.Ordinal);
        private readonly HashSet<string> _failures = new(StringComparer.Ordinal);

        public int FetchCount { get; private set; }

        public int ResolveCount { get; private set; }

        public void SetModule(string registry, string repository, string reference, byte[] layerZip, string digest) =>
            _modules[Key(registry, repository, reference)] = new OciFetchedModule(layerZip, digest);

        public void SetFailure(string registry, string repository, string reference) =>
            _failures.Add(Key(registry, repository, reference));

        public void ResetCounts()
        {
            FetchCount = 0;
            ResolveCount = 0;
        }

        public Task<string> ResolveManifestDigestAsync(OciModuleReference reference, CancellationToken cancellationToken)
        {
            ResolveCount++;
            var key = Key(reference.Registry, reference.Repository, reference.Reference);
            if (_failures.Contains(key))
            {
                throw new InvalidOperationException($"Simulated resolve failure for '{reference.Label}'.");
            }

            return Task.FromResult(_modules[key].ManifestDigest);
        }

        public Task<OciFetchedModule> FetchModuleAsync(OciModuleReference reference, CancellationToken cancellationToken)
        {
            FetchCount++;
            var key = Key(reference.Registry, reference.Repository, reference.Reference);
            if (_failures.Contains(key))
            {
                throw new InvalidOperationException($"Simulated fetch failure for '{reference.Label}'.");
            }

            return Task.FromResult(_modules[key]);
        }

        private static string Key(string registry, string repository, string reference) =>
            $"{registry}/{repository}:{reference}";
    }

    private sealed class EmptyModuleSource : IModuleSource
    {
        public int Priority => 0;

        public Task<IReadOnlyList<DiscoveredModule>> DiscoverAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DiscoveredModule>>(Array.Empty<DiscoveredModule>());
    }

    private sealed class StubHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string ApplicationName { get; set; } = "Statevia.Service.Api.Tests";
        public string EnvironmentName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
