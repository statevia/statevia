using System.Collections;
using Statevia.Core.Engine.FSM;

namespace Statevia.Core.Engine.Definition.Validation;

/// <summary>
/// 制御辺と Fork-Join ペア・枝 Body を 1 回構築する。
/// </summary>
internal static class ForkRegionSnapshotBuilder
{
    private static readonly IReadOnlyDictionary<string, TransitionDefinition> EmptyOn =
        new Dictionary<string, TransitionDefinition>(StringComparer.OrdinalIgnoreCase);

    /// <summary>定義からスナップショットを構築する。</summary>
    /// <param name="definition">検証対象。</param>
    /// <returns>Fork 領域スナップショット。</returns>
    public static ForkRegionSnapshot Build(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var edges = CollectEdges(definition);
        var forks = CollectForks(definition);
        var joins = CollectJoins(definition);
        var graph = new ControlGraph(
            definition.States.Keys
                .Concat(forks.Values.SelectMany(static branches => branches))
                .Concat(joins.Values.SelectMany(static all => all)),
            edges);
        var (matches, unpairedForks, unpairedJoins, ambiguous) = PairForkJoins(forks, joins, graph);

        // 複数の Fork が同じ Join と対になることがあるので、Join だけで決まる計算は Join ごとに 1 回にする。
        // 対になる Fork の枝の集合はどれも等しいので、枝先頭も Join ごとに決まる。
        var walks = matches
            .DistinctBy(static m => m.JoinState, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static m => m.JoinState,
                m => new BranchBodyWalk(graph, m.JoinState, forks[m.ForkState], matches),
                StringComparer.OrdinalIgnoreCase);
        var locations = new Dictionary<string, BodyLocation>(StringComparer.OrdinalIgnoreCase);
        var pairs = matches
            .Select(m => BuildPair(m, forks[m.ForkState], walks[m.JoinState], graph, locations))
            .ToArray();

        return new ForkRegionSnapshot
        {
            Edges = edges,
            Forks = forks,
            Joins = joins,
            Pairs = pairs,
            PairsByFork = pairs.ToDictionary(static p => p.ForkState, StringComparer.OrdinalIgnoreCase),
            BodyLocations = locations,
            UnpairedForks = unpairedForks,
            UnpairedJoins = unpairedJoins,
            AmbiguousJoins = ambiguous
        };
    }

    private static List<ControlEdge> CollectEdges(WorkflowDefinition definition) =>
        definition.States.SelectMany(static kv => EdgesFrom(kv.Key, kv.Value)).ToList();

    private static IEnumerable<ControlEdge> EdgesFrom(string stateName, StateDefinition stateDef)
    {
        var onEdges = (stateDef.On ?? EmptyOn)
            .SelectMany(kv =>
            {
                var kind = IsFailedFact(kv.Key) ? ControlEdgeKind.Failed : ControlEdgeKind.Completed;
                return EnumerateTargets(kv.Value).Select(to => new ControlEdge(stateName, to, kind));
            });
        if (stateDef.Wait is not { } wait)
        {
            return onEdges;
        }

        var waitEdges = wait.Events.Values.Select(to => new ControlEdge(stateName, to, ControlEdgeKind.WaitEvent));
        var subscribeEdges = wait.Subscribe.Select(sub => new ControlEdge(stateName, sub.Next, ControlEdgeKind.Subscribe));
        return onEdges.Concat(waitEdges).Concat(subscribeEdges);
    }

    private static bool IsFailedFact(string fact) =>
        string.Equals(fact, Fact.Failed, StringComparison.OrdinalIgnoreCase)
        || string.Equals(fact, Fact.Cancelled, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> EnumerateTargets(TransitionDefinition? trans)
    {
        if (trans is null)
        {
            return [];
        }

        IEnumerable<string> next = string.IsNullOrWhiteSpace(trans.Next) ? [] : [trans.Next];
        IEnumerable<string> forks = trans.Fork?.Where(static s => !string.IsNullOrWhiteSpace(s)) ?? [];
        IEnumerable<string> cases = trans.Cases?.SelectMany(static c => EnumerateTargets(c.Transition)) ?? [];
        return next.Concat(forks).Concat(cases).Concat(EnumerateTargets(trans.Default));
    }

    private static Dictionary<string, IReadOnlyList<string>> CollectForks(WorkflowDefinition definition) =>
        definition.States
            .Select(kv => (
                kv.Key,
                Branches: kv.Value.On?.Values
                    .Select(static t => t.Fork)
                    .FirstOrDefault(static f => f is { Count: > 0 })))
            .Where(static x => x.Branches is { Count: > 0 })
            .ToDictionary(static x => x.Key, static x => x.Branches!, StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, IReadOnlyList<string>> CollectJoins(WorkflowDefinition definition) =>
        definition.States
            .Where(static kv => kv.Value.Join?.All is { Count: > 0 })
            .ToDictionary(
                static kv => kv.Key,
                static kv => kv.Value.Join!.All,
                StringComparer.OrdinalIgnoreCase);

    private static (
        List<(string ForkState, string JoinState)> Matches,
        List<string> UnpairedForks,
        List<string> UnpairedJoins,
        List<(string JoinState, IReadOnlyList<string> ForkStates)> Ambiguous) PairForkJoins(
        IReadOnlyDictionary<string, IReadOnlyList<string>> forks,
        IReadOnlyDictionary<string, IReadOnlyList<string>> joins,
        ControlGraph graph)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var joinsByBranchSet = joins.ToLookup(j => BranchSetKey(j.Value, graph), static j => j.Key, StringComparer.Ordinal);
        var candidates = forks
            .Select(f => (ForkState: f.Key, JoinStates: joinsByBranchSet[BranchSetKey(f.Value, graph)].ToArray()))
            .ToArray();
        var matches = candidates
            .Where(static c => c.JoinStates.Length == 1)
            .Select(static c => (c.ForkState, JoinState: c.JoinStates[0]))
            .ToList();
        var unpairedForks = candidates
            .Where(static c => c.JoinStates.Length != 1)
            .Select(static c => c.ForkState)
            .ToList();

        var pairedJoins = new HashSet<string>(matches.Select(static m => m.JoinState), comparer);
        var unpairedJoins = joins.Keys.Where(j => !pairedJoins.Contains(j)).ToList();
        var ambiguous = matches
            .GroupBy(static m => m.JoinState, static m => m.ForkState, comparer)
            .Where(static g => g.Skip(1).Any())
            .Select(static g => (g.Key, (IReadOnlyList<string>)g.ToArray()))
            .ToList();

        return (matches, unpairedForks, unpairedJoins, ambiguous);
    }

    /// <summary>状態名の集合が等しいときだけ一致するキー。順序・重複・大文字と小文字の違いは無視する。</summary>
    private static string BranchSetKey(IEnumerable<string> stateNames, ControlGraph graph) =>
        string.Join(',', stateNames.Select(graph.IdOf).Distinct().Order());

    /// <summary>枝ごとの Body を求めてペアを作り、まだどこにも属さない状態の所属を <paramref name="locations"/> に足す。</summary>
    private static ForkJoinPair BuildPair(
        (string ForkState, string JoinState) match,
        IReadOnlyList<string> branches,
        BranchBodyWalk walk,
        ControlGraph graph,
        Dictionary<string, BodyLocation> locations)
    {
        var ownFork = graph.IdOf(match.ForkState);
        var branchCounts = new int[graph.Count];
        var firstSeen = new List<(int State, string Head)>();
        var bodies = new Dictionary<string, StateSet>(StringComparer.OrdinalIgnoreCase);
        foreach (var head in branches)
        {
            var members = new BitArray(graph.Count);
            foreach (var state in walk.From(graph.IdOf(head), ownFork))
            {
                members[state] = true;
                if (branchCounts[state]++ == 0)
                {
                    firstSeen.Add((state, head));
                }
            }

            bodies.Add(head, graph.CreateSet(members));
        }

        var pair = new ForkJoinPair(
            match.ForkState,
            match.JoinState,
            branches,
            walk.JoinSuppliers,
            bodies,
            firstSeen.Where(x => branchCounts[x.State] > 1).Select(x => graph.NameOf(x.State)).ToArray());
        foreach (var (state, head) in firstSeen)
        {
            // 複数の Body に入る状態は、ペアの順・枝の順で最初のものに属するとみなす。
            locations.TryAdd(graph.NameOf(state), new BodyLocation(pair, head));
        }

        return pair;
    }

    /// <summary>1 つの Join と対になる Fork について、枝先頭から Body をたどる。</summary>
    private sealed class BranchBodyWalk
    {
        private readonly ControlGraph _graph;
        private readonly int _joinState;
        private readonly BitArray _insideBranch;
        private readonly BitArray _nestedForks;

        /// <summary>Join だけで決まる集合を求めておく。</summary>
        /// <param name="graph">制御辺のグラフ。</param>
        /// <param name="joinState">対応 Join の状態名。</param>
        /// <param name="branches">対になる Fork の枝先頭。</param>
        /// <param name="matches">すべての Fork と Join の対応。入れ子の Fork を見分けるのに使う。</param>
        public BranchBodyWalk(
            ControlGraph graph,
            string joinState,
            IReadOnlyList<string> branches,
            IReadOnlyList<(string ForkState, string JoinState)> matches)
        {
            _graph = graph;
            _joinState = graph.IdOf(joinState);
            JoinSuppliers = graph.StatesReaching(joinState, supplyOnly: true);

            // Join へ届き、Join でも枝先頭でもない状態だけが Body の途中に入る。
            var reachesJoin = graph.StatesReaching(joinState, supplyOnly: false);
            _insideBranch = new BitArray(graph.Count);
            for (var state = 0; state < graph.Count; state++)
            {
                _insideBranch[state] = state != _joinState && reachesJoin.Contains(state);
            }

            foreach (var head in branches)
            {
                _insideBranch[graph.IdOf(head)] = false;
            }

            _nestedForks = new BitArray(graph.Count);
            foreach (var match in matches.Where(m => JoinSuppliers.Contains(m.JoinState)))
            {
                _nestedForks[graph.IdOf(match.ForkState)] = true;
            }
        }

        /// <summary>供給辺（Failed 以外）だけで Join へ到達できる状態。Join 自身を含む。</summary>
        public StateSet JoinSuppliers { get; }

        /// <summary>枝先頭の Body を幅優先でたどる。入れ子の Fork は Body に含めるが、その先はたどらない。</summary>
        /// <param name="head">枝先頭の番号。</param>
        /// <param name="ownFork">枝を持つ Fork の番号。自分自身は入れ子とみなさない。</param>
        /// <returns>Body の状態の番号。たどった順で、重複しない。枝先頭が Join 自身なら空。</returns>
        public List<int> From(int head, int ownFork)
        {
            if (head == _joinState)
            {
                return [];
            }

            var body = new List<int> { head };
            var visited = new BitArray(_graph.Count);
            visited[head] = true;
            for (var i = 0; i < body.Count; i++)
            {
                var current = body[i];
                if (_nestedForks[current] && current != ownFork)
                {
                    continue;
                }

                foreach (var next in _graph.SuccessorsOf(current))
                {
                    if (_insideBranch[next] && !visited[next])
                    {
                        visited[next] = true;
                        body.Add(next);
                    }
                }
            }

            return body;
        }
    }
}
