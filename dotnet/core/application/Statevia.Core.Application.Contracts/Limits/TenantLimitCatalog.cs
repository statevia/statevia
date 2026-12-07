using Statevia.Core.Application.Contracts.Persistence;

namespace Statevia.Core.Application.Contracts.Limits;

/// <summary>
/// テナント上限（ソフトリミット）の閉じたカタログ。キー、値の型、コード窓を一箇所に置く。
/// </summary>
/// <remarks>
/// <para>テナント上書きは、ここにあるキーだけを持てる。未知のキーはブートストラップ CLI が拒否し、評価側はキー文字列を散らさずにこのプロパティを使う。</para>
/// <para>キーを足すときは、静的プロパティと <see cref="All"/>、<see cref="TenantLimitDeployment.Create"/> の既定と天井の結び付けを同時に足す。</para>
/// <para>Sandbox のコード窓の定数はここが正本で、<c>SandboxOptions</c> と <c>EffectiveActionTimeoutSettings</c> はこれを参照する。</para>
/// <para>テナント内の作成件数のキー（<c>tenant.projects</c> / <c>tenant.definitions</c> / <c>tenant.schedules</c>）は、既定とコード絶対天井が違う。上書きの無いテナントは既定で止まり、運用者は上書きでコード絶対天井まで上げられる。Principal ごとの許可件数（<c>principal.grants.*</c>）とは数える単位が違う。</para>
/// </remarks>
public static class TenantLimitCatalog
{
    /// <summary>Container メモリの下限（64 MiB）。Echo Action の実測安定床（32 MiB）に余裕を載せた運用下限。</summary>
    public const int MinSandboxMemoryMiB = 64;

    /// <summary>Container メモリの絶対天井（8 GiB）。共有ホストでの単一コンテナによるメモリ逼迫を抑える。</summary>
    public const int MaxSandboxMemoryMiB = 8_192;

    /// <summary>Container CPU の下限（コア数）。Echo Action は 0.1 でも成功するが、誤設定耐性のため 0.25 を運用下限とする。</summary>
    public const decimal MinSandboxCpu = 0.25m;

    /// <summary>Container CPU の絶対天井（コア数）。共有ホストでの CPU 占有を抑える。</summary>
    public const decimal MaxSandboxCpu = 8.0m;

    /// <summary>Action タイムアウトの下限（10 秒）。コールドスタートから Echo 完了までの実測安定床（5 秒）に余裕を載せた運用下限。</summary>
    public const int MinSandboxTimeoutSeconds = 10;

    /// <summary>Action タイムアウトの絶対天井（1 時間）。共有ホストでの長時間占有を抑え、<c>CancelAfter</c> の過大値を防ぐ。</summary>
    public const int MaxSandboxTimeoutSeconds = 3_600;

    /// <summary>許可件数の下限。0 件にすると置換で許可を 1 件も付けられなくなるため 1 とする。</summary>
    public const int MinPrincipalGrants = 1;

    /// <summary>テナント内の作成件数の下限。0 件にすると 1 件も作れなくなるため 1 とする。</summary>
    public const int MinTenantResources = 1;

    /// <summary>テナントの Project の件数の既定（200）。上書きの無いテナントの上限。ローカルの DB の件数（3 件、2026-12-07）より十分に大きく、既にあるテナントが届かない値にした。</summary>
    public const int DefaultTenantProjects = 200;

    /// <summary>テナントの Project の件数の絶対天井（1,000）。Project の一覧はページング無しで全件を返すので、定義ほどは上げない。</summary>
    public const int MaxTenantProjects = 1_000;

    /// <summary>テナントの定義の件数の既定（2,000）。上書きの無いテナントの上限。ローカルの DB の件数（削除していない定義 255 件、2026-12-07）の約 8 倍にした。</summary>
    public const int DefaultTenantDefinitions = 2_000;

    /// <summary>テナントの定義の件数の絶対天井（10,000）。定義の一覧はページングがあるので、Project と定期実行より高くする。</summary>
    public const int MaxTenantDefinitions = 10_000;

    /// <summary>テナントの定期実行の件数の既定（500）。上書きの無いテナントの上限。ローカルの DB の件数（1 件、2026-12-07）より十分に大きい値にした。</summary>
    public const int DefaultTenantSchedules = 500;

    /// <summary>テナントの定期実行の件数の絶対天井（2,000）。定期実行の一覧はページング無しで全件を返すので、定義ほどは上げない。</summary>
    public const int MaxTenantSchedules = 2_000;

    /// <summary>1 Principal の project 許可件数（<c>principal.grants.projects</c>）。</summary>
    public static TenantLimitKey PrincipalGrantProjects { get; } =
        new("principal.grants.projects", TenantLimitValueKind.Integer, MinPrincipalGrants, PrincipalResourceGrantLimits.MaxProjects);

    /// <summary>1 Principal の definition 許可件数（<c>principal.grants.definitions</c>）。</summary>
    public static TenantLimitKey PrincipalGrantDefinitions { get; } =
        new("principal.grants.definitions", TenantLimitValueKind.Integer, MinPrincipalGrants, PrincipalResourceGrantLimits.MaxDefinitions);

    /// <summary>Container メモリ MiB（<c>sandbox.memoryMiB</c>）。</summary>
    public static TenantLimitKey SandboxMemoryMiB { get; } =
        new("sandbox.memoryMiB", TenantLimitValueKind.Integer, MinSandboxMemoryMiB, MaxSandboxMemoryMiB);

    /// <summary>Container CPU コア数（<c>sandbox.cpu</c>）。小数第 2 位まで。</summary>
    public static TenantLimitKey SandboxCpu { get; } =
        new("sandbox.cpu", TenantLimitValueKind.Decimal2, MinSandboxCpu, MaxSandboxCpu);

    /// <summary>Container の打ち切りと停滞点検の秒（<c>sandbox.timeoutSeconds</c>）。</summary>
    public static TenantLimitKey SandboxTimeoutSeconds { get; } =
        new("sandbox.timeoutSeconds", TenantLimitValueKind.Integer, MinSandboxTimeoutSeconds, MaxSandboxTimeoutSeconds);

    /// <summary>テナントの Project の件数（<c>tenant.projects</c>）。Project に削除は無いので、そのテナントの全件を数える。</summary>
    public static TenantLimitKey TenantProjects { get; } =
        new("tenant.projects", TenantLimitValueKind.Integer, MinTenantResources, MaxTenantProjects);

    /// <summary>テナントの定義の件数（<c>tenant.definitions</c>）。論理削除した定義は数えない。</summary>
    public static TenantLimitKey TenantDefinitions { get; } =
        new("tenant.definitions", TenantLimitValueKind.Integer, MinTenantResources, MaxTenantDefinitions);

    /// <summary>テナントの定期実行の件数（<c>tenant.schedules</c>）。システムが作る定期実行と論理削除した定期実行は数えず、無効にした定期実行は数える。</summary>
    public static TenantLimitKey TenantSchedules { get; } =
        new("tenant.schedules", TenantLimitValueKind.Integer, MinTenantResources, MaxTenantSchedules);

    /// <summary>カタログの全キー。一覧はこの順に出す。</summary>
    public static IReadOnlyList<TenantLimitKey> All { get; } =
    [
        PrincipalGrantProjects,
        PrincipalGrantDefinitions,
        SandboxMemoryMiB,
        SandboxCpu,
        SandboxTimeoutSeconds,
        TenantProjects,
        TenantDefinitions,
        TenantSchedules,
    ];

    private static readonly Dictionary<string, TenantLimitKey> ByName =
        All.ToDictionary(key => key.Name, StringComparer.Ordinal);

    /// <summary>キー文字列からカタログのキーを探す。大文字と小文字は区別する。</summary>
    /// <param name="name">キー文字列。</param>
    /// <param name="key">見つかったキー。</param>
    /// <returns>カタログにあれば true。</returns>
    public static bool TryFind(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TenantLimitKey? key) =>
        ByName.TryGetValue(name, out key);
}
