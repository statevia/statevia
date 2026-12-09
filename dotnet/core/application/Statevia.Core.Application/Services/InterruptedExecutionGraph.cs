using System.Text.Json;
using System.Text.Json.Nodes;

namespace Statevia.Core.Application.Services;

/// <summary>
/// 取り残された実行（プロセスの停止で途中になった実行）を見分け、実行グラフ JSON の途中だったノードを失敗理由つきで閉じる純関数。
/// </summary>
/// <remarks>
/// <para>開始の work item を取り直したときの判定（<see cref="ExecutionLifecycleCommandService"/>）から使う。
/// 最初の待機に達する前の実行は runtime checkpoint を持たないので、Engine に載せずに実行グラフを直接書き換える。</para>
/// <para>実行グラフは Engine の型で読まず JSON のノードとして扱い、知らないキーを落とさない。読めない JSON は書き換えない。</para>
/// <para>失敗理由は <see cref="NodeFailureCodes.ExecutionInterrupted"/>（引数なし）。</para>
/// </remarks>
internal static class InterruptedExecutionGraph
{
    /// <summary>
    /// 実行グラフに完了済みの待機のノードがあるか。待機から再開した後の実行を、最初の待機より前の実行と見分けるのに使う。
    /// </summary>
    /// <remarks>
    /// HTTP のノード再開は、待機のノードを完了にした実行グラフと runtime checkpoint の削除を同じトランザクションで書く。
    /// したがって checkpoint が無くても、完了済みの待機のノードがあれば待機を通った実行で、Service API が動かしている途中かもしれない。
    /// 読めない JSON は <see langword="false"/>。
    /// </remarks>
    /// <param name="graphJson">永続化した実行グラフ JSON。</param>
    /// <returns>完了済みの待機のノードが 1 つ以上あれば <see langword="true"/>。</returns>
    internal static bool HasCompletedWaitNode(string? graphJson)
    {
        if (!TryParseNodes(graphJson, out _, out var nodes))
            return false;

        return nodes.OfType<JsonObject>().Any(node =>
            ExecutionGraphJsonProperties.IsWaitNodeType(ReadString(node, ExecutionGraphJsonProperties.NodeType))
            && HasValue(node, ExecutionGraphJsonProperties.CompletedAt));
    }

    /// <summary>
    /// 開始していて完了していないノードを、Fact <c>Failed</c>・完了時刻・失敗理由 <c>execution.interrupted</c> で閉じる。
    /// </summary>
    /// <remarks>
    /// <para>完了済みのノードと、各ノードのほかのキー（<c>input</c>・<c>output</c>・<c>attempt</c> など）は変えない。待機のノードも開いていれば閉じる。</para>
    /// <para>開いているノードが無いときと、JSON が読めないときは、入力の文字列をそのまま返す。</para>
    /// </remarks>
    /// <param name="graphJson">永続化した実行グラフ JSON。</param>
    /// <param name="completedAtUtc">閉じたノードに書く完了時刻（UTC）。</param>
    /// <returns>書き換えた（または元の）JSON、閉じたノード、JSON を読めたか。</returns>
    internal static InterruptedExecutionGraphResult CloseOpenNodes(string? graphJson, DateTime completedAtUtc)
    {
        if (!TryParseNodes(graphJson, out var root, out var nodes))
            return new InterruptedExecutionGraphResult(graphJson, [], Parsed: false);

        var closed = nodes
            .OfType<JsonObject>()
            .Where(node => HasValue(node, ExecutionGraphJsonProperties.StartedAt)
                && !HasValue(node, ExecutionGraphJsonProperties.CompletedAt))
            .ToList();
        if (closed.Count == 0)
            return new InterruptedExecutionGraphResult(graphJson, [], Parsed: true);

        var completedAt = DateTime.SpecifyKind(completedAtUtc, DateTimeKind.Utc);
        closed.ForEach(node =>
        {
            node[ExecutionGraphJsonProperties.Fact] = ExecutionGraphJsonProperties.FailedFact;
            node[ExecutionGraphJsonProperties.CompletedAt] = completedAt;
            node[ExecutionGraphJsonProperties.Failure] = new JsonObject
            {
                [ExecutionGraphJsonProperties.FailureCode] = NodeFailureCodes.ExecutionInterrupted,
                [ExecutionGraphJsonProperties.FailureArguments] = new JsonObject(),
            };
        });

        var closedNodes = closed
            .Select(node => new InterruptedNode(
                ReadString(node, ExecutionGraphJsonProperties.NodeId) ?? string.Empty,
                ReadString(node, ExecutionGraphJsonProperties.NodeName)))
            .ToList();
        return new InterruptedExecutionGraphResult(root.ToJsonString(), closedNodes, Parsed: true);
    }

    /// <summary>ルートがオブジェクトで、<c>nodes</c> が配列の実行グラフだけを読む。</summary>
    private static bool TryParseNodes(string? graphJson, out JsonObject root, out JsonArray nodes)
    {
        root = null!;
        nodes = null!;
        if (string.IsNullOrWhiteSpace(graphJson))
            return false;

        try
        {
            if (JsonNode.Parse(graphJson) is not JsonObject parsedRoot
                || parsedRoot[ExecutionGraphJsonProperties.Nodes] is not JsonArray parsedNodes)
            {
                return false;
            }

            root = parsedRoot;
            nodes = parsedNodes;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>キーがあり、値が null でないか。</summary>
    private static bool HasValue(JsonObject node, string propertyName) =>
        node[propertyName] is { } value && value.GetValueKind() != JsonValueKind.Null;

    /// <summary>文字列の値を読む。文字列でなければ null。</summary>
    private static string? ReadString(JsonObject node, string propertyName) =>
        node[propertyName] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

/// <summary>
/// <see cref="InterruptedExecutionGraph.CloseOpenNodes"/> の結果。
/// </summary>
/// <param name="GraphJson">書き換えた実行グラフ JSON。閉じたノードが無いときと読めないときは入力のまま。</param>
/// <param name="ClosedNodes">閉じたノード。ログに使う。</param>
/// <param name="Parsed">JSON を実行グラフとして読めたか。</param>
internal sealed record InterruptedExecutionGraphResult(
    string? GraphJson,
    IReadOnlyList<InterruptedNode> ClosedNodes,
    bool Parsed);

/// <summary>中断で閉じたノード。</summary>
/// <param name="NodeId">ノード ID。</param>
/// <param name="NodeName">定義上の状態名。無ければ null。</param>
internal readonly record struct InterruptedNode(string NodeId, string? NodeName);
