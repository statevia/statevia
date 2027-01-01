using System.Text.Json;
using System.Text.Json.Nodes;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Engine;
using Statevia.Core.Engine.Execution;
using Xunit;

namespace Statevia.Core.Engine.Tests.Engine;

/// <summary>
/// Checkpoint の書き出しと、Restore の入口の検証（<see cref="CheckpointFactory"/>）を確かめる。
/// </summary>
public sealed class CheckpointFactoryTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Wait に到着した実行の Checkpoint は、版 4・GraphHash・連番・休止のフェーズを持つ。</summary>
    [Fact]
    public async Task ExportCheckpoint_AtWait_ReturnsCurrentVersionWithHashSeqAndParkedPhase()
    {
        // Arrange
        var definition = CreateSingleWaitDefinition();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        var executionId = engine.Start(definition);
        var checkpoint = await WaitForWaitingCheckpointAsync(engine, executionId);

        // Assert
        Assert.Equal(4, checkpoint.SchemaVersion);
        Assert.Equal(GraphHasher.Compute(definition), checkpoint.GraphHash);
        Assert.True(checkpoint.CheckpointSeq > 0);
        Assert.Equal(ExecutionPhase.Parked, checkpoint.Phase);
        var waitNode = Assert.Single(checkpoint.Graph.Nodes);
        Assert.Equal(NodeState.Waiting, waitNode.State);
        Assert.Equal(0, waitNode.DeliveryCount);
    }

    /// <summary>Action を呼ぶノードは、完了したあとも配送回数 1 を保ち、完了の状態で書き出される。</summary>
    [Fact]
    public async Task ExportCheckpoint_AfterActionCompleted_KeepsDeliveryCountOfCompletedNode()
    {
        // Arrange
        var definition = CreateSingleWaitDefinition();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        var executionId = engine.Start(definition);
        var waiting = await WaitForWaitingCheckpointAsync(engine, executionId);
        engine.ResumeWaitNode(executionId, waiting.Graph.Nodes[0].NodeId, "approve");

        // Act
        await WaitUntilAsync(() => engine.GetSnapshot(executionId)?.IsCompleted == true);
        var finished = engine.ExportCheckpoint(executionId)!;

        // Assert
        var approved = Assert.Single(finished.Graph.Nodes, node => node.NodeName == "Approved");
        Assert.Equal(NodeState.Completed, approved.State);
        Assert.Equal(1, approved.DeliveryCount);
        Assert.Equal(ExecutionPhase.Terminal, finished.Phase);
    }

    /// <summary>状態が変わっていなければ、Checkpoint を 2 回作っても同じ内容になる。</summary>
    [Fact]
    public async Task ExportCheckpoint_TwiceWithoutChange_ReturnsSameJson()
    {
        // Arrange
        var definition = CreateSingleWaitDefinition();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        var executionId = engine.Start(definition);
        await WaitForWaitingCheckpointAsync(engine, executionId);

        // Act
        var first = JsonSerializer.Serialize(engine.ExportCheckpoint(executionId), JsonOptions);
        var second = JsonSerializer.Serialize(engine.ExportCheckpoint(executionId), JsonOptions);

        // Assert
        Assert.Equal(first, second);
    }

    /// <summary>連番は、ノードの完了や待機への到着のあとで増え、戻らない。</summary>
    [Fact]
    public async Task ExportCheckpoint_AfterMoreProgress_IncreasesCheckpointSeq()
    {
        // Arrange
        var definition = CreateSingleWaitDefinition();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        var executionId = engine.Start(definition);
        var waiting = await WaitForWaitingCheckpointAsync(engine, executionId);

        // Act
        engine.ResumeWaitNode(executionId, waiting.Graph.Nodes[0].NodeId, "approve");
        await WaitUntilAsync(() => engine.GetSnapshot(executionId)?.IsCompleted == true);
        var finished = engine.ExportCheckpoint(executionId)!;

        // Assert
        Assert.True(finished.CheckpointSeq > waiting.CheckpointSeq);
    }

    /// <summary>Restore した Checkpoint の連番は、復元後も続きから数える。</summary>
    [Fact]
    public async Task Restore_ValidCheckpoint_ContinuesCheckpointSeq()
    {
        // Arrange
        var definition = CreateSingleWaitDefinition();
        using var first = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        var executionId = first.Start(definition);
        var waiting = await WaitForWaitingCheckpointAsync(first, executionId);
        first.Unload(executionId);

        // Act
        using var second = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        second.Restore(waiting.ExecutionId, definition, waiting);
        second.Run(waiting.ExecutionId);
        var restored = second.ExportCheckpoint(executionId)!;

        // Assert
        Assert.Equal(waiting.CheckpointSeq, restored.CheckpointSeq);
    }

    /// <summary>古い版の Checkpoint は、専用の経路を作らず、恒久的な失敗として拒否する。</summary>
    [Fact]
    public async Task Restore_OlderSchemaVersion_ThrowsInvalidCheckpoint()
    {
        // Arrange
        var definition = CreateSingleWaitDefinition();
        var checkpoint = await CreateWaitingCheckpointAsync(definition, node => node["schemaVersion"] = ExecutionRuntimeCheckpoint.CurrentSchemaVersion - 1);
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);

        // Act
        var act = () => engine.Restore(checkpoint.ExecutionId, definition, checkpoint);

        // Assert
        Assert.Throws<CheckpointInvalidException>(act);
    }

    /// <summary>形式の版がこの Engine より新しいときは、恒久的な失敗と区別できる例外で拒否する。</summary>
    [Fact]
    public async Task Restore_NewerSchemaVersion_ThrowsVersionNewerDistinctFromInvalid()
    {
        // Arrange
        var definition = CreateSingleWaitDefinition();
        var checkpoint = await CreateWaitingCheckpointAsync(definition, node => node["schemaVersion"] = ExecutionRuntimeCheckpoint.CurrentSchemaVersion + 1);
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);

        // Act
        var act = () => engine.Restore(checkpoint.ExecutionId, definition, checkpoint);

        // Assert
        var exception = Assert.Throws<CheckpointVersionNewerException>(act);
        Assert.False(typeof(CheckpointInvalidException).IsInstanceOfType(exception));
    }

    /// <summary>GraphHash が、渡された定義をコンパイルした結果と違うときは、恒久的な失敗として拒否する。</summary>
    [Fact]
    public async Task Restore_GraphHashMismatch_ThrowsInvalidCheckpoint()
    {
        // Arrange
        var definition = CreateSingleWaitDefinition();
        var checkpoint = await CreateWaitingCheckpointAsync(definition, node => node["graphHash"] = new string('0', 64));
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);

        // Act
        var act = () => engine.Restore(checkpoint.ExecutionId, definition, checkpoint);

        // Assert
        var exception = Assert.Throws<CheckpointInvalidException>(act);
        Assert.Contains("Graph hash mismatch", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>GraphHash が空（未設定）の Checkpoint は拒否する。</summary>
    [Fact]
    public async Task Restore_EmptyGraphHash_ThrowsInvalidCheckpoint()
    {
        // Arrange
        var definition = CreateSingleWaitDefinition();
        var checkpoint = await CreateWaitingCheckpointAsync(definition, node => node["graphHash"] = string.Empty);
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);

        // Act
        var act = () => engine.Restore(checkpoint.ExecutionId, definition, checkpoint);

        // Assert
        Assert.Throws<CheckpointInvalidException>(act);
    }

    /// <summary>復元しようとしている実行と違う実行の Checkpoint は、取り違えとして拒否し、何も載せない。</summary>
    [Fact]
    public async Task Restore_ExecutionIdMismatch_ThrowsInvalidCheckpoint()
    {
        // Arrange
        var definition = CreateSingleWaitDefinition();
        var checkpoint = await CreateWaitingCheckpointAsync(definition, _ => { });
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);

        // Act
        var act = () => engine.Restore("another-execution", definition, checkpoint);

        // Assert
        var exception = Assert.Throws<CheckpointInvalidException>(act);
        Assert.Contains("Execution id mismatch", exception.Message, StringComparison.Ordinal);
        Assert.Null(engine.GetSnapshot("another-execution"));
        Assert.Null(engine.GetSnapshot(checkpoint.ExecutionId));
    }

    /// <summary>別の定義を渡して Restore すると、定義の名前の不一致として拒否する。</summary>
    [Fact]
    public async Task Restore_DefinitionNameMismatch_ThrowsInvalidCheckpoint()
    {
        // Arrange
        var definition = CreateSingleWaitDefinition();
        var checkpoint = await CreateWaitingCheckpointAsync(definition, node => node["definitionName"] = "Other");
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);

        // Act
        var act = () => engine.Restore(checkpoint.ExecutionId, definition, checkpoint);

        // Assert
        Assert.Throws<CheckpointInvalidException>(act);
    }

    /// <summary>連番が負の Checkpoint は不変条件の違反として拒否する。</summary>
    [Fact]
    public async Task ValidateInvariants_NegativeCheckpointSeq_Throws()
    {
        // Arrange
        var checkpoint = await CreateWaitingCheckpointAsync(CreateSingleWaitDefinition(), node => node["checkpointSeq"] = -1);

        // Act
        var act = () => CheckpointFactory.ValidateInvariants(checkpoint, requireClosedSteps: true);

        // Assert
        Assert.Throws<CheckpointInvalidException>(act);
    }

    /// <summary>受け付け済み（Created）のフェーズなのにノードがある Checkpoint は拒否する。</summary>
    [Fact]
    public async Task ValidateInvariants_CreatedPhaseWithNodes_Throws()
    {
        // Arrange
        var checkpoint = await CreateWaitingCheckpointAsync(CreateSingleWaitDefinition(), node => node["phase"] = "Created");

        // Act
        var act = () => CheckpointFactory.ValidateInvariants(checkpoint, requireClosedSteps: true);

        // Assert
        Assert.Throws<CheckpointInvalidException>(act);
    }

    /// <summary>完了したノードが Fact を持たない Checkpoint は拒否する。</summary>
    [Fact]
    public async Task ValidateInvariants_CompletedNodeWithoutFact_Throws()
    {
        // Arrange
        var checkpoint = await CreateWaitingCheckpointAsync(
            CreateSingleWaitDefinition(),
            node =>
            {
                var graphNode = node["graph"]!["nodes"]![0]!;
                graphNode["completedAt"] = DateTime.UtcNow;
                graphNode["fact"] = null;
            });

        // Act
        var act = () => CheckpointFactory.ValidateInvariants(checkpoint, requireClosedSteps: false);

        // Assert
        Assert.Throws<CheckpointInvalidException>(act);
    }

    /// <summary>ノード ID が重複する Checkpoint は拒否する。</summary>
    [Fact]
    public async Task ValidateInvariants_DuplicateNodeIds_Throws()
    {
        // Arrange
        var checkpoint = await CreateWaitingCheckpointAsync(
            CreateSingleWaitDefinition(),
            node =>
            {
                var nodes = node["graph"]!["nodes"]!.AsArray();
                nodes.Add(nodes[0]!.DeepClone());
            });

        // Act
        var act = () => CheckpointFactory.ValidateInvariants(checkpoint, requireClosedSteps: false);

        // Assert
        Assert.Throws<CheckpointInvalidException>(act);
    }

    /// <summary>存在しない親の枝の範囲を指す Checkpoint は拒否する。</summary>
    [Fact]
    public async Task ValidateInvariants_BranchScopeWithMissingParent_Throws()
    {
        // Arrange
        var checkpoint = await CreateWaitingCheckpointAsync(
            CreateSingleWaitDefinition(),
            node => node["branchScopes"] = JsonNode.Parse(
                """[{"id":"s1","forkNodeId":"f","branchHead":"A","joinState":"J","parentScopeId":"missing","context":{"states":{}},"arrivalOrder":0}]"""));

        // Act
        var act = () => CheckpointFactory.ValidateInvariants(checkpoint, requireClosedSteps: false);

        // Assert
        Assert.Throws<CheckpointInvalidException>(act);
    }

    /// <summary>ステップの境目だけを許すとき、出辺の無い完了ノードを持つ断面（遷移の前）は拒否し、許さないときは通す。</summary>
    [Fact]
    public async Task ValidateInvariants_CompletedNodeWithoutOutgoingEdge_RejectedOnlyWhenStepsMustBeClosed()
    {
        // Arrange: 2 つ目のステップ（StepA 完了、StepB 発行済み）の断面から、出辺を取り除いて遷移の前の形にする。
        var definition = CreateTwoStepDefinition();
        var sink = new RecordingSink();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        engine.SetCheckpointSink(sink);
        engine.Start(definition);
        await WaitUntilAsync(() => sink.Checkpoints.Count >= 2);
        var node = JsonSerializer.SerializeToNode(sink.Checkpoints[1], JsonOptions)!;
        node["graph"]!["edges"] = new JsonArray();
        var beforeTransition = node.Deserialize<ExecutionRuntimeCheckpoint>(JsonOptions)!;

        // Act
        var lenient = () => CheckpointFactory.ValidateInvariants(beforeTransition, requireClosedSteps: false);
        var strict = () => CheckpointFactory.ValidateInvariants(beforeTransition, requireClosedSteps: true);

        // Assert
        lenient();
        Assert.Throws<CheckpointInvalidException>(strict);
    }

    /// <summary>入れ子の Fork で、内側の枝だけが残る外側の枝は不変条件を満たす。</summary>
    [Fact]
    public async Task ValidateInvariants_OuterBranchWithOnlyInnerBranches_Passes()
    {
        // Arrange: 待機のノードが内側の枝に属し、外側の枝にはノードが無い形にする。
        var checkpoint = await CreateWaitingCheckpointAsync(
            CreateSingleWaitDefinition(),
            node =>
            {
                var nodeId = node["graph"]!["nodes"]![0]!["nodeId"]!.GetValue<string>();
                node["branchScopes"] = JsonNode.Parse(
                    """
                    [{"id":"outer","forkNodeId":"f0","branchHead":"A","joinState":"J0","context":{"states":{}}},
                     {"id":"inner","forkNodeId":"f1","branchHead":"A1","joinState":"J1","parentScopeId":"outer","context":{"states":{}}}]
                    """);
                node["nodeBranchScopeIds"] = new JsonObject { [nodeId] = "inner" };
            });

        // Act
        var act = () => CheckpointFactory.ValidateInvariants(checkpoint, requireClosedSteps: true);

        // Assert
        act();
    }

    private static async Task<ExecutionRuntimeCheckpoint> WaitForWaitingCheckpointAsync(
        Statevia.Core.Engine.Engine.ExecutionEngine engine,
        string executionId)
    {
        await WaitUntilAsync(() => engine.ExportCheckpoint(executionId)?.PendingWaits.Count == 1);
        return engine.ExportCheckpoint(executionId)!;
    }

    /// <summary>待機に着いた断面を JSON に直し、<paramref name="edit"/> で書き換えてから読み直した Checkpoint を返す。</summary>
    private static async Task<ExecutionRuntimeCheckpoint> CreateWaitingCheckpointAsync(
        CompiledWorkflowDefinition definition,
        Action<JsonNode> edit)
    {
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 2);
        var executionId = engine.Start(definition);
        var checkpoint = await WaitForWaitingCheckpointAsync(engine, executionId);
        var node = JsonSerializer.SerializeToNode(checkpoint, JsonOptions)!;
        edit(node);
        return node.Deserialize<ExecutionRuntimeCheckpoint>(JsonOptions)!;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.Fail($"Condition not met within {timeoutMs}ms.");
    }

    private static CompiledWorkflowDefinition CreateTwoStepDefinition() => new()
    {
        Name = "TwoStep",
        Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>(StringComparer.OrdinalIgnoreCase)
        {
            ["StepA"] = new Dictionary<string, TransitionTarget>(StringComparer.OrdinalIgnoreCase)
            {
                ["Completed"] = new TransitionTarget { Next = "StepB" },
            },
            ["StepB"] = new Dictionary<string, TransitionTarget>(StringComparer.OrdinalIgnoreCase)
            {
                ["Completed"] = new TransitionTarget { End = true },
            },
        },
        ForkTable = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
        JoinTable = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
        WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase),
        InitialState = "StepA",
        StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>(StringComparer.OrdinalIgnoreCase)
        {
            ["StepA"] = DefaultStateExecutor.Create(new ImmediateState()),
            ["StepB"] = DefaultStateExecutor.Create(new ImmediateState()),
        }),
    };

    private static CompiledWorkflowDefinition CreateSingleWaitDefinition() => new()
    {
        Name = "SingleWait",
        Transitions = new Dictionary<string, IReadOnlyDictionary<string, TransitionTarget>>(StringComparer.OrdinalIgnoreCase)
        {
            ["ApproveTask"] = new Dictionary<string, TransitionTarget>(StringComparer.OrdinalIgnoreCase),
            ["Approved"] = new Dictionary<string, TransitionTarget>(StringComparer.OrdinalIgnoreCase)
            {
                ["Completed"] = new TransitionTarget { End = true },
            },
        },
        ForkTable = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
        JoinTable = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase),
        WaitEventRouteTable = new Dictionary<string, IReadOnlyDictionary<string, WaitEventRouteDefinition>>(StringComparer.OrdinalIgnoreCase)
        {
            ["ApproveTask"] = new Dictionary<string, WaitEventRouteDefinition>(StringComparer.OrdinalIgnoreCase)
            {
                ["approve"] = new WaitEventRouteDefinition { Next = "Approved" },
            },
        },
        InitialState = "ApproveTask",
        StateExecutorFactory = new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>(StringComparer.OrdinalIgnoreCase)
        {
            ["Approved"] = DefaultStateExecutor.Create(new ImmediateState()),
        }),
    };

    private sealed class ImmediateState : IState<object?, object?>
    {
        public Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct) =>
            Task.FromResult(input);
    }


    private sealed class RecordingSink : ICheckpointSink
    {
        private readonly List<ExecutionRuntimeCheckpoint> _checkpoints = [];

        public IReadOnlyList<ExecutionRuntimeCheckpoint> Checkpoints
        {
            get
            {
                lock (_checkpoints)
                {
                    return _checkpoints.ToList();
                }
            }
        }

        public ValueTask AcceptAsync(ExecutionRuntimeCheckpoint checkpoint, CancellationToken cancellationToken)
        {
            lock (_checkpoints)
            {
                _checkpoints.Add(checkpoint);
            }

            return ValueTask.CompletedTask;
        }
    }
}
