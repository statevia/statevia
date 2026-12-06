using Statevia.Core.Application.Contracts.Persistence;

namespace Statevia.Core.Application.Contracts.Limits;

/// <summary>
/// テナント上限（ソフトリミット）の閉じたカタログ。キー、値の型、コード窓を一箇所に置く。
/// </summary>
/// <remarks>
/// <para>テナント上書きは、ここにあるキーだけを持てる。未知のキーはブートストラップ CLI が拒否し、評価側はキー文字列を散らさずにこのプロパティを使う。</para>
/// <para>キーを足すときは、静的プロパティと <see cref="All"/>、<see cref="TenantLimitDeployment.Create"/> の既定と天井の結び付けを同時に足す。</para>
/// <para>Sandbox のコード窓の定数はここが正本で、<c>SandboxOptions</c> と <c>EffectiveActionTimeoutSettings</c> はこれを参照する。</para>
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

    /// <summary>カタログの全キー。一覧はこの順に出す。</summary>
    public static IReadOnlyList<TenantLimitKey> All { get; } =
    [
        PrincipalGrantProjects,
        PrincipalGrantDefinitions,
        SandboxMemoryMiB,
        SandboxCpu,
        SandboxTimeoutSeconds,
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
