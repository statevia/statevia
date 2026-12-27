using System.Text.Json;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Definition.Validation;
using Statevia.Core.Engine.Execution;
using Xunit;

namespace Statevia.Core.Engine.Tests.TestSupport;

/// <summary>
/// 停止と順序のテストで流す定義。Action はすぐ終わり、結果は入力だけで決まる（何回呼んでも同じ）。
/// </summary>
/// <param name="Name">シナリオ名。</param>
/// <param name="Yaml">定義（States 形式）。</param>
/// <param name="ActionStates">Action を呼ぶ State の名前。</param>
/// <param name="IsSequential">分岐が無く、ステップが 1 つずつ進むか。</param>
internal sealed record DurabilityScenario(string Name, string Yaml, IReadOnlyList<string> ActionStates, bool IsSequential)
{
    /// <summary>名前からシナリオを引く。</summary>
    /// <param name="name">シナリオ名。</param>
    /// <returns>シナリオ。</returns>
    public static DurabilityScenario Get(string name) => name switch
    {
        "linear" => new(name, Linear, ["A", "B", "C"], IsSequential: true),
        "loop" => new(name, Loop, ["Init", "Count", "Check", "Done"], IsSequential: true),
        "wait" => new(name, Wait, ["Before", "After", "Done"], IsSequential: true),
        "fork" => new(name, Fork, ["Split", "A1", "B1", "After"], IsSequential: false),
        "fork-waits" => new(name, ForkWaits, ["Split", "A1", "B1", "After"], IsSequential: false),
        "nested" => new(name, Nested, ["Split", "Inner", "I1", "I2", "A3", "B", "After"], IsSequential: false),
        "loop-fork" => new(name, LoopFork, ["Init", "Again", "L", "R", "Check", "Done"], IsSequential: false),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
    };

    /// <summary>定義をコンパイルする。</summary>
    /// <param name="onCall">Action の呼び出しごとに通す処理。本体（入力から結果を作る）を受け取り、結果を返す。</param>
    /// <returns>コンパイルした定義。</returns>
    public CompiledWorkflowDefinition Compile(Func<StateContext, object?, Func<object?>, Task<object?>> onCall)
    {
        var definition = new StateWorkflowDefinitionLoader().Load(Yaml);
        var validation = DefinitionValidator.Validate(definition);
        Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors));
        var executors = ActionStates.ToDictionary(
            state => state,
            state => (IStateExecutor)new DefaultStateExecutor((context, input, _) =>
                onCall(context, input, () => Execute(state, input))),
            StringComparer.OrdinalIgnoreCase);
        return new DefinitionCompiler(new DictionaryStateExecutorFactory(executors), requireStateExecutors: true).Compile(definition);
    }

    /// <summary><c>Init</c> は 0、回数を数える State は受け取った <c>n</c> + 1、ほかは State 名を返す。</summary>
    private static object Execute(string state, object? input) => state switch
    {
        "Init" => 0,
        "Count" or "Again" => JsonSerializer.SerializeToElement(input).GetProperty("n").GetInt32() + 1,
        _ => state
    };

    private const string Linear = """
        workflow:
          name: DurabilityLinear
        states:
          A:
            output: $.vars.a
            on:
              Completed:
                next: B
          B:
            input:
              fromA: $.vars.a
            on:
              Completed:
                next: C
          C:
            on:
              Completed:
                end: true
        """;

    private const string Loop = """
        workflow:
          name: DurabilityLoop
        states:
          Init:
            output: $.vars.n
            on:
              Completed:
                next: Count
          Count:
            input:
              n: $.vars.n
            output: $.vars.n
            on:
              Completed:
                next: Check
          Check:
            on:
              Completed:
                cases:
                  - when:
                      path: $.vars.n
                      op: lt
                      value: 3
                    next: Count
                default: Done
          Done:
            input:
              n: $.vars.n
            on:
              Completed:
                end: true
        """;

    private const string Wait = """
        workflow:
          name: DurabilityWait
        states:
          Before:
            on:
              Completed:
                next: Ask
          Ask:
            wait:
              events:
                Go: After
          After:
            on:
              Completed:
                next: Done
          Done:
            on:
              Completed:
                end: true
        """;

    private const string Fork = """
        workflow:
          name: DurabilityFork
        states:
          Split:
            on:
              Completed:
                fork: [A1, B1]
          A1:
            output: $.vars.a
            on:
              Completed:
                next: Join1
          B1:
            output: $.vars.b
            on:
              Completed:
                next: Join1
          Join1:
            join:
              all: [A1, B1]
            on:
              Joined:
                next: After
          After:
            input:
              a: $.vars.a
              b: $.vars.b
              joinedA: $.states.Join1.output.A1
            on:
              Completed:
                end: true
        """;

    private const string ForkWaits = """
        workflow:
          name: DurabilityForkWaits
        states:
          Split:
            on:
              Completed:
                fork: [A1, B1]
          A1:
            output: $.vars.a
            on:
              Completed:
                next: AskA
          AskA:
            wait:
              events:
                GoA: Join1
          B1:
            output: $.vars.b
            on:
              Completed:
                next: AskB
          AskB:
            wait:
              events:
                GoB: Join1
          Join1:
            join:
              all: [A1, B1]
            on:
              Joined:
                next: After
          After:
            input:
              a: $.vars.a
              b: $.vars.b
            on:
              Completed:
                end: true
        """;

    private const string Nested = """
        workflow:
          name: DurabilityNested
        states:
          Split:
            on:
              Completed:
                fork: [Inner, B]
          Inner:
            on:
              Completed:
                fork: [I1, I2]
          I1:
            output: $.vars.i1
            on:
              Completed:
                next: InnerJoin
          I2:
            output: $.vars.i2
            on:
              Completed:
                next: InnerJoin
          InnerJoin:
            join:
              all: [I1, I2]
            on:
              Joined:
                next: A3
          A3:
            on:
              Completed:
                next: OuterJoin
          B:
            output: $.vars.b
            on:
              Completed:
                next: OuterJoin
          OuterJoin:
            join:
              all: [Inner, B]
            on:
              Joined:
                next: After
          After:
            input:
              i1: $.vars.i1
              i2: $.vars.i2
              b: $.vars.b
            on:
              Completed:
                end: true
        """;

    private const string LoopFork = """
        workflow:
          name: DurabilityLoopFork
        states:
          Init:
            output: $.vars.n
            on:
              Completed:
                next: Again
          Again:
            input:
              n: $.vars.n
            output: $.vars.n
            on:
              Completed:
                fork: [L, R]
          L:
            output: $.vars.l
            on:
              Completed:
                next: Join1
          R:
            output: $.vars.r
            on:
              Completed:
                next: Join1
          Join1:
            join:
              all: [L, R]
            on:
              Joined:
                next: Check
          Check:
            on:
              Completed:
                cases:
                  - when:
                      path: $.vars.n
                      op: lt
                      value: 2
                    next: Again
                default: Done
          Done:
            input:
              n: $.vars.n
              l: $.vars.l
            on:
              Completed:
                end: true
        """;
}
