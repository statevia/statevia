namespace Statevia.Service.Api.Application.Definition;

/// <summary>Join と Fork の対応付けに使う、nodes 形式のノード 1 件。</summary>
/// <param name="Name">ノード名。</param>
/// <param name="IsJoin">Join か。</param>
/// <param name="Successors">供給の後続（<c>next</c> / <c>wait</c> の遷移先 / <c>edges</c>）。<c>error</c> と Fork の枝は含めない。</param>
/// <param name="Branches">Fork の枝先頭（2 本以上あることは呼び出し側が検証済み）。Fork でなければ <see langword="null"/>。</param>
internal sealed record JoinSupplyNode(
    string Name,
    bool IsJoin,
    IReadOnlyList<string> Successors,
    IReadOnlyList<string>? Branches);
