using System.Globalization;

namespace Statevia.Core.Application.Contracts.Limits;

/// <summary>テナント上限の実効値の出どころ。</summary>
public enum TenantLimitValueSource
{
    /// <summary>そのテナントの上書き行。</summary>
    Override,

    /// <summary>デプロイ既定（appsettings、許可件数とテナント内の作成件数はコードの定数）。</summary>
    DeploymentDefault,

    /// <summary>上書きもデプロイ既定も無く、ランタイム既定のまま（値を渡さない）。メモリと CPU だけで起きる。</summary>
    RuntimeDefault,
}

/// <summary>テナント上書きの値の検証結果。</summary>
public enum TenantLimitOverrideValidation
{
    /// <summary>保存してよい。</summary>
    Valid,

    /// <summary>値の型が合わない（整数キーへの小数、小数キーへの小数第 3 位以下）。</summary>
    KindMismatch,

    /// <summary>コード窓（下限から絶対天井まで）の外。</summary>
    OutsideCodeWindow,

    /// <summary>デプロイ天井を超える。</summary>
    AboveDeploymentCeiling,
}

/// <summary>1 キーのデプロイ側の値。</summary>
/// <param name="ConfiguredDefault">設定ファイルに書かれた既定。未設定は null。起動時の天井との比較に使う。</param>
/// <param name="Default">行が無いテナントの値。null はランタイム既定（値を渡さない）。</param>
/// <param name="Ceiling">デプロイ天井。設定が無いときは推論した値。</param>
public sealed record TenantLimitDeploymentValue(decimal? ConfiguredDefault, decimal? Default, decimal Ceiling);

/// <summary>1 キーの実効値。</summary>
/// <param name="Key">カタログのキー。</param>
/// <param name="Value">実効値。null はランタイム既定（値を渡さない）。</param>
/// <param name="Source">実効値の出どころ。</param>
/// <param name="Minimum">コード下限。</param>
/// <param name="Ceiling">コード絶対天井とデプロイ天井の小さいほう。</param>
public sealed record TenantLimitResolution(
    TenantLimitKey Key,
    decimal? Value,
    TenantLimitValueSource Source,
    decimal Minimum,
    decimal Ceiling);

/// <summary>
/// プロセスの Options から決まるテナント上限のデプロイ既定とデプロイ天井。実効値の計算と上書きの検証を持つ純関数の集まり。
/// </summary>
/// <remarks>
/// <para>API・Worker・Scheduler とブートストラップ CLI が同じ計算を使う。DB も DI の寿命も知らない。デプロイ側の値は再起動まで変わらない。</para>
/// <para>実効値は <c>clamp(上書き ?? デプロイ既定, コード下限, min(コード絶対天井, デプロイ天井))</c>。上書きもデプロイ既定も無いメモリと CPU は clamp せず、ランタイム既定のまま（値を渡さない）にする。</para>
/// <para>メモリと CPU で既定キーが無く天井キーだけがあるときは、その天井を既定にする。天井を設定したのに上書きの無いテナントの Container が無制限で動かないようにするため（2026-12-06 決定）。</para>
/// <para>デプロイ天井の推論: メモリと CPU は既定キーが設定されていればその値、無ければコード絶対天井。タイムアウトは <c>Sandbox:TimeoutSeconds</c> が設定されていればその値、無ければ 3600 で、Docker 既定秒は天井にしない。許可件数はコード絶対天井（32 / 128）。</para>
/// <para>テナント内の作成件数（<c>tenant.projects</c> / <c>tenant.definitions</c> / <c>tenant.schedules</c>）は設定の既定キーを持たず、既定は <see cref="TenantLimitCatalog"/> の定数（200 / 2,000 / 500）、天井キーが無いときのデプロイ天井はコード絶対天井（1,000 / 10,000 / 2,000）。既定より下の天井キーを置くと、上書きの無いテナントの実効値もその天井まで下がる。</para>
/// </remarks>
public sealed class TenantLimitDeployment
{
    private readonly Dictionary<TenantLimitKey, TenantLimitDeploymentValue> _values;

    private TenantLimitDeployment(Dictionary<TenantLimitKey, TenantLimitDeploymentValue> values) => _values = values;

    /// <summary>
    /// 現行の appsettings の値とデプロイ天井から、全カタログキーのデプロイ既定と天井を決める。
    /// </summary>
    /// <param name="sandboxMemoryLimitMiB"><c>Statevia:ExecutionPolicy:Sandbox:MemoryLimitMiB</c>。未設定は null で、天井キーがあればそれを既定にする。</param>
    /// <param name="sandboxCpuLimit"><c>Statevia:ExecutionPolicy:Sandbox:CpuLimit</c>。未設定は null で、天井キーがあればそれを既定にする。</param>
    /// <param name="sandboxTimeoutSeconds"><c>Statevia:ExecutionPolicy:Sandbox:TimeoutSeconds</c>。未設定は null。</param>
    /// <param name="dockerDefaultTimeoutSeconds"><c>Statevia:ExecutionPolicy:Sandbox:Docker:DefaultTimeoutSeconds</c>。タイムアウトの既定にだけ使い、天井にはしない。</param>
    /// <param name="ceiling">デプロイ天井。</param>
    /// <returns>全カタログキーのデプロイ側の値。</returns>
    public static TenantLimitDeployment Create(
        int? sandboxMemoryLimitMiB,
        decimal? sandboxCpuLimit,
        int? sandboxTimeoutSeconds,
        int dockerDefaultTimeoutSeconds,
        TenantLimitCeilingOptions ceiling)
    {
        ArgumentNullException.ThrowIfNull(ceiling);
        var values = new Dictionary<TenantLimitKey, TenantLimitDeploymentValue>
        {
            [TenantLimitCatalog.PrincipalGrantProjects] = Build(
                TenantLimitCatalog.PrincipalGrantProjects,
                configuredDefault: null,
                fallbackDefault: TenantLimitCatalog.PrincipalGrantProjects.Maximum,
                configuredCeiling: ceiling.PrincipalGrantProjects),
            [TenantLimitCatalog.PrincipalGrantDefinitions] = Build(
                TenantLimitCatalog.PrincipalGrantDefinitions,
                configuredDefault: null,
                fallbackDefault: TenantLimitCatalog.PrincipalGrantDefinitions.Maximum,
                configuredCeiling: ceiling.PrincipalGrantDefinitions),
            [TenantLimitCatalog.SandboxMemoryMiB] = Build(
                TenantLimitCatalog.SandboxMemoryMiB,
                configuredDefault: sandboxMemoryLimitMiB,
                fallbackDefault: ceiling.MemoryLimitMiB,
                configuredCeiling: ceiling.MemoryLimitMiB),
            [TenantLimitCatalog.SandboxCpu] = Build(
                TenantLimitCatalog.SandboxCpu,
                configuredDefault: sandboxCpuLimit,
                fallbackDefault: ceiling.CpuLimit,
                configuredCeiling: ceiling.CpuLimit),
            [TenantLimitCatalog.SandboxTimeoutSeconds] = Build(
                TenantLimitCatalog.SandboxTimeoutSeconds,
                configuredDefault: sandboxTimeoutSeconds,
                fallbackDefault: dockerDefaultTimeoutSeconds,
                configuredCeiling: ceiling.TimeoutSeconds),
            [TenantLimitCatalog.TenantProjects] = Build(
                TenantLimitCatalog.TenantProjects,
                configuredDefault: null,
                fallbackDefault: TenantLimitCatalog.DefaultTenantProjects,
                configuredCeiling: ceiling.TenantProjects),
            [TenantLimitCatalog.TenantDefinitions] = Build(
                TenantLimitCatalog.TenantDefinitions,
                configuredDefault: null,
                fallbackDefault: TenantLimitCatalog.DefaultTenantDefinitions,
                configuredCeiling: ceiling.TenantDefinitions),
            [TenantLimitCatalog.TenantSchedules] = Build(
                TenantLimitCatalog.TenantSchedules,
                configuredDefault: null,
                fallbackDefault: TenantLimitCatalog.DefaultTenantSchedules,
                configuredCeiling: ceiling.TenantSchedules),
        };
        return new TenantLimitDeployment(values);
    }

    /// <summary>
    /// デプロイ天井と設定済みの既定の矛盾を探す。API・Worker・Scheduler が起動時に呼び、1 件でもあれば起動を失敗させる。
    /// </summary>
    /// <remarks>
    /// <para>拒否する構成: 天井キーがコード窓の外（CPU は小数第 3 位以下も）、設定済みの既定がコード窓の外、設定済みの既定が天井キーを超える。</para>
    /// <para>タイムアウトは <c>Sandbox:TimeoutSeconds</c> が無いと Docker 既定秒が既定になるので、そのときは Docker 既定秒を天井キーと比べる。天井だけを低くした構成で、Container の打ち切りと実効値がずれないようにするため（2026-12-06 決定）。</para>
    /// <para>天井キーだけで既定を代わりに決めたメモリと CPU は、設定済みの既定に数えない。</para>
    /// </remarks>
    /// <param name="sandboxMemoryLimitMiB"><c>Statevia:ExecutionPolicy:Sandbox:MemoryLimitMiB</c>。未設定は null。</param>
    /// <param name="sandboxCpuLimit"><c>Statevia:ExecutionPolicy:Sandbox:CpuLimit</c>。未設定は null。</param>
    /// <param name="sandboxTimeoutSeconds"><c>Statevia:ExecutionPolicy:Sandbox:TimeoutSeconds</c>。未設定は null。</param>
    /// <param name="dockerDefaultTimeoutSeconds"><c>Statevia:ExecutionPolicy:Sandbox:Docker:DefaultTimeoutSeconds</c>。</param>
    /// <param name="ceiling">デプロイ天井。</param>
    /// <returns>矛盾ごとの英語の 1 文。設定の値の名前だけを含み、秘密は含まない。矛盾が無ければ空。</returns>
    public static IReadOnlyList<string> FindConfigurationErrors(
        int? sandboxMemoryLimitMiB,
        decimal? sandboxCpuLimit,
        int? sandboxTimeoutSeconds,
        int dockerDefaultTimeoutSeconds,
        TenantLimitCeilingOptions ceiling)
    {
        ArgumentNullException.ThrowIfNull(ceiling);
        ConfigurationPair[] pairs =
        [
            new(TenantLimitCatalog.PrincipalGrantProjects, nameof(ceiling.PrincipalGrantProjects), ceiling.PrincipalGrantProjects, null, null),
            new(TenantLimitCatalog.PrincipalGrantDefinitions, nameof(ceiling.PrincipalGrantDefinitions), ceiling.PrincipalGrantDefinitions, null, null),
            new(TenantLimitCatalog.SandboxMemoryMiB, nameof(ceiling.MemoryLimitMiB), ceiling.MemoryLimitMiB, "Sandbox:MemoryLimitMiB", sandboxMemoryLimitMiB),
            new(TenantLimitCatalog.SandboxCpu, nameof(ceiling.CpuLimit), ceiling.CpuLimit, "Sandbox:CpuLimit", sandboxCpuLimit),
            sandboxTimeoutSeconds is { } timeoutSeconds
                ? new(TenantLimitCatalog.SandboxTimeoutSeconds, nameof(ceiling.TimeoutSeconds), ceiling.TimeoutSeconds, "Sandbox:TimeoutSeconds", timeoutSeconds)
                : new(TenantLimitCatalog.SandboxTimeoutSeconds, nameof(ceiling.TimeoutSeconds), ceiling.TimeoutSeconds, "Sandbox:Docker:DefaultTimeoutSeconds", dockerDefaultTimeoutSeconds),
            new(TenantLimitCatalog.TenantProjects, nameof(ceiling.TenantProjects), ceiling.TenantProjects, null, null),
            new(TenantLimitCatalog.TenantDefinitions, nameof(ceiling.TenantDefinitions), ceiling.TenantDefinitions, null, null),
            new(TenantLimitCatalog.TenantSchedules, nameof(ceiling.TenantSchedules), ceiling.TenantSchedules, null, null),
        ];
        return [.. pairs.SelectMany(FindPairErrors)];
    }

    /// <summary>キーのデプロイ側の値を返す。</summary>
    /// <param name="key">カタログのキー。</param>
    /// <returns>デプロイ既定と天井。</returns>
    public TenantLimitDeploymentValue For(TenantLimitKey key) => _values[key];

    /// <summary>上書きとデプロイ側の値から実効値を計算する。</summary>
    /// <param name="key">カタログのキー。</param>
    /// <param name="overrideValue">そのテナントの上書き。行が無ければ null。</param>
    /// <returns>実効値と出どころ。</returns>
    public TenantLimitResolution Resolve(TenantLimitKey key, decimal? overrideValue)
    {
        var deployment = For(key);
        var upper = Math.Min(key.Maximum, deployment.Ceiling);
        return (overrideValue, deployment.Default) switch
        {
            ({ } value, _) => new TenantLimitResolution(key, Clamp(key, value, upper), TenantLimitValueSource.Override, key.Minimum, upper),
            (null, { } value) => new TenantLimitResolution(key, Clamp(key, value, upper), TenantLimitValueSource.DeploymentDefault, key.Minimum, upper),
            (null, null) => new TenantLimitResolution(key, null, TenantLimitValueSource.RuntimeDefault, key.Minimum, upper),
        };
    }

    /// <summary>テナント上書きとして保存してよい値かを、型・コード窓・デプロイ天井の順に確かめる。</summary>
    /// <param name="key">カタログのキー。</param>
    /// <param name="value">保存しようとする値。</param>
    /// <returns>最初に当たった拒否理由。通れば <see cref="TenantLimitOverrideValidation.Valid"/>。</returns>
    /// <remarks>確かめる順（型 → コード窓 → デプロイ天井）は契約で、CLI の拒否理由はこの順の最初の 1 つになる。</remarks>
    public TenantLimitOverrideValidation ValidateOverride(TenantLimitKey key, decimal value) => value switch
    {
        _ when !key.IsValidKind(value) => TenantLimitOverrideValidation.KindMismatch,
        _ when !key.IsWithinCodeWindow(value) => TenantLimitOverrideValidation.OutsideCodeWindow,
        _ when value > For(key).Ceiling => TenantLimitOverrideValidation.AboveDeploymentCeiling,
        _ => TenantLimitOverrideValidation.Valid,
    };

    /// <summary>値をコード下限と実際の天井のあいだに収める。天井が下限より小さい不正な構成では下限を返す（起動時の検証で防ぐ）。</summary>
    private static decimal Clamp(TenantLimitKey key, decimal value, decimal upper) =>
        Math.Max(key.Minimum, Math.Min(value, upper));

    /// <summary>1 キーの天井キーと既定の組の矛盾を返す。窓の外の値どうしは大小を比べない（窓の外の指摘だけを出す）。</summary>
    private static IEnumerable<string> FindPairErrors(ConfigurationPair pair)
    {
        var ceilingPath = $"{TenantLimitCeilingOptions.SectionPath}:{pair.CeilingName}";
        var defaultPath = $"{ExecutionPolicySectionPath}:{pair.DefaultName}";
        var ceilingInWindow = pair.Ceiling is not { } ceilingValue || pair.Key.IsWithinCodeWindow(ceilingValue);
        var defaultInWindow = pair.Default is not { } defaultValue || pair.Key.IsWithinCodeWindow(defaultValue);
        if (!ceilingInWindow)
            yield return string.Create(CultureInfo.InvariantCulture, $"{ceilingPath} must be between {pair.Key.Minimum} and {pair.Key.Maximum} when set.");
        else if (pair.Ceiling is { } ceiling && !pair.Key.IsValidKind(ceiling))
            yield return $"{ceilingPath} must have at most 2 decimal places.";
        if (!defaultInWindow)
            yield return string.Create(CultureInfo.InvariantCulture, $"{defaultPath} must be between {pair.Key.Minimum} and {pair.Key.Maximum} when set.");
        if (ceilingInWindow && defaultInWindow && pair is { Ceiling: { } upper, Default: { } value } && value > upper)
            yield return $"{defaultPath} must not exceed {ceilingPath}.";
    }

    /// <summary>既定のキー（<c>Sandbox:*</c>）を置く設定セクション。</summary>
    private const string ExecutionPolicySectionPath = "Statevia:ExecutionPolicy";

    /// <summary>起動時の検証で比べる 1 キーの天井キーと既定。既定キーの無い許可件数とテナント内の作成件数は既定を null にする。</summary>
    private sealed record ConfigurationPair(TenantLimitKey Key, string CeilingName, decimal? Ceiling, string? DefaultName, decimal? Default);

    /// <summary>1 キーのデプロイ既定と天井を組む。許可件数は設定キーが無いので、既定はコード絶対天井（現行の定数）を渡す。テナント内の作成件数も設定キーが無く、既定はカタログの既定の定数を渡す。天井は「天井キー → 設定済みの既定 → コード絶対天井」の順に決める。</summary>
    private static TenantLimitDeploymentValue Build(
        TenantLimitKey key,
        decimal? configuredDefault,
        decimal? fallbackDefault,
        decimal? configuredCeiling) =>
        new(configuredDefault, configuredDefault ?? fallbackDefault, configuredCeiling ?? configuredDefault ?? key.Maximum);
}
