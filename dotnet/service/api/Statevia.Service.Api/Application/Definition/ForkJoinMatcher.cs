using System.Numerics;

namespace Statevia.Service.Api.Application.Definition;

/// <summary>nodes 形式の定義で、各 Join に枝を供給する Fork を求める。</summary>
/// <remarks>
/// <para>
/// Fork の全枝が Join を供給するとき、その Fork は Join に対応する。枝が Join を供給するのは、次のどちらかのとき。
/// (1) 枝先頭から供給の後続（<c>next</c> / <c>wait</c> の遷移先 / <c>edges</c>。<c>error</c> は数えない）をたどって Join に着く。
/// (2) 枝先頭から着く内側の Fork が 1 つの Join とだけ対応し、その内側 Join の出口が Join に着く。
/// どちらも途中の Join は通り抜けない。3 段以上の入れ子で、中間の Fork が外側の Join にも供給すると誤らないため。
/// </para>
/// <para>
/// 枝の中のやり直しのように、枝が Join を通らずに自分の Fork へ戻る経路は、その Fork の供給に数えない。
/// Join を通らずに互いに行き来する複数の Fork は、どれも内側の Fork として供給しない。対応する Join が互いの結果に依存し、一意に決まらないため。
/// 判定は、枝とノードの宣言順に依存しない。
/// </para>
/// <para>
/// 定義は外部の入力なので、大きさの上限（256KB）以内のどの形でも短い時間で終わり、スタックを使い切らないようにする。
/// 各ノードが供給する Join は、後続と枝が先に決まる順に求め（循環する組の中だけ、増えなくなるまで繰り返す）、Join の集合はビット列でまとめて扱い、再帰しない。
/// </para>
/// </remarks>
internal sealed class ForkJoinMatcher
{
    private const int NotFound = -1;
    private const int BitsPerWord = 64;

    private readonly IReadOnlyList<JoinSupplyNode> _nodes;
    private readonly Dictionary<string, int> _indexByName;

    /// <summary>ノードから次に着くノード。Fork は枝先頭、それ以外は供給の後続。</summary>
    private readonly int[][] _targets;

    /// <summary>Join のノード番号（宣言順）。この並びの位置を、集合のビットの位置に使う。</summary>
    private readonly int[] _joinNodes;
    private readonly int[] _joinIndexByNode;

    /// <summary>Join でないノードごとの、そこから供給する Join。Fork では、対応する内側 Join の出口が着く Join。</summary>
    private readonly ulong[][] _suppliedJoins;

    /// <summary>Fork ごとの、全枝が供給する Join。Fork 以外は <see langword="null"/>。</summary>
    private readonly ulong[]?[] _joinsFedByFork;

    /// <summary>Join ごとの、出口から着く Join。多数の Fork が同じ内側 Join に対応しても 1 回だけ求める。</summary>
    private readonly ulong[]?[] _exitsByJoin;

    /// <summary>全ノードの照合を済ませる。</summary>
    /// <param name="nodes">定義の全ノード（宣言順。名前は大文字小文字を区別せず一意）。</param>
    public ForkJoinMatcher(IReadOnlyList<JoinSupplyNode> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        _nodes = nodes;
        _indexByName = nodes
            .Select(static (node, index) => (node.Name, index))
            .ToDictionary(static x => x.Name, static x => x.index, StringComparer.OrdinalIgnoreCase);
        // 遷移先と枝の存在は Loader が検証済み。subscribe と併記した wait の next だけは検証されず、無い名前が来うるので除く。
        _targets = nodes
            .Select(node => (node.Branches ?? node.Successors).Select(IndexOf).Where(static index => index >= 0).ToArray())
            .ToArray();
        _joinNodes = Enumerable.Range(0, nodes.Count).Where(index => nodes[index].IsJoin).ToArray();
        _joinIndexByNode = new int[nodes.Count];
        Array.Fill(_joinIndexByNode, NotFound);
        for (var join = 0; join < _joinNodes.Length; join++)
        {
            _joinIndexByNode[_joinNodes[join]] = join;
        }

        _suppliedJoins = nodes.Select(_ => NewJoinSet()).ToArray();
        _joinsFedByFork = new ulong[]?[nodes.Count];
        _exitsByJoin = new ulong[]?[_joinNodes.Length];
        foreach (var component in new ComponentFinder(nodes, _targets).FindFromInnermost())
        {
            ResolveComponent(component);
        }
    }

    /// <summary>Join に対応する Fork を宣言順に返す。</summary>
    /// <param name="joinName">Join のノード名。</param>
    /// <returns>対応する Fork 名。無ければ空。一意に対応するかの判断とエラーは呼び出し側が持つ。</returns>
    public IReadOnlyList<string> FindForks(string joinName)
    {
        var join = _joinIndexByNode[_indexByName[joinName]];
        return Enumerable.Range(0, _nodes.Count)
            .Where(node => _joinsFedByFork[node] is { } fed && HasBit(fed, join))
            .Select(node => _nodes[node].Name)
            .ToList();
    }

    /// <summary>互いに行き来できるノードの組について、供給する Join を決める。組の外の後続と枝は決まっていること。</summary>
    private void ResolveComponent(List<int> component)
    {
        var linearNodes = component.Where(node => _nodes[node].Branches is null).ToArray();
        var forks = component.Where(node => _nodes[node].Branches is not null).ToArray();

        // この時点では組の中の Fork の供給が空なので、自分へ戻る経路は Fork の判定に入らない。
        PropagateSupply(linearNodes);
        foreach (var fork in forks)
        {
            _joinsFedByFork[fork] = JoinsFedByAllBranches(fork);
        }

        if (forks is [var onlyFork] && SingleJoinIn(_joinsFedByFork[onlyFork]!) is var innerJoin and not NotFound)
        {
            _suppliedJoins[onlyFork] = _exitsByJoin[innerJoin] ??= ExploreExits(innerJoin);
            PropagateSupply(linearNodes);
        }
    }

    /// <summary>後続の供給を組の中へ行き渡らせる。</summary>
    /// <remarks>組の中は循環しうるので、増えなくなるまで繰り返す。供給は増える一方なので必ず終わる。</remarks>
    private void PropagateSupply(int[] linearNodes)
    {
        bool changed;
        do
        {
            changed = false;
            foreach (var node in linearNodes)
            {
                changed |= AddJoinsFromTargets(node);
            }
        }
        while (changed);
    }

    /// <summary>後続が供給する Join を加える。</summary>
    /// <returns>増えたら <see langword="true"/>。</returns>
    private bool AddJoinsFromTargets(int node)
    {
        var supplied = _suppliedJoins[node];
        var changed = false;
        foreach (var target in _targets[node])
        {
            changed |= _joinIndexByNode[target] is var join and not NotFound
                ? TrySetBit(supplied, join)
                : UnionWith(supplied, _suppliedJoins[target]);
        }

        return changed;
    }

    /// <summary>Fork の全枝が供給する Join を求める。枝先頭が Join の枝は、どの Join も供給しない。</summary>
    private ulong[] JoinsFedByAllBranches(int fork)
    {
        var branches = _targets[fork];
        if (branches.Length < _nodes[fork].Branches!.Count || branches.Any(branch => _nodes[branch].IsJoin))
        {
            return NewJoinSet();
        }

        var fed = (ulong[])_suppliedJoins[branches[0]].Clone();
        foreach (var branch in branches.Skip(1))
        {
            IntersectWith(fed, _suppliedJoins[branch]);
        }

        return fed;
    }

    /// <summary>内側 Join の出口から、Fork と他の Join を通らずに着く Join を求める。</summary>
    private ulong[] ExploreExits(int join)
    {
        var start = _joinNodes[join];
        var exits = NewJoinSet();
        var visited = new HashSet<int> { start };
        var queue = new Queue<int>();
        queue.Enqueue(start);
        while (queue.TryDequeue(out var current))
        {
            foreach (var next in _targets[current])
            {
                if (_joinIndexByNode[next] is var reached and not NotFound)
                {
                    SetBit(exits, reached);
                }
                else if (_nodes[next].Branches is null && visited.Add(next))
                {
                    queue.Enqueue(next);
                }
            }
        }

        return exits;
    }

    private int IndexOf(string name) => _indexByName.GetValueOrDefault(name, NotFound);

    private ulong[] NewJoinSet() => new ulong[(_joinNodes.Length + BitsPerWord - 1) / BitsPerWord];

    /// <summary>集合の Join がただ 1 つならその位置を返す。無い、または 2 つ以上なら <see cref="NotFound"/>。</summary>
    private static int SingleJoinIn(ulong[] joins)
    {
        var word = Array.FindIndex(joins, static bits => bits != 0);
        return word >= 0 && BitOperations.IsPow2(joins[word]) && Array.FindIndex(joins, word + 1, static bits => bits != 0) < 0
            ? (word * BitsPerWord) + BitOperations.TrailingZeroCount(joins[word])
            : NotFound;
    }

    private static bool HasBit(ulong[] bits, int index) => (bits[index / BitsPerWord] & (1UL << (index % BitsPerWord))) != 0;

    private static void SetBit(ulong[] bits, int index) => bits[index / BitsPerWord] |= 1UL << (index % BitsPerWord);

    private static bool TrySetBit(ulong[] bits, int index)
    {
        var added = !HasBit(bits, index);
        SetBit(bits, index);
        return added;
    }

    private static bool UnionWith(ulong[] target, ulong[] other)
    {
        var added = 0UL;
        for (var word = 0; word < target.Length; word++)
        {
            added |= other[word] & ~target[word];
            target[word] |= other[word];
        }

        return added != 0;
    }

    private static void IntersectWith(ulong[] target, ulong[] other)
    {
        for (var word = 0; word < target.Length; word++)
        {
            target[word] &= other[word];
        }
    }

    /// <summary>Join を通らずに互いに行き来できるノードを組にまとめる。</summary>
    /// <remarks>
    /// Tarjan の強連結成分分解。入れ子の深さは定義の大きさまで伸びるので、再帰せずに自前のスタックでたどる。
    /// </remarks>
    private sealed class ComponentFinder
    {
        private readonly IReadOnlyList<JoinSupplyNode> _nodes;
        private readonly int[][] _targets;
        private readonly List<List<int>> _components = [];

        /// <summary>ノードに入った順番。まだ入っていなければ <see cref="NotFound"/>。</summary>
        private readonly int[] _order;

        /// <summary>ノードから戻れる、組の決まっていないノードのうち、最も先に入ったものの順番。</summary>
        private readonly int[] _lowest;
        private readonly int[] _nextTarget;
        private readonly bool[] _isOpen;

        /// <summary>入ったが、まだ組の決まっていないノード。</summary>
        private readonly Stack<int> _open = new();

        /// <summary>始点から今のノードまでの経路。</summary>
        private readonly Stack<int> _path = new();
        private int _enteredCount;

        public ComponentFinder(IReadOnlyList<JoinSupplyNode> nodes, int[][] targets)
        {
            _nodes = nodes;
            _targets = targets;
            _order = new int[nodes.Count];
            Array.Fill(_order, NotFound);
            _lowest = new int[nodes.Count];
            _nextTarget = new int[nodes.Count];
            _isOpen = new bool[nodes.Count];
        }

        /// <summary>後続と枝の組が先に来る順で、すべての組を返す。Join は含めない。</summary>
        public List<List<int>> FindFromInnermost()
        {
            for (var root = 0; root < _nodes.Count; root++)
            {
                EnterIfNew(root);
                while (_path.TryPeek(out var node))
                {
                    if (_nextTarget[node] < _targets[node].Length)
                    {
                        Follow(node, _targets[node][_nextTarget[node]++]);
                    }
                    else
                    {
                        Leave(node);
                    }
                }
            }

            return _components;
        }

        private bool EnterIfNew(int node)
        {
            if (_nodes[node].IsJoin || _order[node] != NotFound)
            {
                return false;
            }

            _order[node] = _lowest[node] = _enteredCount++;
            _isOpen[node] = true;
            _open.Push(node);
            _path.Push(node);
            return true;
        }

        private void Follow(int node, int target)
        {
            if (!EnterIfNew(target) && _isOpen[target])
            {
                _lowest[node] = Math.Min(_lowest[node], _order[target]);
            }
        }

        private void Leave(int node)
        {
            _path.Pop();
            if (_path.TryPeek(out var parent))
            {
                _lowest[parent] = Math.Min(_lowest[parent], _lowest[node]);
            }

            if (_lowest[node] == _order[node])
            {
                CloseComponent(node);
            }
        }

        private void CloseComponent(int first)
        {
            var component = new List<int>();
            int member;
            do
            {
                member = _open.Pop();
                _isOpen[member] = false;
                component.Add(member);
            }
            while (member != first);

            _components.Add(component);
        }
    }
}
