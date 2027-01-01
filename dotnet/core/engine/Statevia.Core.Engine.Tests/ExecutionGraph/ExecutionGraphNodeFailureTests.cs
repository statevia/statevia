using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.ExecutionGraphs;
using Statevia.Core.Engine.FSM;
using Xunit;

namespace Statevia.Core.Engine.Tests.ExecutionGraphs;

/// <summary><see cref="ExecutionGraph"/> が Node の失敗理由を Failed のときだけ残し、JSON と checkpoint を往復させることを検証する。</summary>
public sealed class ExecutionGraphNodeFailureTests
{
    /// <summary>Failed で閉じると、渡した失敗理由が Node に残る。</summary>
    [Fact]
    public void CompleteNode_Failed_KeepsFailure()
    {
        // Arrange
        var graph = new ExecutionGraph();
        var nodeId = graph.AddNode("Charge");
        var failure = CreateFailure();

        // Act
        graph.CompleteNode(nodeId, Fact.Failed, null, failure);

        // Assert
        var node = Assert.Single(graph.GetNodesSnapshot());
        Assert.Same(failure, node.Failure);
    }

    /// <summary>Failed 以外で閉じると、失敗理由を渡しても Node に残らない。</summary>
    [Fact]
    public void CompleteNode_Completed_DropsFailure()
    {
        // Arrange
        var graph = new ExecutionGraph();
        var nodeId = graph.AddNode("Charge");

        // Act
        graph.CompleteNode(nodeId, Fact.Completed, null, CreateFailure());

        // Assert
        var node = Assert.Single(graph.GetNodesSnapshot());
        Assert.Null(node.Failure);
    }

    /// <summary>グラフ JSON は失敗理由のある Node にだけ failure を出し、コードと引数を camelCase で書く。</summary>
    [Fact]
    public void ExportJson_WritesFailureOnlyForFailedNode()
    {
        // Arrange
        var graph = new ExecutionGraph();
        var completedId = graph.AddNode("Prepare");
        var failedId = graph.AddNode("Charge");
        graph.CompleteNode(completedId, Fact.Completed, null);
        graph.CompleteNode(failedId, Fact.Failed, null, CreateFailure());

        // Act
        var json = graph.ExportJson();

        // Assert
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var nodes = document.RootElement.GetProperty("nodes");
        Assert.False(nodes[0].TryGetProperty("failure", out _));
        var failure = nodes[1].GetProperty("failure");
        Assert.Equal("action.binding.unavailable", failure.GetProperty("code").GetString());
        Assert.Equal("pageSize", failure.GetProperty("arguments").GetProperty("slot").GetString());
    }

    /// <summary>checkpoint へ出して戻すと、失敗理由のコードと引数がそのまま残る。</summary>
    [Fact]
    public void ExportAndImportCheckpoint_RoundTripsFailure()
    {
        // Arrange
        var source = new ExecutionGraph();
        var nodeId = source.AddNode("Charge");
        source.CompleteNode(nodeId, Fact.Failed, null, CreateFailure());
        var restored = new ExecutionGraph();

        // Act
        restored.ImportFromCheckpoint(source.ExportCheckpoint());

        // Assert
        var failure = Assert.Single(restored.GetNodesSnapshot()).Failure;
        Assert.NotNull(failure);
        Assert.Equal("action.binding.unavailable", failure.Code);
        Assert.Equal("pageSize", failure.Arguments["slot"]);
        Assert.Equal("order-page-size", failure.Arguments["bindingName"]);
    }

    /// <summary>失敗理由の無い過去の checkpoint を読んでも、Failed の Node の失敗理由は null のままである。</summary>
    [Fact]
    public void ImportFromCheckpoint_WithoutFailure_LeavesFailureNull()
    {
        // Arrange
        var graph = new ExecutionGraph();
        var data = new CheckpointGraphData
        {
            Nodes =
            [
                new CheckpointGraphNode
                {
                    NodeId = "aaaaaaaaaaaa",
                    NodeName = "Charge",
                    NodeType = "Task",
                    StartedAt = DateTime.UtcNow,
                    CompletedAt = DateTime.UtcNow,
                    Fact = Fact.Failed,
                    Occurrence = 1
                }
            ],
            Edges = []
        };

        // Act
        graph.ImportFromCheckpoint(data);

        // Assert
        Assert.Null(Assert.Single(graph.GetNodesSnapshot()).Failure);
    }

    private static NodeFailure CreateFailure() =>
        new(
            "action.binding.unavailable",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["slot"] = "pageSize",
                ["bindingName"] = "order-page-size",
            });
}
