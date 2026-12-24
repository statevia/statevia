using System.Text.Json.Serialization;

namespace Statevia.Core.Engine.Abstractions;

/// <summary>
/// ノードの状態。発行済み・待機・完了の 3 つだけを持つ（Checkpoint の読み取りでも同じ分類で見る）。
/// </summary>
/// <remarks>
/// <para>保存がステップの境目でだけ起きるので、「実行中」「遷移の途中」のような中間の状態は持たない。</para>
/// <para>並列枠の空きを待っている Action も、発行済みに含む。</para>
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<NodeState>))]
public enum NodeState
{
    /// <summary>Action を呼ぶと決めた。Fact はまだ無い。止まれば結果不明になる。</summary>
    Dispatched,

    /// <summary>再開の条件（イベント名・購読）を待っている。並列枠を使わない。</summary>
    Waiting,

    /// <summary>Fact と遷移の両方を反映した。</summary>
    Completed
}
