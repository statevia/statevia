using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Scheduling;

namespace Statevia.Runtime.Configuration;

/// <summary>
/// テナント上限のデプロイ既定に使う Sandbox の設定。設定セクション: <c>Statevia:ExecutionPolicy:Sandbox</c>。
/// </summary>
/// <remarks>
/// <para>API の <c>SandboxOptions</c> と同じセクションのうち、テナント上限のカタログに結び付く値だけを読む。Scheduler は API の Options を登録しないので、3 プロセスで同じ値を読むためにここで別に束ねる。</para>
/// <para>キー名は <c>SandboxOptions</c>（API）と同じに保つ。どちらかだけを改名すると、API の Container とテナント上限が別の値を読む。</para>
/// <para>数値として読めない値は Options の生成で失敗し、起動時の検証で起動を止める。</para>
/// </remarks>
internal sealed class TenantLimitSandboxSettings
{
    /// <summary>設定セクションのパス。</summary>
    public const string SectionPath = "Statevia:ExecutionPolicy:Sandbox";

    /// <summary>Container メモリ MiB の既定。未設定は null。</summary>
    public int? MemoryLimitMiB { get; set; }

    /// <summary>Container CPU コア数の既定。未設定は null。</summary>
    public decimal? CpuLimit { get; set; }

    /// <summary>Action タイムアウト秒の既定。未設定は null で、Docker 既定秒を使う。</summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>Docker サンドボックスの設定（<c>Sandbox:Docker</c>）。</summary>
    public TenantLimitDockerSettings Docker { get; set; } = new();

    /// <summary>天井と合わせてデプロイ既定とデプロイ天井を組む。</summary>
    /// <param name="ceiling">デプロイ天井。</param>
    /// <returns>全カタログキーのデプロイ側の値。</returns>
    public TenantLimitDeployment ToDeployment(TenantLimitCeilingOptions ceiling) =>
        TenantLimitDeployment.Create(MemoryLimitMiB, CpuLimit, TimeoutSeconds, Docker.DefaultTimeoutSeconds, ceiling);

    /// <summary>天井との矛盾を探す。</summary>
    /// <param name="ceiling">デプロイ天井。</param>
    /// <returns>矛盾ごとの 1 文。無ければ空。</returns>
    public IReadOnlyList<string> FindConfigurationErrors(TenantLimitCeilingOptions ceiling) =>
        TenantLimitDeployment.FindConfigurationErrors(MemoryLimitMiB, CpuLimit, TimeoutSeconds, Docker.DefaultTimeoutSeconds, ceiling);
}

/// <summary>テナント上限の既定に使う Docker サンドボックスの設定。設定セクション: <c>Statevia:ExecutionPolicy:Sandbox:Docker</c>。</summary>
internal sealed class TenantLimitDockerSettings
{
    /// <summary><c>Sandbox:TimeoutSeconds</c> が無いときの Action タイムアウト秒。未設定は 60。</summary>
    public int DefaultTimeoutSeconds { get; set; } = EffectiveActionTimeoutSettings.DefaultDockerSeconds;
}
