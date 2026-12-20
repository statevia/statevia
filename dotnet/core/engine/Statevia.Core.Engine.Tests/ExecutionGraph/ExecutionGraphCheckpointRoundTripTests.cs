using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.ExecutionGraphs;
using Statevia.Core.Engine.FSM;
using System.Text.Json;
using Xunit;

namespace Statevia.Core.Engine.Tests.ExecutionGraphs;

/// <summary>実行グラフを Checkpoint に出して戻したときに、書き出す JSON が変わらないことの検証。</summary>
/// <remarks>Host は、Engine に載っている実行は Engine のグラフを、載っていない実行は Checkpoint のグラフを画面に出す。2 つの形が違うと表示が変わる。</remarks>
public sealed class ExecutionGraphCheckpointRoundTripTests
{
    /// <summary>条件遷移の記録・出力・辺の種類を含むグラフが、Checkpoint の JSON を通しても同じ JSON になる。</summary>
    [Fact]
    public void ExportJson_AfterCheckpointRoundTrip_IsIdentical()
    {
        // Arrange
        var source = new ExecutionGraph();
        var routeId = source.AddNode("Route");
        source.CompleteNode(routeId, Fact.Completed, new Dictionary<string, object?> { ["score"] = 3, ["label"] = "高" });
        source.SetNodeConditionRouting(routeId, new ConditionRoutingDiagnostics
        {
            Fact = Fact.Completed,
            Resolution = ConditionRoutingResolutions.MatchedCase,
            MatchedCaseIndex = 1,
            CaseEvaluations =
            [
                new ConditionCaseEvaluationRecord { CaseIndex = 0, Matched = false, ReasonCode = "compare_unsupported" },
                new ConditionCaseEvaluationRecord { CaseIndex = 1, DeclarationIndex = 1, Order = 2, Matched = true }
            ],
            EvaluationErrors = ["path が解決できない"]
        });
        var nextId = source.AddNode("Next");
        source.AddEdge(routeId, nextId, EdgeType.Fork);
        var stored = JsonSerializer.Serialize(source.ExportCheckpoint());
        var restored = new ExecutionGraph();

        // Act
        restored.ImportFromCheckpoint(JsonSerializer.Deserialize<CheckpointGraphData>(stored)!);

        // Assert
        Assert.Equal(source.ExportJson(), restored.ExportJson());
    }
}
