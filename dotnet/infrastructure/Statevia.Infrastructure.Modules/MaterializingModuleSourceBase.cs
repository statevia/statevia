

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
/// 取得経路ごとに異なる具体手順は派生側へ、共通の射影・キャッシュの判定・取得の期限は本基底へ寄せる。
/// </para>
/// <para>
/// <c>module.yaml</c> の無い Module も、取得できたものはそのまま渡す。取得元に依らず、ModuleHost が
/// ロード記録に理由を残すため。
/// </para>
/// <para>
/// 本基底は materialize 済みの正本を前提とし、署名検証（<c>ModuleSignatureVerifier</c>）は
/// ModuleHost の load 時に <see cref="DiscoveredModule.ModuleDirectory"/> へ適用される。
/// </para>
/// <para>
/// 派生 Source は、artifact 1 件の取得を <see cref="RunWithArtifactDeadlineAsync{T}"/> で包み、
/// 期限（<see cref="ArtifactDeadline"/>）を掛ける。期限切れはその artifact だけの失敗とし、ほかの artifact の取得は続ける。
/// 呼び出し元のキャンセルは、取得の失敗にせず load 全体を止める。
/// </para>
/// </remarks>
internal abstract class MaterializingModuleSourceBase : IModuleSource
{
    /// <summary>artifact 1 件の取得にかけてよい時間の既定値（5 分）。</summary>
    /// <remarks>
    /// <para>
    /// 下限の理由: Git の取得は、<see cref="HttpClient"/> の既定の期限（1 リクエスト 100 秒）の中で commit の解決と
    /// archive の取得の 2 回を行う。合計の 200 秒より短くすると、いま成功している取得を止めてしまう。
    /// 展開後の上限の 64 MiB を圧縮なしで受け取る場合でも、約 1.8 Mbps の回線で間に合う。
    /// </para>
    /// <para>
    /// 上限の理由: 応答の本文が止まると、OCI と S3 の取得は自分では終わらない。その間は、Service API の起動時の
    /// リモートの読み込みも、<c>default</c> テナントの reload も終わらないので、長くは待たない。
    /// </para>
    /// </remarks>
    internal static readonly TimeSpan DefaultArtifactDeadline = TimeSpan.FromMinutes(5);

    /// <summary>artifact 1 件の取得にかけてよい時間。設定では変えられず、テストだけが短くする。</summary>
    internal TimeSpan ArtifactDeadline { get; init; } = DefaultArtifactDeadline;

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

    /// <summary>artifact 1 件の取得を、期限（<see cref="ArtifactDeadline"/>）つきで実行する。</summary>
    /// <remarks>
    /// 呼び出し元がキャンセルしていないのに取得が打ち切られたときは、<see cref="TimeoutException"/> に変える。
    /// <see cref="OperationCanceledException"/> のままだと、呼び出し元のキャンセルと区別できず、load 全体が止まるため。
    /// <see cref="HttpClient"/> 自身の期限切れも同じ扱いにする。
    /// </remarks>
    /// <typeparam name="T">取得の結果の型。</typeparam>
    /// <param name="acquire">取得の処理。渡したトークンは、期限切れと呼び出し元のキャンセルの両方で打ち切られる。</param>
    /// <param name="cancellationToken">呼び出し元のキャンセル。</param>
    /// <returns><paramref name="acquire"/> の結果。</returns>
    /// <exception cref="TimeoutException">期限、または取得元のクライアント自身の期限を過ぎたとき。</exception>
    /// <exception cref="OperationCanceledException">呼び出し元がキャンセルしたとき。</exception>
    protected async Task<T> RunWithArtifactDeadlineAsync<T>(
        Func<CancellationToken, Task<T>> acquire,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(acquire);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ArtifactDeadline);
        try
        {
            return await acquire(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            var message = deadline.IsCancellationRequested
                ? $"Module artifact acquisition exceeded the deadline of {ArtifactDeadline}."
                : "Module artifact acquisition was aborted by the client's own timeout.";
            throw new TimeoutException(message, ex);
        }
    }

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
