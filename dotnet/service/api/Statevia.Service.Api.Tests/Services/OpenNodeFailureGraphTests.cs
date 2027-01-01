using Statevia.Core.Application.Services;
using System.Text.Json.Nodes;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>続けられない実行の、途中だったノードを失敗理由つきで閉じる純関数。</summary>
public sealed class OpenNodeFailureGraphTests
{
    private static readonly DateTime ClosedAt = new(2026, 12, 9, 1, 2, 3, DateTimeKind.Utc);

    private const string StartNode =
        """{"nodeId":"n1","nodeName":"flow.start","nodeType":"Start","startedAt":"2026-12-09T00:00:00Z","completedAt":"2026-12-09T00:00:01Z","fact":"Completed","output":{"ok":true},"occurrence":1}""";

    private const string OpenTaskNode =
        """{"nodeId":"n2","nodeName":"flow.work","nodeType":"Task","startedAt":"2026-12-09T00:00:01Z","completedAt":null,"fact":null,"input":{"duration":"40s"},"occurrence":1,"workerId":"w1","futureKey":"kept"}""";

    private const string OpenSecondTaskNode =
        """{"nodeId":"n3","nodeName":"flow.other","nodeType":"Task","startedAt":"2026-12-09T00:00:01Z"}""";

    private static string Graph(params string[] nodes) => $$$"""{"nodes":[{{{string.Join(",", nodes)}}}],"extra":{"keep":1}}""";

    /// <summary>未完了のノードが 1 つなら、Failed・完了時刻・指定した失敗理由 で閉じる。</summary>
    [Fact]
    public void CloseOpenNodes_WhenOneNodeIsOpen_ClosesItWithGivenFailure()
    {
        // Arrange
        var graphJson = Graph(StartNode, OpenTaskNode);

        // Act
        var result = OpenNodeFailureGraph.CloseOpenNodes(graphJson, NodeFailureCodes.ExecutionRestoreFailed, ClosedAt);

        // Assert
        Assert.Equal(1, result.ClosedNodeCount);
        var node = JsonNode.Parse(result.GraphJson)!["nodes"]![1]!;
        Assert.Equal("Failed", node["fact"]!.GetValue<string>());
        Assert.Equal(ClosedAt, node["completedAt"]!.GetValue<DateTime>().ToUniversalTime());
        Assert.Equal(NodeFailureCodes.ExecutionRestoreFailed, node["failure"]!["code"]!.GetValue<string>());
        Assert.Empty(node["failure"]!["arguments"]!.AsObject());
    }

    /// <summary>閉じたノードのほかのキーと、知らないキー、ルートのほかのキーは落とさない。</summary>
    [Fact]
    public void CloseOpenNodes_WhenClosingNode_KeepsOtherAndUnknownKeys()
    {
        // Arrange
        var graphJson = Graph(OpenTaskNode);

        // Act
        var result = OpenNodeFailureGraph.CloseOpenNodes(graphJson, NodeFailureCodes.ExecutionRestoreFailed, ClosedAt);

        // Assert
        var root = JsonNode.Parse(result.GraphJson)!;
        var node = root["nodes"]![0]!;
        Assert.Equal("40s", node["input"]!["duration"]!.GetValue<string>());
        Assert.Equal(1, node["occurrence"]!.GetValue<int>());
        Assert.Equal("w1", node["workerId"]!.GetValue<string>());
        Assert.Equal("kept", node["futureKey"]!.GetValue<string>());
        Assert.Equal(1, root["extra"]!["keep"]!.GetValue<int>());
    }

    /// <summary>未完了のノードが複数なら、すべて閉じる。</summary>
    [Fact]
    public void CloseOpenNodes_WhenSeveralNodesAreOpen_ClosesAll()
    {
        // Arrange
        var graphJson = Graph(StartNode, OpenTaskNode, OpenSecondTaskNode);

        // Act
        var result = OpenNodeFailureGraph.CloseOpenNodes(graphJson, NodeFailureCodes.ExecutionRestoreFailed, ClosedAt);

        // Assert
        Assert.Equal(2, result.ClosedNodeCount);
        var nodes = JsonNode.Parse(result.GraphJson)!["nodes"]!.AsArray();
        Assert.All(nodes.Skip(1), node => Assert.Equal("Failed", node!["fact"]!.GetValue<string>()));
    }

    /// <summary>完了済みのノードは Fact・完了時刻・output を変えず、失敗理由も付けない。</summary>
    [Fact]
    public void CloseOpenNodes_WhenNodeIsCompleted_LeavesItUnchanged()
    {
        // Arrange
        var graphJson = Graph(StartNode, OpenTaskNode);

        // Act
        var result = OpenNodeFailureGraph.CloseOpenNodes(graphJson, NodeFailureCodes.ExecutionRestoreFailed, ClosedAt);

        // Assert
        var before = JsonNode.Parse(StartNode)!;
        var after = JsonNode.Parse(result.GraphJson)!["nodes"]![0]!;
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    /// <summary>未完了のノードが無ければ、入力の文字列をそのまま返す。</summary>
    [Fact]
    public void CloseOpenNodes_WhenNoNodeIsOpen_ReturnsInputUnchanged()
    {
        // Arrange
        var graphJson = Graph(StartNode);

        // Act
        var result = OpenNodeFailureGraph.CloseOpenNodes(graphJson, NodeFailureCodes.ExecutionRestoreFailed, ClosedAt);

        // Assert
        Assert.Equal(0, result.ClosedNodeCount);
        Assert.Same(graphJson, result.GraphJson);
    }

    /// <summary>実行グラフとして読めない JSON は書き換えない。</summary>
    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"nodes":{}}""")]
    [InlineData("")]
    public void CloseOpenNodes_WhenJsonIsUnreadable_ReturnsInputUnchanged(string graphJson)
    {
        // Arrange

        // Act
        var result = OpenNodeFailureGraph.CloseOpenNodes(graphJson, NodeFailureCodes.ExecutionRestoreFailed, ClosedAt);

        // Assert
        Assert.Equal(0, result.ClosedNodeCount);
        Assert.Same(graphJson, result.GraphJson);
    }

    /// <summary>書き換えた実行グラフは、GET …/graph の変換で失敗理由として読める。</summary>
    [Fact]
    public void CloseOpenNodes_WhenMappedForGraphView_ExposesGivenFailure()
    {
        // Arrange
        var result = OpenNodeFailureGraph.CloseOpenNodes(Graph(StartNode, OpenTaskNode), NodeFailureCodes.ExecutionRestoreFailed, ClosedAt);

        // Act
        var node = ExecutionViewMapper.MapNodes(result.GraphJson).Single(view => view.NodeId == "n2");

        // Assert
        Assert.Equal(NodeFailureCodes.ExecutionRestoreFailed, node.Failure!.Code);
        Assert.Empty(node.Failure.Arguments);
    }
}
