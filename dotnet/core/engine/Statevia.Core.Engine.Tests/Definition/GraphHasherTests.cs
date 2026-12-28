using System.Text.RegularExpressions;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Xunit;

namespace Statevia.Core.Engine.Tests.Definition;

/// <summary>
/// <see cref="GraphHasher"/> のテスト。定義の意味が同じなら同じ値、意味が変われば別の値になることを確かめる。
/// </summary>
public sealed class GraphHasherTests
{
    private static CompiledWorkflowDefinition Compile(WorkflowDefinition definition) =>
        new DefinitionCompiler(
                new DictionaryStateExecutorFactory(new Dictionary<string, IStateExecutor>()),
                requireStateExecutors: false)
            .Compile(definition);

    private static StateDefinition Next(string next) => new()
    {
        On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { Next = next } }
    };

    private static StateDefinition End() => new()
    {
        On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { End = true } }
    };

    private static WorkflowDefinition Linear(string name = "Linear", string firstNext = "B") => new()
    {
        Name = name,
        States = new Dictionary<string, StateDefinition>
        {
            ["A"] = Next(firstNext),
            ["B"] = Next("C"),
            ["C"] = End()
        }
    };

    /// <summary>同じ定義を 2 回コンパイルすると、64 文字の小文字 16 進で同じ値になる。</summary>
    [Fact]
    public void Compute_SameDefinition_ReturnsSameLowerHexSha256()
    {
        // Arrange
        var first = Compile(Linear());
        var second = Compile(Linear());

        // Act
        var firstHash = GraphHasher.Compute(first);
        var secondHash = GraphHasher.Compute(second);

        // Assert
        Assert.Equal(firstHash, secondHash);
        Assert.Matches(new Regex("^[0-9a-f]{64}$"), firstHash);
    }

    /// <summary>State の宣言順を変えても、同じ値になる。</summary>
    [Fact]
    public void Compute_StateDeclarationOrderChanged_ReturnsSameHash()
    {
        // Arrange
        var reordered = new WorkflowDefinition
        {
            Name = "Linear",
            States = new Dictionary<string, StateDefinition>
            {
                ["C"] = End(),
                ["B"] = Next("C"),
                ["A"] = Next("B")
            }
        };

        // Act
        var original = GraphHasher.Compute(Compile(Linear()));
        var changed = GraphHasher.Compute(Compile(reordered));

        // Assert
        Assert.Equal(original, changed);
    }

    /// <summary>定義の名前は対象に含めない（Checkpoint が別に持つ）。</summary>
    [Fact]
    public void Compute_OnlyNameChanged_ReturnsSameHash()
    {
        // Arrange
        var renamed = Linear(name: "Renamed");

        // Act
        var original = GraphHasher.Compute(Compile(Linear()));
        var changed = GraphHasher.Compute(Compile(renamed));

        // Assert
        Assert.Equal(original, changed);
    }

    /// <summary>遷移先を変えると、別の値になる。</summary>
    [Fact]
    public void Compute_TransitionTargetChanged_ReturnsDifferentHash()
    {
        // Arrange
        var changed = Linear(firstNext: "C");

        // Act
        var original = GraphHasher.Compute(Compile(Linear()));
        var changedHash = GraphHasher.Compute(Compile(changed));

        // Assert
        Assert.NotEqual(original, changedHash);
    }

    /// <summary>Fork の枝を変えると、別の値になる。Fork の領域が変わるため。</summary>
    [Fact]
    public void Compute_ForkBranchesChanged_ReturnsDifferentHash()
    {
        // Arrange
        static WorkflowDefinition ForkTo(params string[] branches) => new()
        {
            Name = "Fork",
            States = new Dictionary<string, StateDefinition>
            {
                ["Start"] = new StateDefinition
                {
                    On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { Fork = branches } }
                },
                ["A"] = Next("Join"),
                ["B"] = Next("Join"),
                ["C"] = Next("Join"),
                ["Join"] = new StateDefinition
                {
                    Join = new JoinDefinition { All = branches },
                    On = new Dictionary<string, TransitionDefinition> { ["Joined"] = new TransitionDefinition { End = true } }
                }
            }
        };

        // Act
        var twoBranches = GraphHasher.Compute(Compile(ForkTo("A", "B")));
        var otherBranches = GraphHasher.Compute(Compile(ForkTo("A", "C")));

        // Assert
        Assert.NotEqual(twoBranches, otherBranches);
    }

    /// <summary>Join の all の並びは集合として扱い、順序を変えても同じ値になる。</summary>
    [Fact]
    public void Compute_JoinAllOrderChanged_ReturnsSameHash()
    {
        // Arrange
        static WorkflowDefinition WithJoinOrder(params string[] all) => new()
        {
            Name = "Join",
            States = new Dictionary<string, StateDefinition>
            {
                ["Start"] = new StateDefinition
                {
                    On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { Fork = new[] { "A", "B" } } }
                },
                ["A"] = Next("Join"),
                ["B"] = Next("Join"),
                ["Join"] = new StateDefinition
                {
                    Join = new JoinDefinition { All = all },
                    On = new Dictionary<string, TransitionDefinition> { ["Joined"] = new TransitionDefinition { End = true } }
                }
            }
        };

        // Act
        var forward = GraphHasher.Compute(Compile(WithJoinOrder("A", "B")));
        var backward = GraphHasher.Compute(Compile(WithJoinOrder("B", "A")));

        // Assert
        Assert.Equal(forward, backward);
    }

    /// <summary>Wait のイベントの遷移先を変えると、別の値になる。</summary>
    [Fact]
    public void Compute_WaitEventRouteChanged_ReturnsDifferentHash()
    {
        // Arrange
        static WorkflowDefinition WaitTo(string next) => new()
        {
            Name = "Wait",
            States = new Dictionary<string, StateDefinition>
            {
                ["W"] = new StateDefinition
                {
                    Wait = new WaitDefinition { Events = new Dictionary<string, string> { ["approved"] = next } }
                },
                ["X"] = End(),
                ["Y"] = End()
            }
        };

        // Act
        var toX = GraphHasher.Compute(Compile(WaitTo("X")));
        var toY = GraphHasher.Compute(Compile(WaitTo("Y")));

        // Assert
        Assert.NotEqual(toX, toY);
    }

    /// <summary>入力の写像を変えると、別の値になる。</summary>
    [Fact]
    public void Compute_StateInputChanged_ReturnsDifferentHash()
    {
        // Arrange
        static WorkflowDefinition WithInputPath(string path) => new()
        {
            Name = "Input",
            States = new Dictionary<string, StateDefinition>
            {
                ["A"] = Next("B"),
                ["B"] = new StateDefinition
                {
                    Input = new StateInputDefinition { Path = path },
                    On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { End = true } }
                }
            }
        };

        // Act
        var first = GraphHasher.Compute(Compile(WithInputPath("$.a")));
        var second = GraphHasher.Compute(Compile(WithInputPath("$.b")));

        // Assert
        Assert.NotEqual(first, second);
    }

    /// <summary>条件式の比較値は、整数と小数の表記の違い（1 と 1.0）で値が変わらない。</summary>
    [Fact]
    public void Compute_ConditionValueIntegerVersusDouble_ReturnsSameHash()
    {
        // Arrange
        static WorkflowDefinition WithConditionValue(object value) => new()
        {
            Name = "Condition",
            States = new Dictionary<string, StateDefinition>
            {
                ["A"] = new StateDefinition
                {
                    On = new Dictionary<string, TransitionDefinition>
                    {
                        ["Completed"] = new TransitionDefinition
                        {
                            Cases =
                            [
                                new TransitionCaseDefinition
                                {
                                    When = new ConditionExpressionDefinition { Path = "$.n", Op = "eq", Value = value },
                                    Transition = new TransitionDefinition { Next = "B" }
                                }
                            ],
                            Default = new TransitionDefinition { End = true }
                        }
                    }
                },
                ["B"] = End()
            }
        };

        // Act
        var asInteger = GraphHasher.Compute(Compile(WithConditionValue(1)));
        var asDouble = GraphHasher.Compute(Compile(WithConditionValue(1.0)));
        var asOther = GraphHasher.Compute(Compile(WithConditionValue(2)));

        // Assert
        Assert.Equal(asInteger, asDouble);
        Assert.NotEqual(asInteger, asOther);
    }
}
