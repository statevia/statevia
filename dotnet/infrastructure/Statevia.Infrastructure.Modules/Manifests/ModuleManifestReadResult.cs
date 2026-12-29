using System.Diagnostics.CodeAnalysis;

namespace Statevia.Infrastructure.Modules.Manifests;

/// <summary><see cref="ModuleManifestReader"/> の結果。</summary>
/// <remarks>
/// 違反は 2 段に分かれる。Module の違反が 1 つでもあれば <see cref="Manifest"/> は <see langword="null"/> で、Module 全体をロードしない。
/// Action の違反は <see cref="RejectedActions"/> に入り、その Action だけを登録しない。
/// </remarks>
public sealed class ModuleManifestReadResult
{
    private ModuleManifestReadResult(
        ModuleManifest? manifest,
        IReadOnlyList<ModuleManifestViolation> violations,
        IReadOnlyList<RejectedManifestAction> rejectedActions)
    {
        Manifest = manifest;
        Violations = violations;
        RejectedActions = rejectedActions;
    }

    /// <summary>読み取った Manifest。Module の違反があれば <see langword="null"/>。</summary>
    /// <remarks>すべての Action に違反があると、<see cref="ModuleManifest.Actions"/> が空の Manifest になる。</remarks>
    public ModuleManifest? Manifest { get; }

    /// <summary>Module の違反。無ければ空。</summary>
    public IReadOnlyList<ModuleManifestViolation> Violations { get; }

    /// <summary>登録しない Action と、その理由。無ければ空。</summary>
    public IReadOnlyList<RejectedManifestAction> RejectedActions { get; }

    /// <summary>Module をロードしてよいか。</summary>
    [MemberNotNullWhen(true, nameof(Manifest))]
    public bool IsValid => Manifest is not null;

    /// <summary>ロードしてよい Module の結果を作る。</summary>
    /// <param name="manifest">読み取った Manifest。</param>
    /// <param name="rejectedActions">登録しない Action。</param>
    /// <returns>結果。</returns>
    internal static ModuleManifestReadResult Accepted(
        ModuleManifest manifest,
        IReadOnlyList<RejectedManifestAction> rejectedActions) =>
        new(manifest, [], rejectedActions);

    /// <summary>ロードしない Module の結果を作る。</summary>
    /// <param name="violations">Module の違反（1 つ以上）。</param>
    /// <returns>結果。</returns>
    internal static ModuleManifestReadResult Rejected(params IReadOnlyList<ModuleManifestViolation> violations) =>
        new(null, violations, []);
}

/// <summary>違反のために登録しない Action。</summary>
/// <param name="ActionId">Manifest に書かれた actionId。無いか、形式に合わなければ <see langword="null"/>（位置は違反から分かる）。</param>
/// <param name="Violations">違反（1 つ以上）。</param>
public sealed record RejectedManifestAction(string? ActionId, IReadOnlyList<ModuleManifestViolation> Violations);
