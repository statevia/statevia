namespace Statevia.Core.Actions.Abstractions.Modules;

/// <summary>Source → ModuleHost 間で受け渡す、発見済み Action Module 1 件分の DTO。</summary>
/// <remarks>
/// <para>
/// <b>受け渡し DTO 兼 Catalog 登録モデル</b>であり、ローカルに実体化された正本である
/// <see cref="MaterializedModule"/> とは責務が異なる。Source が materialize した
/// <see cref="MaterializedModule"/> から本 DTO へ射影して ModuleHost へ渡す。
/// </para>
/// <para>
/// <c>module.yaml</c> の無いディレクトリも含む。ModuleHost がロード記録に理由を残し、運用者が一覧で気づけるようにするため。
/// </para>
/// </remarks>
/// <param name="ModuleDirectoryName">Module ディレクトリの名前。</param>
/// <param name="ModuleDirectory">Module ディレクトリの絶対パス。ロード済みかを判定するキーになる。</param>
/// <param name="SourceLabel">発見元ラベル（例: filesystem / oci:{ref}）。</param>
public sealed record DiscoveredModule(
    string ModuleDirectoryName,
    string ModuleDirectory,
    string? SourceLabel = null);
