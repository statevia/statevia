namespace Statevia.Service.Api.Application.Actions.Execution;

/// <summary>Docker デーモン操作の境界（SDK 非依存の契約）。</summary>
/// <remarks>
/// Create / Start / ポート解決 / Stop+Remove を担う。
/// Docker.DotNet 等の型はこのインタフェースの実装に封じる。
/// </remarks>
internal interface IDockerContainerClient
{
    /// <summary>Action Host 相当コンテナを起動し、ホストから到達可能な BaseUrl を返す。</summary>
    /// <param name="request">起動パラメータ。</param>
    /// <param name="cancellationToken">キャンセル。</param>
    /// <returns>起動済みコンテナ情報。</returns>
    /// <exception cref="TenantModulesDirectoryMissingException">Module のマウント元が Docker ホストに無いとき。ディレクトリは作らない。</exception>
    /// <exception cref="InvalidOperationException">デーモン不通・起動失敗など。</exception>
    Task<DockerStartedContainer> StartActionHostContainerAsync(
        DockerContainerStartRequest request,
        CancellationToken cancellationToken);

    /// <summary>コンテナを停止して削除する（失敗しても例外を握りつぶさない実装側方針可）。</summary>
    /// <param name="containerId">コンテナ ID。</param>
    /// <param name="cancellationToken">キャンセル。</param>
    /// <returns>停止と削除が終わると完了するタスク。</returns>
    Task StopAndRemoveAsync(string containerId, CancellationToken cancellationToken);
}

/// <summary>短命 Action Host コンテナの起動要求。</summary>
/// <param name="Image">コンテナイメージ。</param>
/// <param name="NetworkMode">Docker NetworkMode（例: bridge）。</param>
/// <param name="CpuLimit">CPU 上限（コア数換算）。null は未指定。</param>
/// <param name="MemoryLimitMiB">メモリ上限 MiB。null は未指定。</param>
/// <param name="ModulesContainerPath">コンテナ内の modules ルート。<c>STATEVIA_MODULES_PATH</c> に渡す。</param>
/// <param name="ModulesMount">実行テナントの Module のマウント。null なら bind-mount しない。</param>
/// <param name="ContainerGrpcPort">コンテナ内 gRPC ポート。</param>
internal sealed record DockerContainerStartRequest(
    string Image,
    string NetworkMode,
    double? CpuLimit,
    int? MemoryLimitMiB,
    string ModulesContainerPath,
    TenantModulesMount? ModulesMount,
    int ContainerGrpcPort);

/// <summary>実行テナントの Module ディレクトリの読み取り専用マウント。</summary>
/// <remarks>ホスト側のディレクトリが無いときは作らず、起動を失敗させる。コンテナ側もテナントの段を持つ。Action Host は <c>{modulesRoot}/{tenantKey}/{moduleDirectoryName}/</c> を読む。</remarks>
/// <param name="HostPath">ホスト側の <c>{ModulesHostPath}/{tenantKey}</c>。</param>
/// <param name="ContainerPath">コンテナ側の <c>{ModulesContainerPath}/{tenantKey}</c>。</param>
internal sealed record TenantModulesMount(string HostPath, string ContainerPath);

/// <summary>実行テナントの Module ディレクトリが Docker ホストに無いため、コンテナを作れなかった。</summary>
/// <remarks>内側の例外はホストのパスを含む。ログとクライアントへの応答に出さない。</remarks>
internal sealed class TenantModulesDirectoryMissingException : Exception
{
    private const string DefaultMessage = "Tenant modules directory does not exist on the Docker host.";

    /// <summary>既定のメッセージで初期化する。</summary>
    public TenantModulesDirectoryMissingException()
        : base(DefaultMessage)
    {
    }

    /// <summary>メッセージを指定して初期化する。</summary>
    /// <param name="message">ホストのパスを含まないメッセージ。</param>
    public TenantModulesDirectoryMissingException(string message)
        : base(message)
    {
    }

    /// <summary>既定のメッセージと、原因の例外で初期化する。</summary>
    /// <param name="innerException">Docker API の失敗。</param>
    public TenantModulesDirectoryMissingException(Exception innerException)
        : base(DefaultMessage, innerException)
    {
    }

    /// <summary>メッセージと、原因の例外を指定して初期化する。</summary>
    /// <param name="message">ホストのパスを含まないメッセージ。</param>
    /// <param name="innerException">Docker API の失敗。</param>
    public TenantModulesDirectoryMissingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>起動済み短命コンテナ。</summary>
/// <param name="ContainerId">Docker コンテナ ID。</param>
/// <param name="BaseUrl">ホストから gRPC 接続する BaseUrl（例: http://127.0.0.1:49152）。</param>
internal sealed record DockerStartedContainer(string ContainerId, string BaseUrl);
