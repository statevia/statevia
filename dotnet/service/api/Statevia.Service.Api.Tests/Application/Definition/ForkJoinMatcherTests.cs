using Statevia.Service.Api.Application.Definition;

namespace Statevia.Service.Api.Tests.Application.Definition;

/// <summary><see cref="ForkJoinMatcher"/> が Join ごとに求める Fork のシナリオ。</summary>
public sealed class ForkJoinMatcherTests
{
    /// <summary>全枝が Join に着く Fork だけが対応する。</summary>
    [Fact]
    public void FindForks_WhenOneBranchMissesJoin_ReturnsNoFork()
    {
        // Arrange
        JoinSupplyNode[] nodes = [Fork("f", "a", "b"), Step("a", "join"), Step("b", "end"), Join("join", "end"), Step("end")];

        // Act
        var matcher = new ForkJoinMatcher(nodes);

        // Assert
        Assert.Empty(matcher.FindForks("join"));
    }

    /// <summary>名前の大文字小文字を区別せずにたどる。</summary>
    [Fact]
    public void FindForks_WhenReferencesDifferInCase_StillMatches()
    {
        // Arrange
        JoinSupplyNode[] nodes = [Fork("f", "A", "B"), Step("a", "JOIN"), Step("b", "Join"), Join("join", "end"), Step("end")];

        // Act
        var matcher = new ForkJoinMatcher(nodes);

        // Assert
        Assert.Equal(["f"], matcher.FindForks("join"));
    }

    /// <summary>枝が先に着いた Join を通り抜けて、その先の Join を供給することはない。</summary>
    [Fact]
    public void FindForks_WhenAnotherJoinIsOnThePath_DoesNotPassThrough()
    {
        // Arrange
        JoinSupplyNode[] nodes = [Fork("f", "a", "b"), Step("a", "first"), Step("b", "first"), Join("first", "second"), Join("second")];

        // Act
        var matcher = new ForkJoinMatcher(nodes);

        // Assert
        Assert.Equal(["f"], matcher.FindForks("first"));
        Assert.Empty(matcher.FindForks("second"));
    }

    /// <summary>枝先頭が Join の Fork は、どの Join にも対応しない。</summary>
    [Fact]
    public void FindForks_WhenBranchHeadIsJoin_ReturnsNoFork()
    {
        // Arrange
        JoinSupplyNode[] nodes = [Fork("f", "a", "join"), Step("a", "join"), Join("join")];

        // Act
        var matcher = new ForkJoinMatcher(nodes);

        // Assert
        Assert.Empty(matcher.FindForks("join"));
    }

    /// <summary>複数の Fork が同じ Join に対応するときは、宣言順にすべて返す。</summary>
    [Fact]
    public void FindForks_WhenForksShareBranches_ReturnsAllInDeclarationOrder()
    {
        // Arrange
        JoinSupplyNode[] nodes = [Fork("f2", "a", "b"), Fork("f1", "a", "b"), Step("a", "join"), Step("b", "join"), Join("join")];

        // Act
        var matcher = new ForkJoinMatcher(nodes);

        // Assert
        Assert.Equal(["f2", "f1"], matcher.FindForks("join"));
    }

    /// <summary>内側の Fork が 2 つの Join に対応するときは、どちらの出口も外側の供給に数えない。</summary>
    [Fact]
    public void FindForks_WhenInnerForkFeedsTwoJoins_DoesNotFeedOuterJoin()
    {
        // Arrange
        JoinSupplyNode[] nodes =
        [
            Fork("outer", "a", "inner"),
            Step("a", "outerJoin"),
            Fork("inner", "b", "c"),
            Step("b", "join1", "join2"),
            Step("c", "join1", "join2"),
            Join("join1", "outerJoin"),
            Join("join2", "outerJoin"),
            Join("outerJoin")
        ];

        // Act
        var matcher = new ForkJoinMatcher(nodes);

        // Assert
        Assert.Equal(["inner"], matcher.FindForks("join1"));
        Assert.Equal(["inner"], matcher.FindForks("join2"));
        Assert.Empty(matcher.FindForks("outerJoin"));
    }

    /// <summary>2 本の枝が同じ内側の Fork に着くときも、どちらの枝も供給に数える（枝の重なりは Engine の検証が拒否する）。</summary>
    [Fact]
    public void FindForks_WhenTwoBranchesShareInnerFork_FeedsOuterJoin()
    {
        // Arrange
        JoinSupplyNode[] nodes =
        [
            Fork("outer", "a", "b"),
            Step("a", "inner"),
            Step("b", "inner"),
            Fork("inner", "c", "d"),
            Step("c", "innerJoin"),
            Step("d", "innerJoin"),
            Join("innerJoin", "outerJoin"),
            Join("outerJoin")
        ];

        // Act
        var matcher = new ForkJoinMatcher(nodes);

        // Assert
        Assert.Equal(["inner"], matcher.FindForks("innerJoin"));
        Assert.Equal(["outer"], matcher.FindForks("outerJoin"));
    }

    /// <summary>3 段の入れ子で、枝に内側の Fork を先に書いても後に書いても、各 Join は同じ段の Fork に対応する。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FindForks_WhenNestedThreeLevels_DoesNotDependOnBranchOrder(bool innerForkFirst)
    {
        // Arrange
        string[] Order(string step, string inner) => innerForkFirst ? [inner, step] : [step, inner];
        JoinSupplyNode[] nodes =
        [
            Join("j0"),
            Join("j1", "j0"),
            Join("j2", "j1"),
            Fork("f0", Order("a0", "f1")),
            Fork("f1", Order("a1", "f2")),
            Fork("f2", Order("a2", "z")),
            Step("a0", "j0"),
            Step("a1", "j1"),
            Step("a2", "j2"),
            Step("z", "j2")
        ];

        // Act
        var matcher = new ForkJoinMatcher(nodes);

        // Assert
        Assert.Equal(["f0"], matcher.FindForks("j0"));
        Assert.Equal(["f1"], matcher.FindForks("j1"));
        Assert.Equal(["f2"], matcher.FindForks("j2"));
    }

    /// <summary>Fork どうしが循環していても終わり、循環だけでは供給と数えない。</summary>
    [Fact]
    public void FindForks_WhenForksFormCycle_TerminatesWithoutMatch()
    {
        // Arrange
        JoinSupplyNode[] nodes = [Fork("f1", "a", "f2"), Fork("f2", "a", "f1"), Step("a", "join"), Join("join", "f1")];

        // Act
        var matcher = new ForkJoinMatcher(nodes);

        // Assert
        Assert.Empty(matcher.FindForks("join"));
    }

    /// <summary>枝の中のやり直しのように、Fork を含まない循環を通っても Join への供給を求められる。</summary>
    [Fact]
    public void FindForks_WhenBranchLoopsBeforeJoin_StillMatches()
    {
        // Arrange
        JoinSupplyNode[] nodes = [Fork("f", "a", "b"), Step("a", "check"), Step("check", "a", "join"), Step("b", "join"), Join("join")];

        // Act
        var matcher = new ForkJoinMatcher(nodes);

        // Assert
        Assert.Equal(["f"], matcher.FindForks("join"));
    }

    /// <summary>内側の Fork の枝が、やり直しで自分の Fork へ戻っても、内側の Fork は外側の Join を供給する。</summary>
    [Fact]
    public void FindForks_WhenInnerBranchRetriesItsFork_StillFeedsOuterJoin()
    {
        // Arrange
        JoinSupplyNode[] nodes =
        [
            Fork("outer", "a", "m"),
            Step("a", "outerJoin"),
            Step("m", "inner"),
            Fork("inner", "b", "c"),
            Step("b", "innerJoin"),
            Step("c", "innerJoin", "inner"),
            Join("innerJoin", "outerJoin"),
            Join("outerJoin")
        ];

        // Act
        var matcher = new ForkJoinMatcher(nodes);

        // Assert
        Assert.Equal(["inner"], matcher.FindForks("innerJoin"));
        Assert.Equal(["outer"], matcher.FindForks("outerJoin"));
    }

    /// <summary>Join を通らずに互いに行き来する Fork は、どちらも内側の Fork として外側の Join を供給しない。</summary>
    [Fact]
    public void FindForks_WhenInnerForksReturnToEachOther_DoesNotFeedOuterJoin()
    {
        // Arrange
        JoinSupplyNode[] nodes =
        [
            Fork("outer", "a", "inner1"),
            Step("a", "outerJoin"),
            Fork("inner1", "b1", "c1"),
            Step("b1", "innerJoin1"),
            Step("c1", "innerJoin1", "inner2"),
            Fork("inner2", "b2", "c2"),
            Step("b2", "innerJoin2"),
            Step("c2", "innerJoin2", "inner1"),
            Join("innerJoin1", "outerJoin"),
            Join("innerJoin2", "outerJoin"),
            Join("outerJoin")
        ];

        // Act
        var matcher = new ForkJoinMatcher(nodes);

        // Assert
        Assert.Equal(["inner1"], matcher.FindForks("innerJoin1"));
        Assert.Equal(["inner2"], matcher.FindForks("innerJoin2"));
        Assert.Empty(matcher.FindForks("outerJoin"));
    }

    /// <summary>循環・共有した枝・複数の Join を含む乱数のグラフで、規則をそのまま書いた参照実装と同じ結果になる。</summary>
    [Fact]
    public void FindForks_ForRandomGraphs_AgreesWithNaiveReference()
    {
        // Arrange
        var graphs = Enumerable.Range(0, 5000).Select(seed => RandomGraph(new Random(seed))).ToList();

        // Act
        var actual = graphs.Select(FindAllForks).ToList();

        // Assert
        Assert.All(graphs.Zip(actual), pair => Assert.Equal(new NaiveReference(pair.First).FindAllForks(), pair.Second));
        Assert.Contains(actual, result => result.Values.Any(forks => forks.Count == 1));
        Assert.Contains(actual, result => result.Values.Any(forks => forks.Count > 1));
    }

    /// <summary>乱数のグラフで、ノードと枝の宣言順を逆にしても、対応する Fork の集合は変わらない。</summary>
    [Fact]
    public void FindForks_WhenDeclarationOrderIsReversed_ReturnsSameForks()
    {
        // Arrange
        var graphs = Enumerable.Range(0, 2000).Select(seed => RandomGraph(new Random(seed))).ToList();
        var reversed = graphs
            .Select(nodes => nodes.Select(node => node with { Branches = node.Branches?.Reverse().ToList() }).Reverse().ToList())
            .ToList();

        // Act
        var original = graphs.Select(FindAllForks).ToList();
        var actual = reversed.Select(FindAllForks).ToList();

        // Assert
        Assert.All(original.Zip(actual), pair => Assert.All(
            pair.First,
            entry => Assert.Equal(entry.Value.Order(), pair.Second[entry.Key].Order())));
    }

    private static Dictionary<string, IReadOnlyList<string>> FindAllForks(List<JoinSupplyNode> nodes)
    {
        var matcher = new ForkJoinMatcher(nodes);
        return nodes.Where(node => node.IsJoin).ToDictionary(join => join.Name, join => matcher.FindForks(join.Name));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA5394:Do not use insecure randomness",
        Justification = "固定シードで再現できるテスト用のグラフを作るだけで、安全性には使わない。")]
    private static List<JoinSupplyNode> RandomGraph(Random random)
    {
        var count = random.Next(4, 26);
        var span = random.Next(2, 9);
        var forwardOnly = random.Next(2) == 0;
        var kinds = Enumerable.Range(0, count).Select(_ => "SFFJJ"[random.Next(5)]).ToArray();
        string[] Targets(int from, int targetCount) => Enumerable.Range(0, targetCount)
            .Select(_ => $"n{(forwardOnly ? Math.Min(count - 1, from + 1 + random.Next(span)) : random.Next(count))}")
            .ToArray();
        return kinds.Select((kind, i) => kind switch
        {
            'F' => Fork($"n{i}", Targets(i, random.Next(2, 4))),
            'J' => Join($"n{i}", Targets(i, 1)),
            _ => Step($"n{i}", Targets(i, random.Next(1, 4)))
        }).ToList();
    }

    /// <summary>Join と Fork の組を 1 つずつ、再帰で判定する参照実装。</summary>
    private sealed class NaiveReference(List<JoinSupplyNode> nodes)
    {
        private readonly Dictionary<string, JoinSupplyNode> _byName = nodes.ToDictionary(node => node.Name);
        private readonly Dictionary<string, HashSet<string>> _suppliedByInnerFork = [];

        public Dictionary<string, IReadOnlyList<string>> FindAllForks() => nodes.Where(node => node.IsJoin).ToDictionary(
            join => join.Name,
            join => (IReadOnlyList<string>)nodes
                .Where(node => node.Branches is not null && Feeds(node, join.Name))
                .Select(node => node.Name)
                .ToList());

        private bool Feeds(JoinSupplyNode fork, string join) =>
            fork.Branches!.All(branch => !_byName[branch].IsJoin
                && Reach([branch], throughForks: false) is var reach
                && (reach.Joins.Contains(join) || reach.Forks.Any(inner => inner != fork && SuppliesAsInner(inner, join))));

        private bool SuppliesAsInner(JoinSupplyNode inner, string join)
        {
            if (!_suppliedByInnerFork.TryGetValue(inner.Name, out var supplied))
            {
                supplied = _suppliedByInnerFork[inner.Name] = JoinsSuppliedByInner(inner);
            }

            return supplied.Contains(join);
        }

        private HashSet<string> JoinsSuppliedByInner(JoinSupplyNode inner)
        {
            var reachable = Reach(inner.Branches!, throughForks: true).Forks;
            if (reachable.Any(other => other != inner && Reach(other.Branches!, throughForks: true).Forks.Contains(inner)))
            {
                return [];
            }

            var paired = nodes.Where(node => node.IsJoin && Feeds(inner, node.Name)).ToList();
            return paired is [var innerJoin] ? Reach(innerJoin.Successors, throughForks: false).Joins : [];
        }

        private (HashSet<string> Joins, HashSet<JoinSupplyNode> Forks) Reach(IEnumerable<string> starts, bool throughForks)
        {
            var visited = new HashSet<string>();
            var pending = new Stack<string>(starts);
            while (pending.TryPop(out var name))
            {
                var node = _byName[name];
                if (visited.Add(name) && !node.IsJoin)
                {
                    var nexts = throughForks ? node.Branches ?? node.Successors : node.Successors;
                    nexts.ToList().ForEach(pending.Push);
                }
            }

            var reached = visited.Select(name => _byName[name]).ToList();
            return (reached.Where(node => node.IsJoin).Select(node => node.Name).ToHashSet(),
                reached.Where(node => node.Branches is not null).ToHashSet());
        }
    }

    private static JoinSupplyNode Step(string name, params string[] successors) => new(name, false, successors, null);

    private static JoinSupplyNode Join(string name, params string[] successors) => new(name, true, successors, null);

    private static JoinSupplyNode Fork(string name, params string[] branches) => new(name, false, [], branches);
}
