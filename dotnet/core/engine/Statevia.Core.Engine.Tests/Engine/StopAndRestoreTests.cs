using Statevia.Core.Engine.Abstractions;
using Xunit;

namespace Statevia.Core.Engine.Tests.Engine;

/// <summary>
/// ステップのどの時点で Host が止まっても、保存した Checkpoint からの Restore と Run で、止まらなかったときと同じ結果になることを確かめる。
/// </summary>
/// <remarks>
/// <para>停止点の一覧（<see cref="StopKind"/>）。それぞれを、シナリオのすべての Action の呼び出しと、すべてのステップの連番で試す。</para>
/// <list type="number">
/// <item><description>Action を呼ぶ直前: 発行済みは保存済み。続きで 1 回呼ぶ。</description></item>
/// <item><description>Action が終わり、結果を受け取る前: 結果は失われる。続きでもう 1 回呼ぶ（少なくとも 1 回の配送）。</description></item>
/// <item><description>結果を受け取り、遷移まで反映した後、保存の前: 反映は失われる。続きでもう 1 回呼ぶ。遷移の決定の後もここに含む（排他の中では止まれない）。</description></item>
/// <item><description>保存の後、次の Action を呼ぶ前: 完了した Action は呼び直さず、次の Action から続ける。</description></item>
/// </list>
/// </remarks>
public sealed class StopAndRestoreTests
{
    /// <summary>シナリオと停止点の組み合わせ。</summary>
    public static TheoryData<string, StopKind> Cases()
    {
        var data = new TheoryData<string, StopKind>();
        foreach (var scenario in new[] { "linear", "loop", "wait", "fork", "fork-waits", "nested", "loop-fork" })
        {
            foreach (var kind in Enum.GetValues<StopKind>())
                data.Add(scenario, kind);
        }

        return data;
    }

    /// <summary>どこで止まっても最後の結果は同じになり、保存済みの完了した Action は呼び直さず、発行済みの Action は同じ入力で 1 回だけ呼び直す。</summary>
    /// <param name="scenarioName">流す定義。</param>
    /// <param name="stopKind">止める所。</param>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Restore_AfterStopAtEachPoint_ReachesSameResult(string scenarioName, StopKind stopKind)
    {
        // Arrange
        var scenario = DurabilityScenario.Get(scenarioName);
        using var uninterrupted = new StoppableHost(scenario);
        Assert.False(await uninterrupted.StartAsync());
        var expected = CanonicalJson.Describe(uninterrupted.Stored);
        var points = stopKind is StopKind.BeforeAction or StopKind.AfterAction
            ? uninterrupted.Calls.Count
            : (int)uninterrupted.Stored.CheckpointSeq;

        for (var point = 1; point <= points; point++)
        {
            // Act
            using var first = new StoppableHost(scenario, stopKind, point);
            var stopped = await first.StartAsync();
            var saved = first.Stored;
            using var second = new StoppableHost(scenario);
            await second.ContinueAsync(saved);

            // Assert
            Assert.True(stopped, $"{stopKind} の {point} 番目で止まらなかった。");
            Assert.Equal(expected, CanonicalJson.Describe(second.Stored));
            AssertOnlyUnknownActionsAreCalledAgain(saved, second);
        }
    }

    /// <summary>分岐の途中の断面から再開しても、枝の Context と Join への到着が失われず、止まらなかったときと同じ結果になる。</summary>
    /// <param name="scenarioName">流す定義。</param>
    /// <param name="moment">止める断面。</param>
    /// <param name="heldState">止めるまで実行中のままにする Action の State 名。</param>
    /// <param name="heldVisit">その State の何回目の呼び出しか。</param>
    [Theory]
    [InlineData("fork", "branch-in-flight", "B1", 1)]
    [InlineData("fork-waits", "both-waiting", null, 0)]
    [InlineData("loop-fork", "second-visit", "R", 2)]
    [InlineData("nested", "inner-in-flight", "I2", 1)]
    public async Task Restore_InTheMiddleOfFork_ReachesSameResult(
        string scenarioName,
        string moment,
        string? heldState,
        int heldVisit)
    {
        // Arrange
        var scenario = DurabilityScenario.Get(scenarioName);
        using var uninterrupted = new StoppableHost(scenario);
        await uninterrupted.StartAsync();
        using var first = new StoppableHost(
            scenario,
            stopWhenSaved: checkpoint => IsAt(checkpoint, moment),
            resumeWaits: false,
            hold: heldState is null ? null : (heldState, heldVisit));

        // Act
        var stopped = await first.StartAsync();
        var saved = first.Stored;
        using var second = new StoppableHost(scenario);
        await second.ContinueAsync(saved);

        // Assert
        Assert.True(stopped);
        Assert.True(IsAt(saved, moment));
        Assert.Equal(CanonicalJson.Describe(uninterrupted.Stored), CanonicalJson.Describe(second.Stored));
        AssertOnlyUnknownActionsAreCalledAgain(saved, second);
    }

    /// <summary>
    /// Join への到着と並行に Checkpoint を取り出しても、ステップの途中の断面は出ない。取り出したものはどれも Restore できる。
    /// </summary>
    [Fact]
    public async Task ExportCheckpoint_WhileBranchesArriveAtJoin_IsAlwaysRestorable()
    {
        // Arrange
        var scenario = DurabilityScenario.Get("nested");
        var definition = scenario.Compile((_, _, body) => Task.FromResult(body()));
        var exported = new List<ExecutionRuntimeCheckpoint>();

        // Act
        for (var round = 0; round < 50; round++)
        {
            using var host = new StoppableHost(scenario);
            var run = host.StartAsync();
            var executionId = host.Stored.ExecutionId;
            await Task.Run(() =>
            {
                var lastSeq = -1L;
                while (!run.IsCompleted)
                {
                    var checkpoint = host.Engine.ExportCheckpoint(executionId)!;
                    if (checkpoint.CheckpointSeq == lastSeq)
                        continue;
                    lastSeq = checkpoint.CheckpointSeq;
                    exported.Add(checkpoint);
                }
            });
            await run;
        }

        // Assert
        Assert.Contains(exported, checkpoint => !checkpoint.IsTerminal && ArrivedBranches(checkpoint) > 0);
        Assert.All(exported, checkpoint =>
        {
            using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
            engine.Restore(checkpoint.ExecutionId, definition, checkpoint);
        });
    }

    private static bool IsAt(ExecutionRuntimeCheckpoint checkpoint, string moment) => moment switch
    {
        // 片方の枝は Join に到着し、もう片方の Action は発行済みのまま。
        "branch-in-flight" => ArrivedBranches(checkpoint) == 1 && HasDispatched(checkpoint, "B1"),
        "both-waiting" => checkpoint.PendingWaits.Count == 2,
        "second-visit" => checkpoint.Graph.Nodes.Any(node => node is { NodeName: "Again", Occurrence: 2 })
            && ArrivedBranches(checkpoint) == 1
            && HasDispatched(checkpoint, "R"),
        // 内側の片方だけが InnerJoin に到着している。外側の枝の進み具合は問わない。
        "inner-in-flight" => checkpoint.BranchScopes?.Count(scope => scope is { JoinState: "InnerJoin", ArrivalOrder: not null }) == 1
            && HasDispatched(checkpoint, "I2"),
        _ => throw new ArgumentOutOfRangeException(nameof(moment), moment, null)
    };

    private static int ArrivedBranches(ExecutionRuntimeCheckpoint checkpoint) =>
        checkpoint.BranchScopes?.Count(scope => scope.ArrivalOrder is not null) ?? 0;

    private static bool HasDispatched(ExecutionRuntimeCheckpoint checkpoint, string state) =>
        checkpoint.Graph.Nodes.Any(node => node.State is NodeState.Dispatched && node.NodeName == state);

    private static void AssertOnlyUnknownActionsAreCalledAgain(ExecutionRuntimeCheckpoint saved, StoppableHost continued)
    {
        var calls = continued.Calls.ToLookup(call => call.NodeId);
        foreach (var node in saved.Graph.Nodes)
        {
            switch (node.State)
            {
                case NodeState.Dispatched:
                    Assert.Equal(CanonicalJson.Write(node.Input), Assert.Single(calls[node.NodeId]).Input);
                    break;
                default:
                    Assert.Empty(calls[node.NodeId]);
                    break;
            }
        }
    }
}
