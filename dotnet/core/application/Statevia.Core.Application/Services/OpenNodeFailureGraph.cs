using System.Text.Json;
using System.Text.Json.Nodes;

namespace Statevia.Core.Application.Services;

/// <summary>
/// 続けられない実行を終えるときに、実行グラフ JSON の途中だったノードを失敗理由つきで閉じる純関数。
/// </summary>
/// <remarks>
/// <para><see cref="ExecutionLifecycleCommandService.EndUnrecoverableAsync"/> から使う。復元できない実行は Engine に載せられないので、実行グラフを直接書き換える。</para>
/// <para>実行グラフは Engine の型で読まず JSON のノードとして扱い、知らないキーを落とさない。読めない JSON は書き換えない。</para>
/// </remarks>
internal static class OpenNodeFailureGraph
{
    /// <summary>
    /// 開始していて完了していないノードを、Fact <c>Failed</c>・完了時刻・失敗理由で閉じる。
    /// </summary>
    /// <remarks>
    /// <para>完了済みのノードと、各ノードのほかのキー（<c>input</c>・<c>output</c>・<c>occurrence</c> など）は変えない。待機のノードも開いていれば閉じる。</para>
    /// <para>開いているノードが無いときと、JSON が読めないときは、入力の文字列をそのまま返す。</para>
    /// </remarks>
    /// <param name="graphJson">実行グラフ JSON。</param>
    /// <param name="failureCode">閉じたノードに残す失敗理由。</param>
    /// <param name="completedAtUtc">閉じたノードに書く完了時刻（UTC）。</param>
    /// <returns>書き換えた（または元の）JSON と、閉じたノードの数。</returns>
    internal static OpenNodeFailureGraphResult CloseOpenNodes(string graphJson, string failureCode, DateTime completedAtUtc)
    {
        if (!TryParseNodes(graphJson, out var root, out var nodes))
            return new OpenNodeFailureGraphResult(graphJson, ClosedNodeCount: 0);

        var openNodes = nodes
            .OfType<JsonObject>()
            .Where(node => HasValue(node, ExecutionGraphJsonProperties.StartedAt)
                && !HasValue(node, ExecutionGraphJsonProperties.CompletedAt))
            .ToList();
        if (openNodes.Count == 0)
            return new OpenNodeFailureGraphResult(graphJson, ClosedNodeCount: 0);

        var completedAt = DateTime.SpecifyKind(completedAtUtc, DateTimeKind.Utc);
        openNodes.ForEach(node =>
        {
            node[ExecutionGraphJsonProperties.Fact] = ExecutionGraphJsonProperties.FailedFact;
            node[ExecutionGraphJsonProperties.CompletedAt] = completedAt;
            node[ExecutionGraphJsonProperties.Failure] = new JsonObject
            {
                [ExecutionGraphJsonProperties.FailureCode] = failureCode,
                [ExecutionGraphJsonProperties.FailureArguments] = new JsonObject(),
            };
        });
        return new OpenNodeFailureGraphResult(root.ToJsonString(), openNodes.Count);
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
}

/// <summary>
/// <see cref="OpenNodeFailureGraph.CloseOpenNodes"/> の結果。
/// </summary>
/// <param name="GraphJson">書き換えた実行グラフ JSON。閉じたノードが無いときと読めないときは入力のまま。</param>
/// <param name="ClosedNodeCount">閉じたノードの数。</param>
internal readonly record struct OpenNodeFailureGraphResult(string GraphJson, int ClosedNodeCount);
