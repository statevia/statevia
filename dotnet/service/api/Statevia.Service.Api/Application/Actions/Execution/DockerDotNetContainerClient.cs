using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Sockets;

namespace Statevia.Service.Api.Application.Actions.Execution;

/// <summary>Docker.DotNet を用いた <see cref="IDockerContainerClient"/> 実装。</summary>
/// <remarks>
/// <para>SDK 依存を本クラスに封じ込める。上位は <see cref="IDockerContainerClient"/> のみに依存する。</para>
/// <para>認証情報・Endpoint 詳細はログへ出さない。</para>
/// <para>
/// Module は <c>HostConfig.Mounts</c> の bind で渡す。<c>HostConfig.Binds</c> は、ホスト側に無いディレクトリを root 所有で作る。
/// Linux では、非 root の Service API が後からそのテナントの Module を置けなくなるため使わない。
/// Docker Desktop は、Windows のパスを <c>Mounts</c> でも自動で作ることがある。そのときは空のディレクトリをマウントして起動する。
/// </para>
/// </remarks>
internal sealed class DockerDotNetContainerClient(IOptions<ExecutionPolicyOptions> options) : IDockerContainerClient
{
    /// <summary>bind のホスト側パスが無いときに、Docker デーモンが 400 の本文へ入れる文言。専用のコードは無い。</summary>
    private const string BindSourceMissingMarker = "bind source path does not exist";

    private readonly DockerSandboxOptions _docker = options.Value.Sandbox.Docker;

    /// <inheritdoc />
    public async Task<DockerStartedContainer> StartActionHostContainerAsync(
        DockerContainerStartRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Image);

        using var client = CreateClient();
        var grpcPortKey = $"{request.ContainerGrpcPort}/tcp";
        var env = BuildContainerEnvironment(request.ContainerGrpcPort, request.ModulesContainerPath);

        var hostConfig = new HostConfig
        {
            NetworkMode = string.IsNullOrWhiteSpace(request.NetworkMode) ? "bridge" : request.NetworkMode,
            PortBindings = new Dictionary<string, IList<PortBinding>>
            {
                [grpcPortKey] =
                [
                    new PortBinding
                    {
                        HostIP = "127.0.0.1",
                        HostPort = "0",
                    },
                ],
            },
        };

        if (request.MemoryLimitMiB is { } memoryMiB and > 0)
        {
            hostConfig.Memory = memoryMiB * 1024L * 1024L;
        }

        if (request.CpuLimit is { } cpu and > 0)
        {
            hostConfig.NanoCPUs = (long)(cpu * 1_000_000_000d);
        }

        if (request.ModulesMount is { } modulesMount)
        {
            hostConfig.Mounts = [BuildReadOnlyModulesMount(modulesMount)];
        }

        var create = await CreateContainerAsync(
            client,
            new CreateContainerParameters
            {
                Image = request.Image,
                Env = env,
                ExposedPorts = new Dictionary<string, EmptyStruct>
                {
                    [grpcPortKey] = default,
                },
                HostConfig = hostConfig,
            },
            cancellationToken).ConfigureAwait(false);

        var started = await client.Containers.StartContainerAsync(
            create.ID,
            new ContainerStartParameters(),
            cancellationToken).ConfigureAwait(false);

        if (!started)
        {
            await SafeRemoveAsync(client, create.ID, CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException("Failed to start Docker sandbox container.");
        }

        var inspect = await client.Containers.InspectContainerAsync(create.ID, cancellationToken)
            .ConfigureAwait(false);
        var hostPort = ResolvePublishedHostPort(inspect, grpcPortKey)
            ?? throw new InvalidOperationException("Docker sandbox container did not publish a host port.");

        // ポート公開直後は Kestrel 未待受のことがある。gRPC Unavailable を避けるため TCP 到達を待つ。
        await WaitForTcpAsync("127.0.0.1", hostPort, cancellationToken).ConfigureAwait(false);

        return new DockerStartedContainer(create.ID, $"http://127.0.0.1:{hostPort}");
    }

    /// <summary>コンテナを作る。Module のディレクトリが無いという拒否だけを、専用の例外に替える。</summary>
    private static async Task<CreateContainerResponse> CreateContainerAsync(
        DockerClient client,
        CreateContainerParameters parameters,
        CancellationToken cancellationToken)
    {
        try
        {
            return await client.Containers.CreateContainerAsync(parameters, cancellationToken).ConfigureAwait(false);
        }
        catch (DockerApiException ex) when (IsBindSourceMissing(ex))
        {
            throw new TenantModulesDirectoryMissingException(ex);
        }
    }

    /// <summary>ホスト公開ポートへ TCP 接続できるまで待つ。</summary>
    private static async Task WaitForTcpAsync(string host, string portText, CancellationToken cancellationToken)
    {
        if (!int.TryParse(portText, out var port) || port <= 0)
        {
            throw new InvalidOperationException($"Invalid published host port '{portText}'.");
        }

        var deadline = DateTime.UtcNow.AddSeconds(30);
        Exception? lastError = null;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
                return;
            }
#pragma warning disable CA1031 // 起動待ちの一時失敗は再試行する
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                lastError = ex;
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException(
            $"Docker sandbox gRPC port {host}:{port} did not become ready in time.",
            lastError);
    }

    /// <inheritdoc />
    public async Task StopAndRemoveAsync(string containerId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(containerId))
        {
            return;
        }

        using var client = CreateClient();
        try
        {
            await client.Containers.StopContainerAsync(
                containerId,
                new ContainerStopParameters { WaitBeforeKillSeconds = 5 },
                cancellationToken).ConfigureAwait(false);
        }
        catch (DockerContainerNotFoundException)
        {
            return;
        }
#pragma warning disable CA1031 // 破棄優先: Stop 失敗・キャンセルでも Remove を試みる
        catch (Exception)
#pragma warning restore CA1031
        {
            // Stop 失敗でも Remove を試みる
        }

        await SafeRemoveAsync(client, containerId, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// コンテナに渡す環境変数。<code>ASPNETCORE_URLS</code> と <code>STATEVIA_MODULES_PATH</code> だけである。Action バインディングの値はコピーしない。
    /// </summary>
    /// <param name="containerGrpcPort">コンテナ内の gRPC ポート。</param>
    /// <param name="modulesContainerPath">コンテナ内の modules パス。</param>
    /// <returns>環境変数の 2 要素。</returns>
    internal static List<string> BuildContainerEnvironment(int containerGrpcPort, string modulesContainerPath) =>
    [
        $"ASPNETCORE_URLS=http://+:{containerGrpcPort}",
        $"STATEVIA_MODULES_PATH={modulesContainerPath.TrimEnd('/')}",
    ];

    /// <summary>実行テナントの Module ディレクトリを読み取り専用で bind する指定を作る。</summary>
    /// <remarks>ホスト側のディレクトリが無いとき、Linux の Docker はディレクトリを作らず、コンテナの作成を拒否する。</remarks>
    /// <param name="mount">テナントのディレクトリまで絞ったマウント。</param>
    /// <returns>読み取り専用の bind。</returns>
    private static Mount BuildReadOnlyModulesMount(TenantModulesMount mount) =>
        new()
        {
            Type = "bind",
            Source = Path.GetFullPath(mount.HostPath),
            Target = mount.ContainerPath,
            ReadOnly = true,
        };

    /// <summary>コンテナ作成の失敗が、bind のホスト側パスが無いことによるものかを判定する。</summary>
    /// <param name="exception">Docker API の失敗。</param>
    /// <returns>ホスト側パスが無いときは true。</returns>
    internal static bool IsBindSourceMissing(DockerApiException exception) =>
        exception.StatusCode == HttpStatusCode.BadRequest
        && exception.ResponseBody?.Contains(BindSourceMissingMarker, StringComparison.OrdinalIgnoreCase) == true;

    private DockerClient CreateClient()
    {
        var endpoint = _docker.Endpoint;
        DockerClientConfiguration configuration = string.IsNullOrWhiteSpace(endpoint)
            ? new DockerClientConfiguration()
            : new DockerClientConfiguration(new Uri(endpoint.Trim()));

        try
        {
            return configuration.CreateClient();
        }
        finally
        {
            configuration.Dispose();
        }
    }

    private static string? ResolvePublishedHostPort(ContainerInspectResponse inspect, string grpcPortKey)
    {
        if (inspect.NetworkSettings?.Ports is null)
        {
            return null;
        }

        if (!inspect.NetworkSettings.Ports.TryGetValue(grpcPortKey, out var bindings)
            || bindings is null
            || bindings.Count == 0)
        {
            return null;
        }

        return bindings
            .Select(binding => binding.HostPort)
            .FirstOrDefault(port => !string.IsNullOrWhiteSpace(port));
    }

    private static async Task SafeRemoveAsync(DockerClient client, string containerId, CancellationToken cancellationToken)
    {
        try
        {
            await client.Containers.RemoveContainerAsync(
                containerId,
                new ContainerRemoveParameters { Force = true },
                cancellationToken).ConfigureAwait(false);
        }
        catch (DockerContainerNotFoundException)
        {
            // already gone
        }
    }
}
