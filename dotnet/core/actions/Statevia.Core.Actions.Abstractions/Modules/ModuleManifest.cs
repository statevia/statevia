using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Actions.Abstractions.Publication;

namespace Statevia.Core.Actions.Abstractions.Modules;

/// <summary>Manifest。Module の公開契約を書いた <c>module.yaml</c> の内容。</summary>
/// <remarks>
/// Module 段の <c>execution</c> の既定は、読み取りのときに各 Action へ重ねてある。
/// TrustLevel・所有テナント・Execution Mode は Manifest に書けない。ホストが決める。
/// </remarks>
/// <param name="ModuleId">Module ID。</param>
/// <param name="Name">表示名。</param>
/// <param name="Version">Module の版。</param>
/// <param name="Actions">登録できる Action。違反のあった Action は含まない。</param>
public sealed record ModuleManifest(
    string ModuleId,
    string Name,
    string Version,
    IReadOnlyList<ModuleManifestAction> Actions)
{
    /// <summary>Module ディレクトリの直下に置くファイルの名前。</summary>
    public const string FileName = "module.yaml";
}

/// <summary>Manifest に書かれた 1 つの Action。</summary>
/// <param name="ActionId">actionId（<c>{moduleId}.{actionName}</c>）。</param>
/// <param name="Execution">Execution Contract の宣言値。起動口を必ず持つ。</param>
/// <param name="Publication">表示名、入出力の schema、UI 情報。</param>
public sealed record ModuleManifestAction(
    string ActionId,
    ActionExecutionContract Execution,
    ActionPublication Publication);
