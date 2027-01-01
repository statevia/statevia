using System.Collections.Concurrent;
using System.Text.Json;
using Statevia.Core.Engine.Abstractions;
using Xunit;

namespace Statevia.Core.Engine.Tests.Engine;

/// <summary>
/// Checkpoint が State の出力をグラフのノードだけに持ち、復元で Context と State の出力の一覧へ戻せることを確かめる。
/// </summary>
/// <remarks>どこで止めても最後の結果が同じになることは <see cref="StopAndRestoreTests"/> が確かめる。</remarks>
public sealed class CheckpointStateOutputTests
{
    /// <summary>どのステップの Checkpoint でも、実行の中で終わった State は、Context に出力を書かずノードを指す。</summary>
    /// <param name="scenarioName">流す定義。</param>
    [Theory]
    [InlineData("loop")]
    [InlineData("nested")]
    [InlineData("loop-fork")]
    public async Task Checkpoint_ForStatesInSameExecution_RefersToNodesInsteadOfCopyingOutput(string scenarioName)
    {
        // Arrange
        var checkpoints = new ConcurrentQueue<ExecutionRuntimeCheckpoint>();
        using var host = new StoppableHost(
            DurabilityScenario.Get(scenarioName),
            stopWhenSaved: checkpoint =>
            {
                checkpoints.Enqueue(checkpoint);
                return false;
            });

        // Act
        await host.StartAsync();

        // Assert
        var contexts = checkpoints
            .SelectMany(checkpoint => (checkpoint.BranchScopes ?? []).Select(scope => scope.Context).Append(checkpoint.Context))
            .ToList();
        Assert.All(contexts, context => Assert.Empty(context.States));
        Assert.Contains(contexts, context => context.StateNodeIds is { Count: > 1 });
    }

    /// <summary>同じ State を何度も通った循環でも、復元の後の Action は、その State の最後の出力を読む。</summary>
    [Fact]
    public async Task Restore_AfterLoop_ActionReadsLastOutputOfRepeatedState()
    {
        // Arrange
        object? seenByDone = null;
        var scenario = DurabilityScenario.Get("loop");
        using var first = new StoppableHost(
            scenario,
            stopWhenSaved: checkpoint => checkpoint.ActiveStates.Contains("Done"));
        Assert.True(await first.StartAsync());
        var saved = first.Stored;
        var definition = scenario.Compile((context, _, body) =>
        {
            if (context.StateName == "Done")
                context.Store.TryGetOutput("Count", out seenByDone);
            return Task.FromResult(body());
        });
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        engine.Restore(saved.ExecutionId, definition, saved);

        // Act
        engine.Run(saved.ExecutionId);
        await engine.WaitForSettledAsync(saved.ExecutionId);

        // Assert
        Assert.Equal("3", CanonicalJson.Write(seenByDone));
    }

    /// <summary>State が指すノードがグラフに無い Checkpoint は、値を失ったまま進めず、恒久的な失敗として拒否する。</summary>
    [Fact]
    public async Task Restore_WhenStateRefersToMissingNode_ThrowsInvalid()
    {
        // Arrange
        var scenario = DurabilityScenario.Get("linear");
        using var host = new StoppableHost(scenario, StopKind.AfterSave, stopAt: 2);
        await host.StartAsync();
        var json = JsonSerializer.SerializeToNode(host.Stored, JsonSerializerOptions.Web)!;
        json["context"]!["stateNodeIds"]!["A"] = "missing-node";
        var broken = json.Deserialize<ExecutionRuntimeCheckpoint>(JsonSerializerOptions.Web)!;
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);

        // Act
        var act = () => engine.Restore(
            broken.ExecutionId,
            scenario.Compile((_, _, body) => Task.FromResult(body())),
            broken);

        // Assert
        Assert.Throws<CheckpointInvalidException>(act);
    }

    /// <summary>
    /// 分岐を保存してから子を作るまでの間に止まっても、復元の後の Run が、評価済みの枝の input と親の Context で展開を通知し直す。
    /// 何度復元しても通知は同じになる。
    /// </summary>
    [Fact]
    public async Task Run_AfterRestoreWithPendingFork_NotifiesSameExpansionAgain()
    {
        // Arrange
        var definition = DurabilityScenario.Get("loop-fork").Compile((_, _, body) => Task.FromResult(body()));
        var (original, checkpoint) = await RunUntilForkAsync(definition, saved: null);

        // Act
        var (second, afterSecond) = await RunUntilForkAsync(definition, checkpoint);
        var (third, _) = await RunUntilForkAsync(definition, afterSecond);

        // Assert
        Assert.Equal(["L", "R"], original.Branches.Select(branch => branch.BranchState));
        Assert.Equal(Describe(original), Describe(second));
        Assert.Equal(Describe(original), Describe(third));
        Assert.Equal(ExecutionPhase.Parked, afterSecond.Phase);
    }

    /// <summary>合流したら、復元の後に展開を通知しない記録になる。</summary>
    [Fact]
    public async Task CompletePhysicalJoin_ClearsPendingFork()
    {
        // Arrange
        var definition = DurabilityScenario.Get("fork").Compile((_, _, body) => Task.FromResult(body()));
        var (_, checkpoint) = await RunUntilForkAsync(definition, saved: null);
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        engine.SetForkExpansionHandler(_ => Task.CompletedTask);
        engine.Restore(checkpoint.ExecutionId, definition, checkpoint);

        // Act
        engine.CompletePhysicalJoin(
            checkpoint.ExecutionId,
            "Join1",
            new Dictionary<string, object?> { ["A1"] = "a", ["B1"] = "b" });

        // Assert
        Assert.Single(checkpoint.PendingForks!);
        Assert.Empty(engine.ExportCheckpoint(checkpoint.ExecutionId)!.PendingForks!);
    }

    /// <summary>Hosted の Fork の通知が来るまで流し、通知と、そのときの Checkpoint（JSON を通したもの）を返す。</summary>
    private static async Task<(ForkExpansionEvent Expansion, ExecutionRuntimeCheckpoint Checkpoint)> RunUntilForkAsync(
        CompiledWorkflowDefinition definition,
        ExecutionRuntimeCheckpoint? saved)
    {
        var notified = new TaskCompletionSource<ForkExpansionEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        engine.SetForkExpansionHandler(expansion =>
        {
            notified.TrySetResult(expansion);
            return Task.CompletedTask;
        });
        string executionId;
        if (saved is null)
        {
            executionId = engine.Start(definition);
        }
        else
        {
            executionId = saved.ExecutionId;
            engine.Restore(executionId, definition, saved);
            engine.Run(executionId);
        }

        var expansion = await notified.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var json = JsonSerializer.Serialize(engine.ExportCheckpoint(executionId), JsonSerializerOptions.Web);
        return (expansion, JsonSerializer.Deserialize<ExecutionRuntimeCheckpoint>(json, JsonSerializerOptions.Web)!);
    }

    private static string Describe(ForkExpansionEvent expansion) => CanonicalJson.Write(new
    {
        expansion.ExecutionId,
        expansion.ForkState,
        expansion.SourceNodeId,
        Branches = expansion.Branches.Select(branch => new { branch.BranchState, branch.MappedInput }).ToList(),
        expansion.WorkflowInput,
        expansion.ParentContext
    });
}
