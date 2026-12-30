using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Statevia.Infrastructure.Modules;
using Statevia.Service.Api.Application.Actions.Catalog;

namespace Statevia.Service.Api.Tests.Application.Actions.Modules;

/// <summary>リモートの取得元を読む <see cref="ModuleHost.LoadAsync"/> が並行に走るときのテスト。</summary>
public sealed class ModuleHostConcurrentRemoteLoadTests
{
    private const string OwnerTenantId = "00000000-0000-4000-8000-000000000001";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>並行に reload しても、先に登録した Module のキャッシュを、後の reload が消さない。</summary>
    [Fact]
    public async Task LoadAsync_WhenRemoteLoadsOverlap_KeepsCacheOfRegisteredModule()
    {
        // Arrange
        var fetcher = new GatedOciArtifactFetcher();
        var loadCatalog = new ModuleLoadCatalog();
        var host = CreateHost(fetcher, loadCatalog);

        // Act: 1 回目が取得の途中のうちに 2 回目を始め、1 回目が登録まで終わってから 2 回目を進める。
        var first = LoadRemoteAsync(host, CancellationToken.None);
        await fetcher.FirstFetchStarted.WaitAsync(Timeout);
        var second = LoadRemoteAsync(host, CancellationToken.None);
        fetcher.ReleaseFirstFetch();
        await first.WaitAsync(Timeout);
        fetcher.ReleaseLaterFetches();
        await second.WaitAsync(Timeout);

        // Assert
        var record = Assert.Single(loadCatalog.GetRecords());
        Assert.Equal(ModuleLoadStatus.Loaded, record.Status);
        Assert.True(File.Exists(Path.Combine(record.ModuleDirectory, ModuleManifest.FileName)));
        Assert.True(File.Exists(Path.Combine(record.ModuleDirectory, TestModuleFiles.AssemblyFileName)));
        Assert.Equal(1, fetcher.FetchCount);
    }

    /// <summary>ほかの reload の終わりを待っている間もキャンセルでき、その後の reload は動く。</summary>
    [Fact]
    public async Task LoadAsync_WhenCanceledWhileWaiting_ThrowsAndLeavesHostUsable()
    {
        // Arrange
        var fetcher = new GatedOciArtifactFetcher();
        var loadCatalog = new ModuleLoadCatalog();
        var host = CreateHost(fetcher, loadCatalog);
        using var cancellation = new CancellationTokenSource();
        var first = LoadRemoteAsync(host, CancellationToken.None);
        await fetcher.FirstFetchStarted.WaitAsync(Timeout);
        var waiting = LoadRemoteAsync(host, cancellation.Token);

        // Act
        await cancellation.CancelAsync();
        var exception = await Record.ExceptionAsync(() => waiting.WaitAsync(Timeout));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(exception);
        Assert.False(first.IsCompleted);
        Assert.Equal(1, fetcher.FetchCount);
        fetcher.ReleaseFirstFetch();
        await first.WaitAsync(Timeout);
        await LoadRemoteAsync(host, CancellationToken.None).WaitAsync(Timeout);
        Assert.Equal(ModuleLoadStatus.Loaded, Assert.Single(loadCatalog.GetRecords()).Status);
    }

    /// <summary>取得の途中でキャンセルした reload は、次の reload を止めたままにしない。</summary>
    [Fact]
    public async Task LoadAsync_WhenCanceledDuringFetch_LetsNextLoadRun()
    {
        // Arrange
        var fetcher = new GatedOciArtifactFetcher();
        var loadCatalog = new ModuleLoadCatalog();
        var host = CreateHost(fetcher, loadCatalog);
        fetcher.ReleaseLaterFetches();
        using var cancellation = new CancellationTokenSource();
        var first = LoadRemoteAsync(host, cancellation.Token);
        await fetcher.FirstFetchStarted.WaitAsync(Timeout);

        // Act
        await cancellation.CancelAsync();
        var exception = await Record.ExceptionAsync(() => first.WaitAsync(Timeout));
        await LoadRemoteAsync(host, CancellationToken.None).WaitAsync(Timeout);

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(exception);
        Assert.Equal(ModuleLoadStatus.Loaded, Assert.Single(loadCatalog.GetRecords()).Status);
    }

    /// <summary>リモートを読まない load は、リモートの取得が終わるのを待たない。</summary>
    [Fact]
    public async Task LoadAsync_WhenFilesystemOnly_DoesNotWaitForRemoteLoad()
    {
        // Arrange
        var fetcher = new GatedOciArtifactFetcher();
        var host = CreateHost(fetcher, new ModuleLoadCatalog());
        var remote = LoadRemoteAsync(host, CancellationToken.None);
        await fetcher.FirstFetchStarted.WaitAsync(Timeout);

        // Act
        await host.LoadAsync(
            OwnerTenantId, CancellationToken.None, filesystemTenantKey: "default", discoverRemote: false).WaitAsync(Timeout);

        // Assert
        Assert.False(remote.IsCompleted);
        fetcher.ReleaseFirstFetch();
        await remote.WaitAsync(Timeout);
    }

    private static Task LoadRemoteAsync(ModuleHost host, CancellationToken cancellationToken) =>
        host.LoadAsync(OwnerTenantId, cancellationToken, discoverFilesystem: false, discoverRemote: true);

    private static ModuleHost CreateHost(IOciArtifactFetcher fetcher, ModuleLoadCatalog loadCatalog)
    {
        var contentRoot = Directory.CreateTempSubdirectory("statevia-concurrent-load-").FullName;
        var remoteSource = new OciModuleSource(
            Options.Create(new OciModuleSourceOptions
            {
                Enabled = true,
                Artifacts =
                [
                    new OciModuleArtifactOptions
                    {
                        Registry = "ghcr.io",
                        Repository = "myorg/test.module",
                        Reference = GatedOciArtifactFetcher.Digest,
                    },
                ],
            }),
            fetcher,
            new StubHostEnvironment(contentRoot),
            NullLogger<OciModuleSource>.Instance);
        return new ModuleHost(
            new CompositeModuleSource([remoteSource], NullLogger<CompositeModuleSource>.Instance),
            new InMemoryActionCatalog(),
            loadCatalog,
            new ModuleSignatureVerifier(
                Options.Create(new ModuleSigningOptions()),
                NullLogger<ModuleSignatureVerifier>.Instance),
            Options.Create(new ModuleHostOptions()),
            NullLogger<ModuleHost>.Instance);
    }

    /// <summary>取得をテストが許すまで待たせる fetcher。1 回目と 2 回目以降を別々に許す。</summary>
    private sealed class GatedOciArtifactFetcher : IOciArtifactFetcher
    {
        public const string Digest = "sha256:concurrent01";

        private readonly byte[] _layerZip = TestModuleFiles.BuildZip();
        private readonly TaskCompletionSource _firstFetchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstFetchGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _laterFetchGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _fetchCount;

        public int FetchCount => Volatile.Read(ref _fetchCount);

        public Task FirstFetchStarted => _firstFetchStarted.Task;

        public void ReleaseFirstFetch() => _firstFetchGate.TrySetResult();

        public void ReleaseLaterFetches() => _laterFetchGate.TrySetResult();

        public Task<string> ResolveManifestDigestAsync(OciModuleReference reference, CancellationToken cancellationToken) =>
            Task.FromResult(Digest);

        public async Task<OciFetchedModule> FetchModuleAsync(OciModuleReference reference, CancellationToken cancellationToken)
        {
            var isFirst = Interlocked.Increment(ref _fetchCount) == 1;
            if (isFirst)
            {
                _firstFetchStarted.TrySetResult();
            }

            await (isFirst ? _firstFetchGate : _laterFetchGate).Task.WaitAsync(cancellationToken);
            return new OciFetchedModule(_layerZip, Digest);
        }
    }

    private sealed class StubHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string ApplicationName { get; set; } = "Statevia.Service.Api.Tests";
        public string EnvironmentName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
