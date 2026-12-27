namespace Statevia.Core.Engine.Definition.Validation;

/// <summary>
/// Fork 領域検証用の共有スナップショット。1 回の Validate で一度だけ構築する。
/// </summary>
internal sealed class ForkRegionSnapshot
{
    /// <summary>制御辺（Failed 含む）。</summary>
    public required IReadOnlyList<ControlEdge> Edges { get; init; }

    /// <summary>Fork 状態 → 枝先頭。</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<string>> Forks { get; init; }

    /// <summary>Join 状態 → all。</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<string>> Joins { get; init; }

    /// <summary>対応が取れた Fork-Join ペア。</summary>
    public required IReadOnlyList<ForkJoinPair> Pairs { get; init; }

    /// <summary>Fork 状態 → 対応が取れた Fork-Join ペア。</summary>
    public required IReadOnlyDictionary<string, ForkJoinPair> PairsByFork { get; init; }

    /// <summary>状態名 → 属するペアと枝先頭。どの枝の Body にも無い状態は載せない。</summary>
    /// <remarks>複数の Body に入る状態は、ペアの順・枝の順で最初のものに属するとみなす。</remarks>
    public required IReadOnlyDictionary<string, BodyLocation> BodyLocations { get; init; }

    /// <summary>対応 Join が無い Fork。</summary>
    public required IReadOnlyList<string> UnpairedForks { get; init; }

    /// <summary>対応 Fork が無い Join。</summary>
    public required IReadOnlyList<string> UnpairedJoins { get; init; }

    /// <summary>同一 Join を非入れ子の複数 Fork が供給する組。</summary>
    public required IReadOnlyList<(string JoinState, IReadOnlyList<string> ForkStates)> AmbiguousJoins { get; init; }
}
