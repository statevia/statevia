using Statevia.Core.Engine.Abstractions;
using Xunit;

namespace Statevia.Core.Engine.Tests.Engine;

/// <summary>
/// すぐ終わる Action を続けて流しても、保存と発行の順が崩れないことを確かめる。
/// </summary>
/// <remarks>Action の間に間隔を空ける待ちは入れない。待機は、着いた通知の中ですぐ再開する。</remarks>
public sealed class FastActionOrderTests
{
    private const int Rounds = 50;

    /// <summary>
    /// どの Action も、発行済みを保存した後に呼ばれる。連番は抜けも重なりも無く、終端が最後で、終端に開いたノードは残らない。
    /// 分岐の無い定義では、保存の呼び出しも連番の順に来る。
    /// </summary>
    /// <param name="scenarioName">流す定義。</param>
    [Theory]
    [InlineData("linear")]
    [InlineData("loop")]
    [InlineData("wait")]
    [InlineData("fork")]
    [InlineData("fork-waits")]
    [InlineData("nested")]
    [InlineData("loop-fork")]
    public async Task Run_FastActionsRepeatedly_KeepsSaveThenCallOrder(string scenarioName)
    {
        // Arrange
        var scenario = DurabilityScenario.Get(scenarioName);

        for (var round = 0; round < Rounds; round++)
        {
            using var host = new StoppableHost(scenario);

            // Act
            await host.StartAsync();

            // Assert
            var final = host.Stored;
            var expectedSeqs = Enumerable.Range(1, (int)final.CheckpointSeq).Select(seq => (long)seq);
            Assert.True(final.IsCompleted);
            Assert.All(final.Graph.Nodes, node => Assert.Equal(NodeState.Completed, node.State));
            Assert.All(host.Calls, call => Assert.True(call.WasSaved, $"{call.StateName} を、保存の前に呼んだ。"));
            Assert.Equal(host.Calls.Count, host.Calls.Select(call => call.NodeId).Distinct().Count());
            Assert.Equal(expectedSeqs, scenario.IsSequential ? host.SavedSeqs : host.SavedSeqs.Order());
        }
    }
}
