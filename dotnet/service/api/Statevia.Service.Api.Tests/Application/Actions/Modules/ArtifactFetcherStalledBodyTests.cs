using Microsoft.Extensions.Logging.Abstractions;
using Statevia.Infrastructure.Modules;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Statevia.Service.Api.Tests.Application.Actions.Modules;

/// <summary>応答ヘッダーの後で本文が止まったとき、各 fetcher が渡されたトークンで取得を打ち切ることのテスト。</summary>
/// <remarks>
/// artifact ごとの期限は、fetcher がトークンに従うことを前提にする。外部ライブラリ（ORAS・AWSSDK）の
/// 本文の読み取りも従うことを、本物の fetcher とループバックのサーバーで確かめる。
/// </remarks>
public sealed class ArtifactFetcherStalledBodyTests
{
    /// <summary>打ち切りが効かないときにテストが止まるのを防ぐ上限。通常は届かない。</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    /// <summary>
    /// サーバーが本文を止めてからキャンセルするまでの待ち。fetcher がヘッダーを受け取り、本文の読み取りに入るのを待つ。
    /// S3 の fetcher は SDK のクライアントを内部で作るので、読み取りの開始を外から知る方法が無い。
    /// </summary>
    private static readonly TimeSpan BodyReadGrace = TimeSpan.FromMilliseconds(500);

    /// <summary>OCI のレイヤの本文が止まっても、キャンセルで終わる。</summary>
    [Fact]
    public async Task OciFetchModuleAsync_WhenBodyStalls_StopsOnCancellation()
    {
        // Arrange
        await using var server = new StalledBodyServer();
        using var fetcher = new OrasOciArtifactFetcher(
            new SingleHttpClientFactory(), NullLogger<OrasOciArtifactFetcher>.Instance);
        var reference = new OciModuleReference(server.Authority, "acme/test.module", "1.0.0", null, null, null, PlainHttp: true);

        // Act / Assert
        await AssertStopsOnCancellationAsync(server, token => fetcher.FetchModuleAsync(reference, token));
    }

    /// <summary>S3 のオブジェクトの本文が止まっても、キャンセルで終わる。</summary>
    [Fact]
    public async Task S3FetchModuleAsync_WhenBodyStalls_StopsOnCancellation()
    {
        // Arrange
        await using var server = new StalledBodyServer();
        var fetcher = new AwsS3ArtifactFetcher(NullLogger<AwsS3ArtifactFetcher>.Instance);
        var reference = new S3ModuleReference(
            "modules", "test.module.zip", string.Empty, $"http://{server.Authority}", "test-access", "test-secret", null);

        // Act / Assert
        await AssertStopsOnCancellationAsync(server, token => fetcher.FetchModuleAsync(reference, token));
    }

    /// <summary>Git の archive の本文が止まっても、キャンセルで終わる。</summary>
    [Fact]
    public async Task GitFetchArchiveAsync_WhenBodyStalls_StopsOnCancellation()
    {
        // Arrange
        await using var server = new StalledBodyServer();
        var fetcher = new HttpGitArtifactFetcher(
            new SingleHttpClientFactory(), NullLogger<HttpGitArtifactFetcher>.Instance);
        var reference = new GitModuleReference(
            server.Authority, "acme", "modules", "main", "dist", GitModuleProviders.GitHub, null, PlainHttp: true);

        // Act / Assert
        await AssertStopsOnCancellationAsync(
            server, token => fetcher.FetchArchiveAsync(reference, new string('a', 40), token));
    }

    /// <summary>本文が止まるまで待ってからキャンセルし、取得が <see cref="OperationCanceledException"/> で終わることを確かめる。</summary>
    private static async Task AssertStopsOnCancellationAsync(StalledBodyServer server, Func<CancellationToken, Task> fetch)
    {
        using var cancellation = new CancellationTokenSource();
        var fetching = fetch(cancellation.Token);
        await server.BodyStalled.WaitAsync(HangGuard);
        await Task.Delay(BodyReadGrace);
        Assert.False(fetching.IsCompleted);

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetching.WaitAsync(HangGuard));
    }

    private sealed class SingleHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    /// <summary>
    /// 応答ヘッダーと本文の先頭だけを返し、残りを送らないサーバー。OCI の manifest だけは最後まで返す。
    /// </summary>
    private sealed class StalledBodyServer : IAsyncDisposable
    {
        private static readonly byte[] Manifest = Encoding.UTF8.GetBytes(
            $$"""
            {"schemaVersion":2,"mediaType":"application/vnd.oci.image.manifest.v1+json","config":{"mediaType":"application/vnd.oci.empty.v1+json","digest":"sha256:44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a","size":2},"layers":[{"mediaType":"{{OrasOciArtifactFetcher.ModuleLayerMediaType}}","digest":"sha256:{{new string('a', 64)}}","size":1000}]}
            """);

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stopping = new();
        private readonly TaskCompletionSource _bodyStalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _serving;

        public StalledBodyServer()
        {
            _listener.Start();
            _serving = ServeAsync();
        }

        /// <summary>接続先（<c>localhost:{port}</c>）。</summary>
        public string Authority => $"localhost:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        /// <summary>本文の先頭を送り、残りを止めた時点で完了する。</summary>
        public Task BodyStalled => _bodyStalled.Task;

        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync();
            _listener.Dispose();
            await _serving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _stopping.Dispose();
        }

        /// <summary>接続を 1 つずつ処理する。本文を止めた接続は、サーバーを破棄するまで開いたままにする。</summary>
        private async Task ServeAsync()
        {
            while (true)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stopping.Token);
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync(_stopping.Token) ?? string.Empty;
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(_stopping.Token)))
                {
                    // リクエストヘッダーは使わないので読み捨てる。
                }

                if (requestLine.Contains("/manifests/", StringComparison.Ordinal))
                {
                    var digest = Convert.ToHexStringLower(SHA256.HashData(Manifest));
                    await WriteHeadersAsync(
                        stream,
                        Manifest.Length,
                        $"Content-Type: application/vnd.oci.image.manifest.v1+json\r\nDocker-Content-Digest: sha256:{digest}");
                    await stream.WriteAsync(Manifest, _stopping.Token);
                    continue;
                }

                await WriteHeadersAsync(stream, contentLength: 1000, "Content-Type: application/octet-stream");
                await stream.WriteAsync(new byte[10], _stopping.Token);
                _bodyStalled.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, _stopping.Token);
            }
        }

        private Task WriteHeadersAsync(NetworkStream stream, int contentLength, string headers) =>
            stream.WriteAsync(
                Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {contentLength}\r\n{headers}\r\n\r\n"),
                _stopping.Token).AsTask();
    }
}
