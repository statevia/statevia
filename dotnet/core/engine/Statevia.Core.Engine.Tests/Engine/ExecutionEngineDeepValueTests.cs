using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Definition.Validation;
using Statevia.Core.Engine.Engine;
using Statevia.Core.Engine.Execution;
using Statevia.Core.Engine.FSM;
using System.Collections.Concurrent;
using System.Text.Json;
using Xunit;

namespace Statevia.Core.Engine.Tests.Engine;

/// <summary>
/// 深すぎて実行の記録に残せない値を、Engine が受け取った時点で <c>execution.value.too_deep</c> の失敗にすることを検証する。
/// </summary>
public sealed class ExecutionEngineDeepValueTests
{
    private const int MaxDepth = RecordedValueDepth.MaxDepth;

    private readonly ConcurrentQueue<string> _ran = new();

    /// <summary>input が深すぎる状態は、Action を動かさずに失敗し、ノードに深い input を残さない。</summary>
    [Fact]
    public async Task Start_InputTooDeep_FailsWithoutRunningAction()
    {
        // Arrange
        const string yaml = """
            workflow: { name: Deep }
            states:
              A:
                on: { Completed: { next: B } }
              B:
                input: { a: $.states.A.output }
                on: { Completed: { end: true } }
            """;
        using var engine = ExecutionEngineTestHarness.Create();

        // Act
        var nodes = await RunAsync(engine, yaml, ("A", _ => Deep(MaxDepth)), ("B", input => input));

        // Assert
        Assert.Equal(["A"], _ran);
        Assert.Equal((Fact.Failed, NodeFailure.ValueTooDeepCode, false), Describe(nodes, "B"));
    }

    /// <summary>output が深すぎると、Action は 1 回だけ動き、その状態が失敗になる。</summary>
    [Fact]
    public async Task Start_OutputTooDeep_FailsAfterSingleRun()
    {
        // Arrange
        const string yaml = """
            workflow: { name: Deep }
            states:
              A:
                on: { Completed: { end: true } }
            """;
        using var engine = ExecutionEngineTestHarness.Create();

        // Act
        var nodes = await RunAsync(engine, yaml, ("A", _ => Deep(MaxDepth + 1)));

        // Assert
        Assert.Equal(["A"], _ran);
        Assert.Equal(NodeFailure.ValueTooDeepCode, Describe(nodes, "A").Code);
    }

    /// <summary>output が上限内でも、代入先の vars のパスを足して上限を超えると失敗になる。</summary>
    [Fact]
    public async Task Start_OutputWithVarsPathTooDeep_Fails()
    {
        // Arrange
        const string yaml = """
            workflow: { name: Deep }
            states:
              A:
                output: $.vars.x.y
                on: { Completed: { end: true } }
            """;
        using var engine = ExecutionEngineTestHarness.Create();

        // Act
        var nodes = await RunAsync(engine, yaml, ("A", _ => Deep(MaxDepth - 1)));

        // Assert
        Assert.Equal(NodeFailure.ValueTooDeepCode, Describe(nodes, "A").Code);
    }

    /// <summary>深すぎる値の失敗も、通常の失敗と同じく on.Failed を辿る。</summary>
    [Fact]
    public async Task Start_OutputTooDeepWithFailedTransition_FollowsTransition()
    {
        // Arrange
        const string yaml = """
            workflow: { name: Deep }
            states:
              A:
                on: { Completed: { end: true }, Failed: { next: Recover } }
              Recover:
                on: { Completed: { end: true } }
            """;
        using var engine = ExecutionEngineTestHarness.Create();

        // Act
        await RunAsync(engine, yaml, ("A", _ => Deep(MaxDepth + 1)), ("Recover", _ => "ok"));

        // Assert
        Assert.Equal(["A", "Recover"], _ran);
    }

    /// <summary>input が深すぎる失敗だけで同じ状態へ戻る定義は、無限に回らず、2 回目の失敗で実行が Failed になる。</summary>
    [Fact]
    public async Task Start_InputTooDeepCyclesThroughFailedTransition_FailsExecution()
    {
        // Arrange
        const string yaml = """
            workflow: { name: Deep }
            states:
              A:
                on: { Completed: { next: B } }
              B:
                input: { a: $.states.A.output }
                on: { Completed: { end: true }, Failed: { next: C } }
              C:
                input: { a: $.states.A.output }
                on: { Completed: { end: true }, Failed: { next: B } }
            """;
        using var engine = ExecutionEngineTestHarness.Create();

        // Act
        var nodes = await RunAsync(engine, yaml, ("A", _ => Deep(MaxDepth)), ("B", _ => null), ("C", _ => null));

        // Assert
        Assert.Equal(["A"], _ran);
        Assert.Equal(["A", "B", "C", "B"], nodes.Select(node => node.GetProperty("nodeName").GetString()));
    }

    /// <summary>待機の output も、代入先の vars のパスを足して上限を超えると、その待機の失敗になり on.Failed を辿る。</summary>
    [Fact]
    public async Task ResumeNode_WaitOutputWithVarsPathTooDeep_FollowsFailedTransition()
    {
        // Arrange
        var yaml = $$"""
            workflow: { name: Deep }
            states:
              W:
                output: $.vars{{string.Concat(Enumerable.Repeat(".x", MaxDepth))}}
                wait:
                  events: { Go: End }
                on: { Failed: { next: Recover } }
              End:
                on: { Completed: { end: true } }
              Recover:
                on: { Completed: { end: true } }
            """;
        using var engine = ExecutionEngineTestHarness.Create();
        var id = engine.Start(Compile(yaml, ("W", _ => null), ("End", _ => null), ("Recover", _ => null)));
        await WaitUntilAsync(() => engine.ExportCheckpoint(id)!.PendingWaits.Count == 1);

        // Act
        engine.PublishEvent(id, "Go");
        await WaitUntilAsync(() => engine.GetSnapshot(id) is { IsTerminal: true });

        // Assert
        Assert.Equal(["Recover"], _ran);
    }

    /// <summary>枝の output が上限ちょうどだと、合流の input が枝の名前で 1 段深くなり、Join が失敗になる。</summary>
    [Fact]
    public async Task Start_JoinInputTooDeep_FailsJoin()
    {
        // Arrange
        using var engine = ExecutionEngineTestHarness.Create();

        // Act
        var nodes = await RunAsync(engine, ForkYaml("{ v: 1 }"), ("Start", _ => null), ("L", _ => Deep(MaxDepth)), ("R", _ => 1), ("End", _ => null));

        // Assert
        Assert.DoesNotContain("End", _ran);
        Assert.Equal((Fact.Failed, NodeFailure.ValueTooDeepCode, false), Describe(nodes, "Join1"));
    }

    /// <summary>Join に input を書いても、Join の input は枝の output のままで、写像で深くならない。</summary>
    [Fact]
    public async Task Start_JoinWithInputMapping_KeepsBranchOutput()
    {
        // Arrange
        var yaml = ForkYaml("{ v: 1 }")
            .Replace("join: { all: [L, R] }", "join: { all: [L, R] }\n    input: { b: $.states.L.output }", StringComparison.Ordinal);
        using var engine = ExecutionEngineTestHarness.Create();

        // Act
        var nodes = await RunAsync(engine, yaml, ("Start", _ => null), ("L", _ => Deep(MaxDepth - 1)), ("R", _ => 1), ("End", _ => null));

        // Assert
        Assert.Equal((Fact.Joined, null, true), Describe(nodes, "Join1"));
        Assert.Contains("End", _ran);
    }

    /// <summary>Join が深さで失敗したときも、on.Failed を辿る。</summary>
    [Fact]
    public async Task Start_JoinInputTooDeepWithFailedTransition_FollowsTransition()
    {
        // Arrange
        var yaml = ForkYaml("{ v: 1 }")
            .Replace("{ Joined: { next: End } }", "{ Joined: { next: End }, Failed: { next: Recover } }", StringComparison.Ordinal)
            + "\n  Recover:\n    on: { Completed: { end: true } }";
        using var engine = ExecutionEngineTestHarness.Create();

        // Act
        await RunAsync(engine, yaml, ("Start", _ => null), ("L", _ => Deep(MaxDepth)), ("R", _ => 1), ("End", _ => null), ("Recover", _ => null));

        // Assert
        Assert.DoesNotContain("End", _ran);
        Assert.Single(_ran, "Recover");
    }

    /// <summary>並列の枠が埋まっていても、input が深すぎる Wait は待機にならず、枠を待たずに失敗する。</summary>
    /// <remarks>枠は 1 つ。A が枠を持つ間に別の実行を枠待ちにし、A の完了と同時にその実行が枠を取るようにする。</remarks>
    [Fact]
    public async Task Start_WaitInputTooDeepWhileSlotsBusy_FailsWithoutPendingWait()
    {
        // Arrange
        const string yaml = """
            workflow: { name: Deep }
            states:
              A:
                on: { Completed: { next: W } }
              W:
                input: { a: $.states.A.output }
                wait:
                  events: { Go: End }
              End:
                on: { Completed: { end: true } }
            """;
        const string blockerYaml = """
            workflow: { name: Blocker }
            states:
              Block:
                on: { Completed: { end: true } }
            """;
        using var releaseA = new ManualResetEventSlim();
        using var releaseBlocker = new ManualResetEventSlim();
        using var engine = ExecutionEngineTestHarness.Create(maxParallelism: 1);
        var id = engine.Start(Compile(
            yaml,
            ("A", _ => WaitThenDeep(releaseA, MaxDepth)),
            ("W", _ => null),
            ("End", _ => null)));
        await WaitUntilAsync(() => _ran.Contains("A"));
        engine.Start(Compile(blockerYaml, ("Block", _ => { releaseBlocker.Wait(TimeSpan.FromSeconds(10)); return null; })));
        await Task.Delay(100);

        // Act
        releaseA.Set();
        await WaitUntilAsync(() => _ran.Contains("Block") && engine.GetSnapshot(id) is { IsFailed: true });
        var pendingWaits = engine.ExportCheckpoint(id)!.PendingWaits;
        releaseBlocker.Set();

        // Assert
        Assert.Empty(pendingWaits);
        Assert.DoesNotContain("W", _ran);
    }

    /// <summary>分岐先の input が深すぎると、どの枝も動かさずに実行が失敗し、理由は分岐先のノードに残る。</summary>
    /// <param name="hosted">Fork 展開ハンドラを登録するか（Hosted の経路）。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Start_ForkBranchInputTooDeep_FailsWithoutRunningBranches(bool hosted)
    {
        // Arrange
        var expanded = false;
        using var engine = ExecutionEngineTestHarness.Create();
        if (hosted)
        {
            engine.SetForkExpansionHandler(_ =>
            {
                expanded = true;
                return Task.CompletedTask;
            });
        }

        // Act
        var nodes = await RunAsync(
            engine,
            ForkYaml("{ a: $.states.Start.output }"),
            ("Start", _ => Deep(MaxDepth)),
            ("L", _ => 1),
            ("R", _ => 1),
            ("End", _ => null));

        // Assert
        Assert.False(expanded);
        Assert.Equal(["Start"], _ran);
        Assert.Equal(NodeFailure.ValueTooDeepCode, Describe(nodes, "L").Code);
    }

    /// <summary>上限ちょうどの値をあらゆる場所に持つ断面は、既定の設定の JSON に書ける。</summary>
    /// <remarks>枝の中で待つ断面は、枝の範囲の Context を持ち、値の包みがいちばん深い。</remarks>
    [Fact]
    public async Task ExportCheckpoint_ValuesAtMaxDepthInsideBranch_SerializesWithDefaultOptions()
    {
        // Arrange
        var yaml = ForkYaml("{ v: 1 }").Replace("  L:\n", "  L:\n    output: $.vars.x\n", StringComparison.Ordinal);
        using var release = new ManualResetEventSlim();
        using var engine = ExecutionEngineTestHarness.Create();
        var id = engine.Start(
            Compile(
                yaml,
                ("Start", _ => Deep(MaxDepth)),
                ("L", _ => Deep(MaxDepth - 1)),
                ("R", _ => WaitThenDeep(release, MaxDepth - 1)),
                ("End", input => input)),
            input: Deep(MaxDepth));
        await WaitUntilAsync(() => engine.ExportCheckpoint(id)!.Join.JoinStateResults.Count > 0);

        // Act
        var inBranch = JsonSerializer.Serialize(engine.ExportCheckpoint(id));
        release.Set();
        await WaitUntilAsync(() => engine.GetSnapshot(id) is { IsCompleted: true });
        var completed = JsonSerializer.Serialize(engine.ExportCheckpoint(id));

        // Assert
        Assert.All(
            new[] { inBranch, completed, engine.ExportExecutionGraph(id) },
            json => Assert.NotNull(JsonSerializer.Deserialize<JsonElement?>(json)));
    }

    /// <summary>開始の input が深すぎると、実行を始めずに ArgumentException になる。</summary>
    [Fact]
    public void Start_WorkflowInputTooDeep_Throws()
    {
        // Arrange
        using var engine = ExecutionEngineTestHarness.Create();
        var definition = Compile(
            "workflow: { name: Deep }\nstates:\n  A:\n    on: { Completed: { end: true } }",
            ("A", _ => null));

        // Act
        var exception = Assert.Throws<ArgumentException>(() => engine.Start(definition, "deep", Deep(MaxDepth + 1)));

        // Assert
        Assert.Contains("nested too deeply", exception.Message, StringComparison.Ordinal);
        Assert.Null(engine.GetSnapshot("deep"));
    }

    private static string ForkYaml(string leftInput) => $$"""
        workflow: { name: Deep }
        states:
          Start:
            on: { Completed: { fork: [L, R] } }
          L:
            input: {{leftInput}}
            on: { Completed: { next: Join1 } }
          R:
            on: { Completed: { next: Join1 } }
          Join1:
            join: { all: [L, R] }
            on: { Joined: { next: End } }
          End:
            on: { Completed: { end: true } }
        """.ReplaceLineEndings("\n");

    private static object? Deep(int depth) =>
        Enumerable.Range(0, depth).Aggregate((object?)"x", (inner, _) => new Dictionary<string, object?> { ["a"] = inner });

    /// <summary>終端まで動かし、実行グラフのノードを返す。</summary>
    private async Task<IReadOnlyList<JsonElement>> RunAsync(
        ExecutionEngine engine,
        string yaml,
        params (string Name, Func<object?, object?> Run)[] states)
    {
        var id = engine.Start(Compile(yaml, states));
        await WaitUntilAsync(() => engine.GetSnapshot(id) is { IsTerminal: true });
        using var graph = JsonDocument.Parse(engine.ExportExecutionGraph(id));
        return graph.RootElement.GetProperty("nodes").EnumerateArray().Select(node => node.Clone()).ToList();
    }

    private CompiledWorkflowDefinition Compile(string yaml, params (string Name, Func<object?, object?> Run)[] states)
    {
        var definition = new StateWorkflowDefinitionLoader().Load(yaml);
        var validation = DefinitionValidator.Validate(definition);
        Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors));
        var executors = states.ToDictionary(
            state => state.Name,
            state => (IStateExecutor)new DefaultStateExecutor((_, input, _) =>
            {
                _ran.Enqueue(state.Name);
                return Task.FromResult(state.Run(input));
            }),
            StringComparer.OrdinalIgnoreCase);
        return new DefinitionCompiler(new DictionaryStateExecutorFactory(executors)).Compile(definition);
    }

    private static (string? Fact, string? Code, bool HasInput) Describe(IReadOnlyList<JsonElement> nodes, string name)
    {
        var node = nodes.Single(candidate => candidate.GetProperty("nodeName").GetString() == name);
        return (
            node.GetProperty("fact").GetString(),
            node.TryGetProperty("failure", out var failure) ? failure.GetProperty("code").GetString() : null,
            node.TryGetProperty("input", out var input) && input.ValueKind is not JsonValueKind.Null);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition was not met within the timeout.");
            await Task.Delay(20);
        }
    }

    /// <summary>合図を待ってから、指定した深さの値を返す。</summary>
    private static object? WaitThenDeep(ManualResetEventSlim release, int depth)
    {
        release.Wait(TimeSpan.FromSeconds(10));
        return Deep(depth);
    }
}
