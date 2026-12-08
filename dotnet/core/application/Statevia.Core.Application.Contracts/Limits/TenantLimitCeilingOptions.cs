namespace Statevia.Core.Application.Contracts.Limits;

/// <summary>
/// テナント上限のデプロイ天井。設定セクション: <c>Statevia:ExecutionPolicy:LimitCeiling</c>。
/// </summary>
/// <remarks>
/// <para>テナント上書きはこの天井を超えられない。未設定のキーの天井は <see cref="TenantLimitDeployment.Create"/> が推論する。</para>
/// <para>設定する値はコード窓（<see cref="TenantLimitCatalog"/>）の内側でなければならない。設定済みの既定がこの天井を超える構成は起動時に失敗させる（起動時の検証は呼び出し側）。</para>
/// </remarks>
public sealed class TenantLimitCeilingOptions
{
    /// <summary>設定セクションのパス。</summary>
    public const string SectionPath = "Statevia:ExecutionPolicy:LimitCeiling";

    /// <summary>Container メモリ MiB の天井。未設定は推論する。</summary>
    public int? MemoryLimitMiB { get; set; }

    /// <summary>Container CPU コア数の天井。未設定は推論する。</summary>
    public decimal? CpuLimit { get; set; }

    /// <summary>Action タイムアウト秒の天井。未設定は推論する。</summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>1 Principal の project 許可件数の天井。未設定はコード絶対天井。</summary>
    public int? PrincipalGrantProjects { get; set; }

    /// <summary>1 Principal の definition 許可件数の天井。未設定はコード絶対天井。</summary>
    public int? PrincipalGrantDefinitions { get; set; }

    /// <summary>テナントの Project の件数の天井。未設定はコード絶対天井。既定（200）より下に設定すると、上書きの無いテナントの上限もこの値まで下がる。</summary>
    public int? TenantProjects { get; set; }

    /// <summary>テナントの定義の件数の天井。未設定はコード絶対天井。既定（2,000）より下に設定すると、上書きの無いテナントの上限もこの値まで下がる。</summary>
    public int? TenantDefinitions { get; set; }

    /// <summary>テナントの定期実行の件数の天井。未設定はコード絶対天井。既定（500）より下に設定すると、上書きの無いテナントの上限もこの値まで下がる。</summary>
    public int? TenantSchedules { get; set; }
}
