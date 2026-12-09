namespace Statevia.Core.Application.Services;

/// <summary>
/// 永続化した実行グラフ JSON（<c>execution_graph_snapshots.graph_json</c>）のプロパティ名とノードの種別の値。
/// </summary>
/// <remarks>
/// <para>Application の層は実行グラフを Engine の型で読まず、JSON の要素として読む（Engine が知らないキーを落とさないため）。
/// そのときのキーの名前をここに集める。値は Engine が書き出す実行グラフ（camelCase）に合わせる。</para>
/// <para>利用者向けのノードの契約の正本は <c>docs/specifications/execution/execution-graph.md</c>。</para>
/// </remarks>
internal static class ExecutionGraphJsonProperties
{
    /// <summary>ノードの配列。</summary>
    internal const string Nodes = "nodes";

    /// <summary>ノード ID。</summary>
    internal const string NodeId = "nodeId";

    /// <summary>定義上の状態名。</summary>
    internal const string NodeName = "nodeName";

    /// <summary>ノードの種別（<see cref="WaitNodeType"/> など）。</summary>
    internal const string NodeType = "nodeType";

    /// <summary>ノードの開始時刻。</summary>
    internal const string StartedAt = "startedAt";

    /// <summary>ノードの完了時刻。未完了のノードには無いか null。</summary>
    internal const string CompletedAt = "completedAt";

    /// <summary>ノードが返した Fact（<c>Completed</c> / <c>Failed</c> など）。</summary>
    internal const string Fact = "fact";

    /// <summary>合成した親のグラフのノードが持つ状態。</summary>
    internal const string Status = "status";

    /// <summary>ノードの失敗理由（公開コードと許可引数）。</summary>
    internal const string Failure = "failure";

    /// <summary>失敗理由の公開コード。</summary>
    internal const string FailureCode = "code";

    /// <summary>失敗理由の許可引数。</summary>
    internal const string FailureArguments = "arguments";

    /// <summary>待機のノードの種別。</summary>
    internal const string WaitNodeType = "Wait";

    /// <summary>旧い待機のノードの種別。保存済みの実行グラフに残りうるので、待機として扱う。</summary>
    internal const string LegacyEventWaitNodeType = "EventWait";

    /// <summary>失敗したノードの Fact。</summary>
    internal const string FailedFact = "Failed";

    /// <summary>ノードの種別が待機かどうか（大文字と小文字を区別しない）。</summary>
    /// <param name="nodeType">ノードの種別。無ければ null。</param>
    /// <returns>待機の種別なら <see langword="true"/>。</returns>
    internal static bool IsWaitNodeType(string? nodeType) =>
        string.Equals(nodeType, WaitNodeType, StringComparison.OrdinalIgnoreCase)
        || string.Equals(nodeType, LegacyEventWaitNodeType, StringComparison.OrdinalIgnoreCase);
}
