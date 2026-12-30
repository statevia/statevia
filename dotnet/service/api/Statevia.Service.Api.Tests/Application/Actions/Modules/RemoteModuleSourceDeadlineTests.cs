using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Statevia.Infrastructure.Modules;
using System.IO.Compression;

namespace Statevia.Service.Api.Tests.Application.Actions.Modules;

/// <summary>リモートの取得元（OCI / S3 / Git）の、artifact 1 件ごとの期限の単体テスト。</summary>
/// <remarks>どのテストも、1 件目に止まる artifact、2 件目に正常な artifact を設定する。</remarks>
public sealed class RemoteModuleSourceDeadlineTests
{
    private const string StalledName = "stalled.module";
    private const string CommitSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    /// <summary>取得が終わらないままテストが止まるのを防ぐ上限。通常は届かない。</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    /// <summary>取得が期限を過ぎたら、その artifact だけを失敗としてログに残し、次の artifact は取得する。</summary>
    [Theory]
    [InlineData("oci")]
    [InlineData("s3")]
    [InlineData("git")]
    public async Task DiscoverAsync_WhenArtifactExceedsDeadline_IsolatesFailure(string sourceType)
    {
        // Arrange
        var logger = new CollectingLogger();
        var fetcher = new StallingFetcher(token => Task.Delay(Timeout.InfiniteTimeSpan, token));
        var sut = CreateSource(sourceType, fetcher, logger, TimeSpan.FromMilliseconds(200));

        // Act
        var discovered = await sut.DiscoverAsync(CancellationToken.None).WaitAsync(HangGuard);

        // Assert
        Assert.Equal("test.module", Assert.Single(discovered).ModuleDirectoryName);
        var (message, exception) = Assert.Single(logger.Errors);
        Assert.Contains(StalledName, message, StringComparison.Ordinal);
        Assert.IsType<TimeoutException>(exception);
        Assert.Contains("deadline", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>取得元のクライアント自身が期限切れになったときも、その artifact だけの失敗にする。</summary>
    [Theory]
    [InlineData("oci")]
    [InlineData("s3")]
    [InlineData("git")]
    public async Task DiscoverAsync_WhenClientTimesOut_IsolatesFailure(string sourceType)
    {
        // Arrange
        var logger = new CollectingLogger();
        var fetcher = new StallingFetcher(
            _ => throw new TaskCanceledException("HttpClient.Timeout", new TimeoutException()));
        var sut = CreateSource(sourceType, fetcher, logger, MaterializingModuleSourceBase.DefaultArtifactDeadline);

        // Act
        var discovered = await sut.DiscoverAsync(CancellationToken.None).WaitAsync(HangGuard);

        // Assert
        Assert.Equal("test.module", Assert.Single(discovered).ModuleDirectoryName);
        Assert.IsType<TimeoutException>(Assert.Single(logger.Errors).Exception);
    }

    /// <summary>呼び出し元のキャンセルは例外のまま返し、取得の失敗として記録せず、次の artifact も取得しない。</summary>
    [Theory]
    [InlineData("oci")]
    [InlineData("s3")]
    [InlineData("git")]
    public async Task DiscoverAsync_WhenCallerCancels_ThrowsOperationCanceled(string sourceType)
    {
        // Arrange
        using var caller = new CancellationTokenSource();
        var logger = new CollectingLogger();
        var fetcher = new StallingFetcher(async token =>
        {
            await caller.CancelAsync();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        var sut = CreateSource(sourceType, fetcher, logger, MaterializingModuleSourceBase.DefaultArtifactDeadline);

        // Act
        var act = () => sut.DiscoverAsync(caller.Token).WaitAsync(HangGuard);

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(act);
        Assert.Empty(logger.Errors);
        Assert.Equal(1, fetcher.FetchCount);
    }

    private static MaterializingModuleSourceBase CreateSource(
        string sourceType,
        StallingFetcher fetcher,
        CollectingLogger logger,
        TimeSpan deadline)
    {
        var environment = new StubHostEnvironment(
            Directory.CreateTempSubdirectory("statevia-deadline-test-").FullName);
        return sourceType switch
        {
            "oci" => new OciModuleSource(
                Options.Create(new OciModuleSourceOptions
                {
                    Artifacts =
                    [
                        new() { Registry = "ghcr.io", Repository = $"acme/{StalledName}", Reference = "1.0.0" },
                        new() { Registry = "ghcr.io", Repository = "acme/test.module", Reference = "1.0.0" },
                    ],
                }),
                fetcher,
                environment,
                logger)
            { ArtifactDeadline = deadline },
            "s3" => new S3ModuleSource(
                Options.Create(new S3ModuleSourceOptions
                {
                    Artifacts =
                    [
                        new() { Bucket = "modules", Key = $"{StalledName}.zip", Region = "ap-northeast-1" },
                        new() { Bucket = "modules", Key = "test.module.zip", Region = "ap-northeast-1" },
                    ],
                }),
                fetcher,
                environment,
                logger)
            { ArtifactDeadline = deadline },
            "git" => new GitModuleSource(
                Options.Create(new GitModuleSourceOptions
                {
                    Artifacts = [CreateGitArtifact($"dist/{StalledName}.zip"), CreateGitArtifact("dist/test.module.zip")],
                }),
                fetcher,
                environment,
                logger)
            { ArtifactDeadline = deadline },
            _ => throw new ArgumentOutOfRangeException(nameof(sourceType), sourceType, "未対応の取得元。"),
        };
    }

    private static GitModuleArtifactOptions CreateGitArtifact(string modulePath) =>
        new() { Host = "github.com", Owner = "acme", Repository = "modules", Ref = "main", ModulePath = modulePath };

    private static byte[] BuildGitArchive()
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = archive.CreateEntry("acme-modules-aaaaaaa/dist/test.module.zip").Open();
            entry.Write(TestModuleFiles.BuildZip());
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// <see cref="StalledName"/> を含む参照では、本体の取得で渡された処理を待つ fetcher。ほかの参照には正常な Module を返す。
    /// </summary>
    private sealed class StallingFetcher(Func<CancellationToken, Task> stall)
        : IOciArtifactFetcher, IS3ArtifactFetcher, IGitArtifactFetcher
    {
        public int FetchCount { get; private set; }

        public Task<string> ResolveManifestDigestAsync(OciModuleReference reference, CancellationToken cancellationToken) =>
            Task.FromResult($"sha256:{reference.Repository.Split('/')[^1]}");

        public Task<string> ResolveContentIdentityAsync(S3ModuleReference reference, CancellationToken cancellationToken) =>
            Task.FromResult($"etag:{reference.Key}");

        public Task<string> ResolveCommitShaAsync(GitModuleReference reference, CancellationToken cancellationToken) =>
            Task.FromResult(CommitSha);

        public async Task<OciFetchedModule> FetchModuleAsync(OciModuleReference reference, CancellationToken cancellationToken)
        {
            await StallIfNeededAsync(reference.Label, cancellationToken);
            return new OciFetchedModule(TestModuleFiles.BuildZip(), "sha256:test.module");
        }

        public async Task<S3FetchedModule> FetchModuleAsync(S3ModuleReference reference, CancellationToken cancellationToken)
        {
            await StallIfNeededAsync(reference.Label, cancellationToken);
            return new S3FetchedModule(TestModuleFiles.BuildZip(), "etag:test.module.zip");
        }

        public async Task<byte[]> FetchArchiveAsync(
            GitModuleReference reference,
            string commitSha,
            CancellationToken cancellationToken)
        {
            await StallIfNeededAsync(reference.Label, cancellationToken);
            return BuildGitArchive();
        }

        private Task StallIfNeededAsync(string label, CancellationToken cancellationToken)
        {
            FetchCount++;
            return label.Contains(StalledName, StringComparison.Ordinal) ? stall(cancellationToken) : Task.CompletedTask;
        }
    }

    /// <summary>Error 以上のログのメッセージと例外を集める logger。</summary>
    private sealed class CollectingLogger : ILogger<OciModuleSource>, ILogger<S3ModuleSource>, ILogger<GitModuleSource>
    {
        public List<(string Message, Exception? Exception)> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
            {
                Errors.Add((formatter(state, exception), exception));
            }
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
