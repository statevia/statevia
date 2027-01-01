using System.Text.Json;
using System.Text.Json.Nodes;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Engine;

namespace Statevia.Core.Engine.Tests.TestSupport;

/// <summary>値と実行の結果を、キーの順や型（辞書か JSON 要素か）によらず比べられる JSON 文字列にする。</summary>
internal static class CanonicalJson
{
    /// <summary>値を、キーを並べ替えた JSON にする。</summary>
    /// <param name="value">値。</param>
    /// <returns>JSON 文字列。</returns>
    public static string Write(object? value) => Sort(JsonSerializer.SerializeToNode(value))?.ToJsonString() ?? "null";

    /// <summary>
    /// 実行の結果を比べる文字列にする。終わり方、ノード（State 名・何回目か・Fact・入力・出力・失敗の理由）、辺、Context を含む。
    /// 実行ごとに変わるノード ID・時刻・配送回数・枝の終わる順は含めない。
    /// </summary>
    /// <param name="checkpoint">終端の Checkpoint。</param>
    /// <returns>1 項目 1 段の文字列。</returns>
    public static string Describe(ExecutionRuntimeCheckpoint checkpoint)
    {
        var labels = checkpoint.Graph.Nodes.ToDictionary(node => node.NodeId, node => $"{node.NodeName}#{node.Occurrence}");
        var nodes = checkpoint.Graph.Nodes.Select(node =>
            $"node {labels[node.NodeId]} {node.Fact} in={Write(node.Input)} out={Write(node.Output)} failure={node.Failure?.Code}");
        var edges = checkpoint.Graph.Edges.Select(edge => $"edge {labels[edge.From]} -> {labels[edge.To]} {edge.Type}");
        return string.Join('\n',
        [
            $"phase={checkpoint.Phase} completed={checkpoint.IsCompleted} cancelled={checkpoint.IsCancelled} failed={checkpoint.IsFailed}",
            .. nodes.Order(StringComparer.Ordinal),
            .. edges.Order(StringComparer.Ordinal),
            $"vars={Write(checkpoint.Context.Vars)}",
            $"states={Write(StatesOf(checkpoint))}",
            $"output={Write(checkpoint.Context.WorkflowOutput)}"
        ]);
    }

    /// <summary>ノードを指す State を出力に戻した、Context の states を返す。</summary>
    /// <param name="checkpoint">Checkpoint。</param>
    /// <returns>State 名 → <c>{ output }</c>。</returns>
    public static object? StatesOf(ExecutionRuntimeCheckpoint checkpoint) =>
        WorkflowExecutionContext
            .CreateFromCheckpoint(checkpoint.Context, checkpoint.ExecutionId, checkpoint.DefinitionName, checkpoint.Graph)
            .ExportForkParentContext()
            .States;

    private static JsonNode? Sort(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => KeyValuePair.Create(pair.Key, Sort(pair.Value)))),
        JsonArray array => new JsonArray([.. array.Select(Sort)]),
        null => null,
        _ => node.DeepClone()
    };
}
