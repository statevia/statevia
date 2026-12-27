namespace Statevia.Core.Engine.Definition.Validation;

/// <summary>定義上の制御辺の種別。</summary>
internal enum ControlEdgeKind
{
    /// <summary><c>on.Completed</c> 等の成功遷移（<c>next</c> / <c>fork</c> / <c>cases</c>）。</summary>
    Completed,

    /// <summary><c>on.Failed</c>（nodes の <c>error</c>）。供給には数えない。</summary>
    Failed,

    /// <summary>Wait <c>events</c>。</summary>
    WaitEvent,

    /// <summary>Wait <c>subscribe</c>。</summary>
    Subscribe
}

/// <summary>状態間の制御辺 1 本。</summary>
/// <param name="From">始点状態名。</param>
/// <param name="To">終点状態名。</param>
/// <param name="Kind">辺の種別。</param>
internal readonly record struct ControlEdge(string From, string To, ControlEdgeKind Kind)
{
    /// <summary>Join 供給の経路に含めるか（Failed は Join 供給に数えない）。</summary>
    public bool CountsAsSupply => Kind is not ControlEdgeKind.Failed;
}

/// <summary>Fork と対応 Join、各枝 Body。</summary>
/// <param name="ForkState">Fork 状態（Start）。</param>
/// <param name="JoinState">対応 Join（End）。</param>
/// <param name="Branches">枝先頭。</param>
/// <param name="JoinSuppliers">供給辺（Failed 以外）だけで <paramref name="JoinState"/> へ到達できる状態。Join 自身を含む。</param>
/// <param name="BranchBodies">枝先頭 → Body 集合（合法な定義では互いに素。Join は含めない）。</param>
/// <param name="SharedBodyStates">2 つ以上の枝の Body に入る状態名。枝の順に Body をたどって最初に現れた順。</param>
internal sealed record ForkJoinPair(
    string ForkState,
    string JoinState,
    IReadOnlyList<string> Branches,
    StateSet JoinSuppliers,
    IReadOnlyDictionary<string, StateSet> BranchBodies,
    IReadOnlyList<string> SharedBodyStates);

/// <summary>ノードが属する Fork-Join ペアと枝先頭。</summary>
/// <param name="Pair">所属ペア。</param>
/// <param name="BranchHead">枝先頭。</param>
internal readonly record struct BodyLocation(ForkJoinPair Pair, string BranchHead);
