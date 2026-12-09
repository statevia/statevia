using Statevia.Core.Application.Services;
using System.Text.Json.Nodes;

namespace Statevia.Service.Api.Tests.Services;

/// <summary>取り残された実行の実行グラフを閉じる純関数と、完了済みの待機のノードの判定。</summary>
public sealed class InterruptedExecutionGraphTests
{
    private static readonly DateTime ClosedAt = new(2026, 12, 9, 1, 2, 3, DateTimeKind.Utc);

    private const string StartNode =
        """{"nodeId":"n1","nodeName":"flow.start","nodeType":"Start","startedAt":"2026-12-09T00:00:00Z","completedAt":"2026-12-09T00:00:01Z","fact":"Completed","output":{"ok":true},"attempt":1}""";

    private const string OpenTaskNode =
        """{"nodeId":"n2","nodeName":"flow.work","nodeType":"Task","startedAt":"2026-12-09T00:00:01Z","completedAt":null,"fact":null,"input":{"duration":"40s"},"attempt":1,"workerId":"w1","futureKey":"kept"}""";

    private const string OpenSecondTaskNode =
        """{"nodeId":"n3","nodeName":"flow.other","nodeType":"Task","startedAt":"2026-12-09T00:00:01Z"}""";

    private static string Graph(params string[] nodes) => $$$"""{"nodes":[{{{string.Join(",", nodes)}}}],"extra":{"keep":1}}""";

    /// <summary>未完了のノードが 1 つなら、Failed・完了時刻・execution.interrupted で閉じる。</summary>
    [Fact]
    public void CloseOpenNodes_WhenOneNodeIsOpen_ClosesItWithInterruptedFailure()
    {
        // Arrange
        var graphJson = Graph(StartNode, OpenTaskNode);

        // Act
        var result = InterruptedExecutionGraph.CloseOpenNodes(graphJson, ClosedAt);

        // Assert
        Assert.True(result.Parsed);
        Assert.Equal([new InterruptedNode("n2", "flow.work")], result.ClosedNodes);
        var node = JsonNode.Parse(result.GraphJson!)!["nodes"]![1]!;
        Assert.Equal("Failed", node["fact"]!.GetValue<string>());
        Assert.Equal(ClosedAt, node["completedAt"]!.GetValue<DateTime>().ToUniversalTime());
        Assert.Equal(NodeFailureCodes.ExecutionInterrupted, node["failure"]!["code"]!.GetValue<string>());
        Assert.Empty(node["failure"]!["arguments"]!.AsObject());
    }

    /// <summary>閉じたノードのほかのキーと、知らないキー、ルートのほかのキーは落とさない。</summary>
    [Fact]
    public void CloseOpenNodes_WhenClosingNode_KeepsOtherAndUnknownKeys()
    {
        // Arrange
        var graphJson = Graph(OpenTaskNode);

        // Act
        var result = InterruptedExecutionGraph.CloseOpenNodes(graphJson, ClosedAt);

        // Assert
        var root = JsonNode.Parse(result.GraphJson!)!;
        var node = root["nodes"]![0]!;
        Assert.Equal("40s", node["input"]!["duration"]!.GetValue<string>());
        Assert.Equal(1, node["attempt"]!.GetValue<int>());
        Assert.Equal("w1", node["workerId"]!.GetValue<string>());
        Assert.Equal("kept", node["futureKey"]!.GetValue<string>());
        Assert.Equal(1, root["extra"]!["keep"]!.GetValue<int>());
    }

    /// <summary>未完了のノードが複数なら、すべて閉じて順に返す。</summary>
    [Fact]
    public void CloseOpenNodes_WhenSeveralNodesAreOpen_ClosesAllInOrder()
    {
        // Arrange
        var graphJson = Graph(StartNode, OpenTaskNode, OpenSecondTaskNode);

        // Act
        var result = InterruptedExecutionGraph.CloseOpenNodes(graphJson, ClosedAt);

        // Assert
        Assert.Equal(
            [new InterruptedNode("n2", "flow.work"), new InterruptedNode("n3", "flow.other")],
            result.ClosedNodes);
        var nodes = JsonNode.Parse(result.GraphJson!)!["nodes"]!.AsArray();
        Assert.All(nodes.Skip(1), node => Assert.Equal("Failed", node!["fact"]!.GetValue<string>()));
    }

    /// <summary>完了済みのノードは Fact・完了時刻・output を変えず、失敗理由も付けない。</summary>
    [Fact]
    public void CloseOpenNodes_WhenNodeIsCompleted_LeavesItUnchanged()
    {
        // Arrange
        var graphJson = Graph(StartNode, OpenTaskNode);

        // Act
        var result = InterruptedExecutionGraph.CloseOpenNodes(graphJson, ClosedAt);

        // Assert
        var before = JsonNode.Parse(StartNode)!;
        var after = JsonNode.Parse(result.GraphJson!)!["nodes"]![0]!;
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    /// <summary>未完了のノードが無ければ、入力の文字列をそのまま返す。</summary>
    [Fact]
    public void CloseOpenNodes_WhenNoNodeIsOpen_ReturnsInputUnchanged()
    {
        // Arrange
        var graphJson = Graph(StartNode);

        // Act
        var result = InterruptedExecutionGraph.CloseOpenNodes(graphJson, ClosedAt);

        // Assert
        Assert.True(result.Parsed);
        Assert.Empty(result.ClosedNodes);
        Assert.Same(graphJson, result.GraphJson);
    }

    /// <summary>実行グラフとして読めない JSON は書き換えず、読めなかったことを返す。</summary>
    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"nodes":{}}""")]
    [InlineData("")]
    public void CloseOpenNodes_WhenJsonIsUnreadable_ReturnsInputUnchanged(string graphJson)
    {
        // Arrange

        // Act
        var result = InterruptedExecutionGraph.CloseOpenNodes(graphJson, ClosedAt);

        // Assert
        Assert.False(result.Parsed);
        Assert.Empty(result.ClosedNodes);
        Assert.Same(graphJson, result.GraphJson);
    }

    /// <summary>書き換えた実行グラフは、GET …/graph の変換で失敗理由として読める。</summary>
    [Fact]
    public void CloseOpenNodes_WhenMappedForGraphView_ExposesInterruptedFailure()
    {
        // Arrange
        var result = InterruptedExecutionGraph.CloseOpenNodes(Graph(StartNode, OpenTaskNode), ClosedAt);

        // Act
        var node = ExecutionViewMapper.MapNodes(result.GraphJson!).Single(view => view.NodeId == "n2");

        // Assert
        Assert.Equal(NodeFailureCodes.ExecutionInterrupted, node.Failure!.Code);
        Assert.Empty(node.Failure.Arguments);
    }

    /// <summary>完了済みの待機のノード（現行の Wait と旧い EventWait）があれば true。</summary>
    [Theory]
    [InlineData("Wait")]
    [InlineData("wait")]
    [InlineData("EventWait")]
    public void HasCompletedWaitNode_WhenWaitNodeIsCompleted_ReturnsTrue(string nodeType)
    {
        // Arrange
        var waitNode = $$"""{"nodeId":"w","nodeType":"{{nodeType}}","startedAt":"2026-12-09T00:00:00Z","completedAt":"2026-12-09T00:00:05Z"}""";

        // Act
        var hasCompletedWait = InterruptedExecutionGraph.HasCompletedWaitNode(Graph(StartNode, waitNode, OpenTaskNode));

        // Assert
        Assert.True(hasCompletedWait);
    }

    /// <summary>待機のノードが未完了か、待機のノードが無いか、読めない JSON なら false。</summary>
    [Theory]
    [InlineData("""{"nodes":[{"nodeId":"w","nodeType":"Wait","startedAt":"2026-12-09T00:00:00Z","completedAt":null}]}""")]
    [InlineData("""{"nodes":[{"nodeId":"t","nodeType":"Task","startedAt":"2026-12-09T00:00:00Z","completedAt":"2026-12-09T00:00:05Z"}]}""")]
    [InlineData("not json")]
    [InlineData(null)]
    public void HasCompletedWaitNode_WhenNoCompletedWaitNode_ReturnsFalse(string? graphJson)
    {
        // Arrange

        // Act
        var hasCompletedWait = InterruptedExecutionGraph.HasCompletedWaitNode(graphJson);

        // Assert
        Assert.False(hasCompletedWait);
    }
}
