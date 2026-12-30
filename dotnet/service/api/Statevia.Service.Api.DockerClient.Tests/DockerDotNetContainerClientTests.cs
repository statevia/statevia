using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Options;
using Statevia.Service.Api.Application.Actions.Execution;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Statevia.Service.Api.DockerClient.Tests;

/// <summary><see cref="DockerDotNetContainerClient"/> の単体テスト。Docker デーモンは使わず、API の応答は HTTP のスタブで返す。</summary>
public sealed class DockerDotNetContainerClientTests
{
    /// <summary>Image 未指定は Docker 呼び出し前に失敗する。</summary>
    [Fact]
    public async Task StartActionHostContainerAsync_WhenImageMissing_Throws()
    {
        // Arrange
        var sut = CreateSut();
        var request = new DockerContainerStartRequest(
            Image: " ",
            NetworkMode: "bridge",
            CpuLimit: null,
            MemoryLimitMiB: null,
            ModulesContainerPath: "/app/modules",
            ModulesMount: null,
            ContainerGrpcPort: 5001);

        // Act / Assert
        await Assert.ThrowsAsync<ArgumentException>(() =>
            sut.StartActionHostContainerAsync(request, CancellationToken.None));
    }

    /// <summary>containerId が空なら Stop は no-op とする。</summary>
    [Fact]
    public async Task StopAndRemoveAsync_WhenContainerIdEmpty_CompletesWithoutDocker()
    {
        // Arrange
        var sut = CreateSut();

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.StopAndRemoveAsync("  ", CancellationToken.None));

        // Assert
        Assert.Null(exception);
    }

    /// <summary>公開ポートが解決できるとき HostPort を返す。</summary>
    [Fact]
    public void ResolvePublishedHostPort_WhenBindingPresent_ReturnsHostPort()
    {
        // Arrange
        var inspect = new ContainerInspectResponse
        {
            NetworkSettings = new NetworkSettings
            {
                Ports = new Dictionary<string, IList<PortBinding>>
                {
                    ["5001/tcp"] =
                    [
                        new PortBinding { HostIP = "127.0.0.1", HostPort = "49152" },
                    ],
                },
            },
        };

        // Act
        var port = InvokeResolvePublishedHostPort(inspect, "5001/tcp");

        // Assert
        Assert.Equal("49152", port);
    }

    /// <summary>Ports が null のときは解決できない。</summary>
    [Fact]
    public void ResolvePublishedHostPort_WhenPortsNull_ReturnsNull()
    {
        // Arrange
        var inspect = new ContainerInspectResponse { NetworkSettings = null };

        // Act
        var port = InvokeResolvePublishedHostPort(inspect, "5001/tcp");

        // Assert
        Assert.Null(port);
    }

    /// <summary>対象キーが無いときは解決できない。</summary>
    [Fact]
    public void ResolvePublishedHostPort_WhenKeyMissing_ReturnsNull()
    {
        // Arrange
        var inspect = new ContainerInspectResponse
        {
            NetworkSettings = new NetworkSettings
            {
                Ports = new Dictionary<string, IList<PortBinding>>(),
            },
        };

        // Act
        var port = InvokeResolvePublishedHostPort(inspect, "5001/tcp");

        // Assert
        Assert.Null(port);
    }

    /// <summary>コンテナ環境変数は待受 URL と modules パスの 2 つだけである。</summary>
    [Fact]
    public void BuildContainerEnvironment_ReturnsTwoVariables()
    {
        // Act
        var environment = DockerDotNetContainerClient.BuildContainerEnvironment(5001, "/app/modules/");

        // Assert
        Assert.Equal(
            ["ASPNETCORE_URLS=http://+:5001", "STATEVIA_MODULES_PATH=/app/modules"],
            environment);
    }

    /// <summary>
    /// Module は読み取り専用の <c>Mounts</c> で渡し、無いディレクトリを root 所有で作る <c>Binds</c> は使わない。
    /// マウント元が無いという応答は、専用の例外にする。
    /// </summary>
    [Fact]
    public async Task StartActionHostContainerAsync_WhenModulesDirectoryMissing_SendsReadOnlyMountAndThrows()
    {
        // Arrange
        var tenantDirectory = Path.Combine(Path.GetTempPath(), "statevia-tenant-mount", "acme");
        var endpoint = $"http://127.0.0.1:{FindFreePort()}/";
        var createBody = ReplyOnceAsync(
            endpoint,
            HttpStatusCode.BadRequest,
            """{"message":"invalid mount config for type \"bind\": bind source path does not exist: /srv/modules/acme"}""");
        var sut = CreateSut(endpoint);
        var request = new DockerContainerStartRequest(
            Image: "statevia/action-host:test",
            NetworkMode: "bridge",
            CpuLimit: null,
            MemoryLimitMiB: null,
            ModulesContainerPath: "/app/modules",
            ModulesMount: new TenantModulesMount(tenantDirectory, "/app/modules/acme"),
            ContainerGrpcPort: 5001);

        // Act
        var exception = await Record.ExceptionAsync(() =>
            sut.StartActionHostContainerAsync(request, CancellationToken.None));

        // Assert
        Assert.IsType<TenantModulesDirectoryMissingException>(exception);
        using var body = JsonDocument.Parse(await createBody);
        var hostConfig = body.RootElement.GetProperty("HostConfig");
        var mount = Assert.Single(hostConfig.GetProperty("Mounts").EnumerateArray());
        Assert.Equal("bind", mount.GetProperty("Type").GetString());
        Assert.Equal(Path.GetFullPath(tenantDirectory), mount.GetProperty("Source").GetString());
        Assert.Equal("/app/modules/acme", mount.GetProperty("Target").GetString());
        Assert.True(mount.GetProperty("ReadOnly").GetBoolean());
        Assert.False(hostConfig.TryGetProperty("Binds", out _));
    }

    /// <summary>bind のホスト側パスが無いという 400 だけを、Module ディレクトリの欠落とみなす。</summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "{\"message\":\"invalid mount config for type \\\"bind\\\": bind source path does not exist: /srv/modules/acme\"}", true)]
    [InlineData(HttpStatusCode.BadRequest, "{\"message\":\"invalid reference format\"}", false)]
    [InlineData(HttpStatusCode.InternalServerError, "{\"message\":\"bind source path does not exist: /srv/modules/acme\"}", false)]
    [InlineData(HttpStatusCode.BadRequest, null, false)]
    public void IsBindSourceMissing_ByStatusAndBody_ReturnsExpected(HttpStatusCode statusCode, string? body, bool expected)
    {
        // Arrange
        var exception = new DockerApiException(statusCode, body);

        // Act
        var actual = DockerDotNetContainerClient.IsBindSourceMissing(exception);

        // Assert
        Assert.Equal(expected, actual);
    }

    /// <summary>Docker デーモンのスタブ。呼んだ時点で待ち受けを始め、要求を 1 件だけ受けて決めた応答を返す。</summary>
    /// <returns>受けた要求の本文。</returns>
    private static async Task<string> ReplyOnceAsync(string endpoint, HttpStatusCode statusCode, string responseBody)
    {
        using var daemon = new HttpListener();
        daemon.Prefixes.Add(endpoint);
        daemon.Start();
        var context = await daemon.GetContextAsync();
        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        var requestBody = await reader.ReadToEndAsync();
        context.Response.StatusCode = (int)statusCode;
        context.Response.ContentType = "application/json";
        context.Response.Close(Encoding.UTF8.GetBytes(responseBody), willBlock: true);
        return requestBody;
    }

    private static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static DockerDotNetContainerClient CreateSut(string? endpoint = null) =>
        new(Options.Create(new ExecutionPolicyOptions
        {
            Sandbox = new SandboxOptions { Docker = new DockerSandboxOptions { Endpoint = endpoint } },
        }));

    private static string? InvokeResolvePublishedHostPort(ContainerInspectResponse inspect, string grpcPortKey)
    {
        var method = typeof(DockerDotNetContainerClient).GetMethod(
            "ResolvePublishedHostPort",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return (string?)method.Invoke(null, [inspect, grpcPortKey]);
    }
}
