using Statevia.Core.Application.Contracts.Limits;

namespace Statevia.Service.Api.Application.Actions.Execution;

/// <summary>
/// サンドボックス実行（Container / WASM）の設定。
/// 設定セクション: <c>Statevia:ExecutionPolicy:Sandbox</c>。
/// </summary>
/// <remarks>
/// 各 Mode の <c>*Provider</c> に登録済み <see cref="IActionSandboxRuntime.ProviderKey"/> を指定する。
/// 未指定、または該当ランタイム未登録の場合、Backend は <c>SandboxRuntimeNotConfigured</c> で安全側に失敗する。
/// </remarks>
internal sealed class SandboxOptions
{
    /// <summary>
    /// <see cref="TimeoutSeconds"/> の下限（設定時）。
    /// <see cref="DockerSandboxOptions.MinDefaultTimeoutSeconds"/> と揃える。
    /// </summary>
    public const int MinTimeoutSeconds = DockerSandboxOptions.MinDefaultTimeoutSeconds;

    /// <summary>
    /// <see cref="TimeoutSeconds"/> の上限（設定時）。
    /// <see cref="DockerSandboxOptions.MaxDefaultTimeoutSeconds"/> と揃える。
    /// </summary>
    public const int MaxTimeoutSeconds = DockerSandboxOptions.MaxDefaultTimeoutSeconds;

    /// <summary>
    /// <see cref="MemoryLimitMiB"/> の下限（設定時、64 MiB）。
    /// テナント上限のカタログ <see cref="TenantLimitCatalog.MinSandboxMemoryMiB"/> と同じ値で、根拠はそちらに書く。
    /// </summary>
    public const int MinMemoryLimitMiB = TenantLimitCatalog.MinSandboxMemoryMiB;

    /// <summary>
    /// <see cref="MemoryLimitMiB"/> の上限（設定時、8 GiB）。
    /// テナント上限のカタログ <see cref="TenantLimitCatalog.MaxSandboxMemoryMiB"/> と同じ値で、根拠はそちらに書く。
    /// </summary>
    public const int MaxMemoryLimitMiB = TenantLimitCatalog.MaxSandboxMemoryMiB;

    /// <summary>
    /// <see cref="CpuLimit"/> の下限（設定時、0.25 コア）。
    /// テナント上限のカタログ <see cref="TenantLimitCatalog.MinSandboxCpu"/> と同じ値で、根拠はそちらに書く。
    /// </summary>
    public const double MinCpuLimit = (double)TenantLimitCatalog.MinSandboxCpu;

    /// <summary>
    /// <see cref="CpuLimit"/> の上限（設定時、8 コア）。
    /// テナント上限のカタログ <see cref="TenantLimitCatalog.MaxSandboxCpu"/> と同じ値で、根拠はそちらに書く。
    /// </summary>
    public const double MaxCpuLimit = (double)TenantLimitCatalog.MaxSandboxCpu;

    /// <summary>Container 隔離で使用するランタイムの ProviderKey。</summary>
    public string? ContainerProvider { get; set; }

    /// <summary>WASM 隔離で使用するランタイムの ProviderKey。</summary>
    public string? WasmProvider { get; set; }

    /// <summary>CPU 上限（コア数換算）。未指定はランタイム既定。</summary>
    public double? CpuLimit { get; set; }

    /// <summary>メモリ上限（MiB）。未指定はランタイム既定。</summary>
    public int? MemoryLimitMiB { get; set; }

    /// <summary>実行タイムアウト（秒）。未指定はランタイム既定。</summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>
    /// Docker サンドボックス固有設定。
    /// セクション <c>Statevia:ExecutionPolicy:Sandbox:Docker</c>。
    /// </summary>
    public DockerSandboxOptions Docker { get; set; } = new();

    /// <summary>設定値から <see cref="SandboxLimits"/> を生成する。</summary>
    /// <returns>サンドボックスの制限値。</returns>
    public SandboxLimits ToLimits() =>
        new(CpuLimit, MemoryLimitMiB, TimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null);
}
