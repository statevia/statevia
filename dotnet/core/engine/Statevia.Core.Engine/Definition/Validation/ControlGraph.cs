using System.Collections;

namespace Statevia.Core.Engine.Definition.Validation;

/// <summary>制御辺のグラフ。状態名を番号に置き換え、到達判定を 1 回の走査でまとめて求める。</summary>
/// <remarks>
/// <para><see cref="ForkRegionSnapshotBuilder"/> が 1 回の検証で 1 つ作る。状態名の大文字と小文字は区別しない。</para>
/// <para>
/// 2 点間の到達を辺ごとに調べると、小さな定義でも検証が分単位になる。
/// 行き先から逆にたどって「届く状態の集合」を先に求め、以後の判定は集合の参照で済ませる。
/// </para>
/// </remarks>
internal sealed class ControlGraph
{
    private readonly Dictionary<string, int> _ids;
    private readonly string[] _names;
    private readonly List<int>[] _successors;
    private readonly List<int>[] _predecessors;
    private readonly List<int>[] _supplyPredecessors;

    /// <summary>状態名と制御辺からグラフを作る。</summary>
    /// <param name="names">グラフに載せる状態名。重複してよい。辺の端点は、ここに無くても載せる。</param>
    /// <param name="edges">制御辺（Failed を含む）。</param>
    public ControlGraph(IEnumerable<string> names, IReadOnlyList<ControlEdge> edges)
    {
        _names = names
            .Concat(edges.SelectMany(static e => new[] { e.From, e.To }))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _ids = _names
            .Select(static (name, id) => (name, id))
            .ToDictionary(static x => x.name, static x => x.id, StringComparer.OrdinalIgnoreCase);

        _successors = CreateAdjacency();
        _predecessors = CreateAdjacency();
        _supplyPredecessors = CreateAdjacency();

        // fork: [c, c, …] のように同じ辺を何万本も書けるので、走査の前に重複を除く。
        foreach (var (from, to, isSupply) in edges
            .Select(e => (_ids[e.From], _ids[e.To], e.CountsAsSupply))
            .Distinct())
        {
            _successors[from].Add(to);
            _predecessors[to].Add(from);
            if (isSupply)
            {
                _supplyPredecessors[to].Add(from);
            }
        }
    }

    /// <summary>状態の数。番号は 0 からこの値の 1 つ手前まで。</summary>
    public int Count => _names.Length;

    /// <summary>状態名の番号。</summary>
    /// <param name="name">グラフに載せた状態名。</param>
    /// <returns>状態の番号。</returns>
    /// <exception cref="KeyNotFoundException">グラフに無い状態名のとき。</exception>
    public int IdOf(string name) => _ids[name];

    /// <summary>番号に対応する状態名。</summary>
    /// <param name="id">状態の番号。</param>
    /// <returns>最初に載せたときの表記の状態名。</returns>
    public string NameOf(int id) => _names[id];

    /// <summary>1 つの状態から出る辺の行き先。</summary>
    /// <param name="id">始点の状態の番号。</param>
    /// <returns>行き先の番号。辺の定義順。呼び出し側は変更しない。</returns>
    public List<int> SuccessorsOf(int id) => _successors[id];

    /// <summary>番号の集合を、状態名で引ける集合にする。</summary>
    /// <param name="members">番号の位置を立てたビット列。長さは <see cref="Count"/>。</param>
    /// <returns>状態の集合。</returns>
    public StateSet CreateSet(BitArray members) => new(_ids, members);

    /// <summary><paramref name="to"/> へ制御辺で到達できる状態の集合を求める。</summary>
    /// <param name="to">行き先の状態名。</param>
    /// <param name="supplyOnly"><see langword="true"/> なら Join 供給に数える辺（Failed 以外）だけをたどる。</param>
    /// <returns>到達できる状態の集合。<paramref name="to"/> 自身を含む。</returns>
    public StateSet StatesReaching(string to, bool supplyOnly)
    {
        var predecessors = supplyOnly ? _supplyPredecessors : _predecessors;
        var start = IdOf(to);
        var reached = new BitArray(Count);
        reached[start] = true;
        var queue = new Queue<int>([start]);
        while (queue.TryDequeue(out var current))
        {
            foreach (var previous in predecessors[current])
            {
                if (!reached[previous])
                {
                    reached[previous] = true;
                    queue.Enqueue(previous);
                }
            }
        }

        return CreateSet(reached);
    }

    private List<int>[] CreateAdjacency() =>
        Enumerable.Range(0, Count).Select(static _ => new List<int>()).ToArray();
}

/// <summary><see cref="ControlGraph"/> の状態の部分集合。</summary>
/// <remarks>枝の数だけ作るので、状態名の <see cref="HashSet{T}"/> ではなく 1 状態 1 ビットで持つ。</remarks>
/// <param name="ids">状態名から番号への対応。グラフと共有する。</param>
/// <param name="members">番号の位置を立てたビット列。</param>
internal sealed class StateSet(IReadOnlyDictionary<string, int> ids, BitArray members)
{
    /// <summary>状態名が集合に含まれるか。</summary>
    /// <param name="name">調べる状態名。</param>
    /// <returns>含まれれば <see langword="true"/>。グラフに無い状態名は <see langword="false"/>。</returns>
    public bool Contains(string name) => ids.TryGetValue(name, out var id) && members[id];

    /// <summary>番号の状態が集合に含まれるか。</summary>
    /// <param name="id">調べる状態の番号。</param>
    /// <returns>含まれれば <see langword="true"/>。</returns>
    public bool Contains(int id) => members[id];
}
