

namespace Statevia.Infrastructure.Modules;

/// <summary>
/// リモート取得を伴う <see cref="IModuleSource"/> の共通基底。取得元に依らず ModuleHost が
/// 同一手順で load できるよう、Module を <see cref="MaterializedModule"/>（ローカル正本）へ
/// materialize し、受け渡し DTO <see cref="DiscoveredModule"/> へ射影する責務を集約する。
/// </summary>
/// <remarks>
/// <para>
/// 派生 Source（例: OCI）は <see cref="MaterializeModulesAsync"/> に
/// 「acquire → cache(digest) → verify → extract → materialize」の取得パイプラインを実装する。
/// 取得経路ごとに異なる具体手順は派生側へ、共通の射影とキャッシュの判定は本基底へ寄せる。
/// </para>
/// <para>
/// <c>module.yaml</c> の無い Module も、取得できたものはそのまま渡す。取得元に依らず、ModuleHost が
/// ロード記録に理由を残すため。
/// </para>
/// <para>
/// 本基底は materialize 済みの正本を前提とし、署名検証（<c>ModuleSignatureVerifier</c>）は
/// ModuleHost の load 時に <see cref="DiscoveredModule.ModuleDirectory"/> へ適用される。
/// </para>
/// </remarks>
internal abstract class MaterializingModuleSourceBase : IModuleSource
{
    /// <inheritdoc />
    public abstract int Priority { get; }

    /// <summary>
    /// 取得元種別（例: <c>oci</c>）。<see cref="MaterializedModule.SourceLabel"/> 未指定時の
    /// 既定ラベルとして用い、可観測性のため discover 結果へ伝播する。
    /// </summary>
    protected abstract string SourceType { get; }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DiscoveredModule>> DiscoverAsync(CancellationToken cancellationToken)
    {
        var materialized = await MaterializeModulesAsync(cancellationToken).ConfigureAwait(false);
        return materialized.Select(ToDiscoveredModule).ToList();
    }

    /// <summary>
    /// 取得元から Module を取得・検証・展開し、ローカル正本 <see cref="MaterializedModule"/> を返す。
    /// </summary>
    /// <param name="cancellationToken">キャンセル。</param>
    /// <returns>materialize 済み Module の一覧（0 件可）。</returns>
    protected abstract Task<IReadOnlyList<MaterializedModule>> MaterializeModulesAsync(CancellationToken cancellationToken);

    /// <summary>正本 <see cref="MaterializedModule"/> を受け渡し DTO <see cref="DiscoveredModule"/> へ射影する。</summary>
    /// <param name="materialized">materialize 済み正本。</param>
    /// <returns>ModuleHost へ渡す DTO。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="materialized"/> が <see langword="null"/> の場合。</exception>
    protected DiscoveredModule ToDiscoveredModule(MaterializedModule materialized)
    {
        ArgumentNullException.ThrowIfNull(materialized);

        var moduleDirectory = Path.TrimEndingDirectorySeparator(materialized.ModuleDirectory);
        return new DiscoveredModule(
            Path.GetFileName(moduleDirectory),
            moduleDirectory,
            materialized.SourceLabel ?? SourceType);
    }

    /// <summary>キャッシュのディレクトリから、展開済みの Module ディレクトリを探す。</summary>
    /// <remarks>
    /// <c>module.yaml</c> は展開の最後に書くので、あれば展開が終わっている。
    /// 無いキャッシュ（途中で止まった展開、古い形の Module）は使わず、取得し直す。
    /// </remarks>
    /// <param name="artifactCacheDir">1 つの成果物のキャッシュのディレクトリ。</param>
    /// <returns>Module ディレクトリの絶対パス。使えるものが無ければ <see langword="null"/>。</returns>
    protected static string? FindCachedModuleDirectory(string artifactCacheDir) =>
        Directory.Exists(artifactCacheDir)
        && Directory.GetDirectories(artifactCacheDir) is [var moduleDirectory]
        && File.Exists(Path.Combine(moduleDirectory, ModuleManifest.FileName))
            ? moduleDirectory
            : null;
}
