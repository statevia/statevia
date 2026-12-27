using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Definition.Validation;
using Xunit;

namespace Statevia.Core.Engine.Tests.Definition;

public class Level2ValidationTests
{
    /// <summary>到達不能な状態が存在する定義は Level2 検証で失敗することを検証する。</summary>
    [Fact]
    public void Validate_UnreachableState_Fails()
    {
        // Arrange: Orphan は A→B のグラフから到達不能
        var def = new WorkflowDefinition
        {
            Name = "Test",
            States = new Dictionary<string, StateDefinition>
            {
                ["A"] = new StateDefinition { On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { Next = "B" } } },
                ["B"] = new StateDefinition { On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { End = true } } },
                ["Orphan"] = new StateDefinition { On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { End = true } } }
            }
        };

        // Act
        var result = Level2Validator.Validate(def);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains("unreachable", result.Errors[0], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>到達可能性の取れた定義は Level2 検証を通過することを検証する。</summary>
    [Fact]
    public void Validate_ValidDefinition_Passes()
    {
        // Arrange
        var def = new WorkflowDefinition
        {
            Name = "Test",
            States = new Dictionary<string, StateDefinition>
            {
                ["A"] = new StateDefinition { On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { Next = "B" } } },
                ["B"] = new StateDefinition { On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { End = true } } }
            }
        };

        // Act
        var result = Level2Validator.Validate(def);

        // Assert
        Assert.True(result.IsValid);
    }

    /// <summary>循環 Join（A が B を待ち、B が A を待つ等）がある定義は Level2 検証で失敗することを検証する。</summary>
    [Fact]
    public void Validate_CircularJoin_Fails()
    {
        // Arrange: A join all [B], B join all [A]
        var def = new WorkflowDefinition
        {
            Name = "Test",
            States = new Dictionary<string, StateDefinition>
            {
                ["Start"] = new StateDefinition { On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { Next = "A" } } },
                ["A"] = new StateDefinition { Join = new JoinDefinition { All = new[] { "B" } }, On = new Dictionary<string, TransitionDefinition> { ["Joined"] = new TransitionDefinition { End = true } } },
                ["B"] = new StateDefinition { Join = new JoinDefinition { All = new[] { "A" } }, On = new Dictionary<string, TransitionDefinition> { ["Joined"] = new TransitionDefinition { End = true } } }
            }
        };

        // Act
        var result = Level2Validator.Validate(def);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Circular join", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Join が自分自身を all に含む場合も循環として検出することを検証する。</summary>
    [Fact]
    public void Validate_SelfJoinCircular_Fails()
    {
        // Arrange: A join all [A]
        var def = new WorkflowDefinition
        {
            Name = "Test",
            States = new Dictionary<string, StateDefinition>
            {
                ["Start"] = new StateDefinition { On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { Next = "A" } } },
                ["A"] = new StateDefinition { Join = new JoinDefinition { All = new[] { "A" } }, On = new Dictionary<string, TransitionDefinition> { ["Joined"] = new TransitionDefinition { End = true } } }
            }
        };

        // Act
        var result = Level2Validator.Validate(def);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Circular join", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>循環の外から循環を待つ Join も、循環の中の Join と同じく、定義の順で CircularJoin として拒否する。</summary>
    [Fact]
    public void Validate_JoinWaitingOnCycle_ReportsEveryAffectedJoin()
    {
        // Arrange: outer → a → b → a。free はどの循環にも行き当たらない
        var def = new StateWorkflowDefinitionLoader().Load("""
            workflow: {name: cycle}
            states:
              start: {on: {Completed: {fork: [outer, a, b, free]}}}
              outer: {join: {all: [free, a]}, on: {Joined: {end: true}}}
              a: {join: {all: [b]}, on: {Joined: {end: true}}}
              b: {join: {all: [a]}, on: {Joined: {end: true}}}
              free: {join: {all: [start]}, on: {Joined: {end: true}}}
            """);

        // Act
        var result = Level2Validator.Validate(def);

        // Assert
        Assert.Equal(["outer", "a", "b"], result.Issues.Select(i => i.StateName));
        Assert.All(result.Issues, i => Assert.Equal("Reachability.CircularJoin", i.RuleId));
    }

    /// <summary>Join の all に存在しない状態名が含まれる場合は、その名前を循環の判定で無視することを検証する。</summary>
    [Fact]
    public void Validate_JoinAllContainsNonExistentState_DoesNotReportCircularJoin()
    {
        // Arrange: A join all [Missing]（Missing は States に存在しない）
        var def = new WorkflowDefinition
        {
            Name = "Test",
            States = new Dictionary<string, StateDefinition>
            {
                ["Start"] = new StateDefinition { On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { Next = "A" } } },
                ["A"] = new StateDefinition { Join = new JoinDefinition { All = new[] { "Missing" } }, On = new Dictionary<string, TransitionDefinition> { ["Joined"] = new TransitionDefinition { End = true } } }
            }
        };

        // Act
        var result = Level2Validator.Validate(def);

        // Assert: 循環は検出されない（Missing は TryGetValue でスキップ）。到達不能等のエラーはあり得る
        Assert.DoesNotContain(result.Errors, e => e.Contains("Circular join", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Fork 遷移を含むワークフローで到達可能性が正しく計算されることを検証する。</summary>
    [Fact]
    public void Validate_ForkTransition_ComputesReachabilityCorrectly()
    {
        // Arrange: Start → fork [A, B] → Join → End
        var def = new WorkflowDefinition
        {
            Name = "Test",
            States = new Dictionary<string, StateDefinition>
            {
                ["Start"] = new StateDefinition { On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { Fork = new[] { "A", "B" } } } },
                ["A"] = new StateDefinition { On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { Next = "Join" } } },
                ["B"] = new StateDefinition { On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { Next = "Join" } } },
                ["Join"] = new StateDefinition { Join = new JoinDefinition { All = new[] { "A", "B" } }, On = new Dictionary<string, TransitionDefinition> { ["Joined"] = new TransitionDefinition { Next = "End" } } },
                ["End"] = new StateDefinition { On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { End = true } } }
            }
        };

        // Act
        var result = Level2Validator.Validate(def);

        // Assert: Fork 遷移により A, B, Join, End が到達可能になる
        Assert.True(result.IsValid);
    }

    /// <summary>Join 状態が到達可能性計算に含まれることを検証する。</summary>
    [Fact]
    public void Validate_JoinState_IsIncludedInReachability()
    {
        // Arrange: Start → A → Join (all [A]) → End
        var def = new WorkflowDefinition
        {
            Name = "Test",
            States = new Dictionary<string, StateDefinition>
            {
                ["Start"] = new StateDefinition { On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { Next = "A" } } },
                ["A"] = new StateDefinition { On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { Next = "Join" } } },
                ["Join"] = new StateDefinition { Join = new JoinDefinition { All = new[] { "A" } }, On = new Dictionary<string, TransitionDefinition> { ["Joined"] = new TransitionDefinition { Next = "End" } } },
                ["End"] = new StateDefinition { On = new Dictionary<string, TransitionDefinition> { ["Completed"] = new TransitionDefinition { End = true } } }
            }
        };

        // Act
        var result = Level2Validator.Validate(def);

        // Assert: Join 状態が到達可能性に含まれる
        Assert.True(result.IsValid);
    }

    /// <summary>wait.events の遷移先は到達可能とみなされることを検証する。</summary>
    [Fact]
    public void Validate_WaitEventsTargets_AreReachable()
    {
        // Arrange: Start → Wait（approve/reject）→ Approved/Rejected → End
        var def = new WorkflowDefinition
        {
            Name = "WaitMultiEvent",
            States = new Dictionary<string, StateDefinition>
            {
                ["Start"] = new StateDefinition
                {
                    On = new Dictionary<string, TransitionDefinition>
                    {
                        ["Completed"] = new TransitionDefinition { Next = "Wait" }
                    }
                },
                ["Wait"] = new StateDefinition
                {
                    Wait = new WaitDefinition
                    {
                        Events = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["approve"] = "Approved",
                            ["reject"] = "Rejected"
                        }
                    }
                },
                ["Approved"] = new StateDefinition
                {
                    On = new Dictionary<string, TransitionDefinition>
                    {
                        ["Completed"] = new TransitionDefinition { Next = "End" }
                    }
                },
                ["Rejected"] = new StateDefinition
                {
                    On = new Dictionary<string, TransitionDefinition>
                    {
                        ["Completed"] = new TransitionDefinition { Next = "End" }
                    }
                },
                ["End"] = new StateDefinition
                {
                    On = new Dictionary<string, TransitionDefinition>
                    {
                        ["Completed"] = new TransitionDefinition { End = true }
                    }
                }
            }
        };

        // Act
        var result = Level2Validator.Validate(def);

        // Assert
        Assert.True(result.IsValid);
    }

    /// <summary>状態が空のときは初期状態を決められず Reachability が失敗する。</summary>
    [Fact]
    public void Validate_WhenNoStates_FailsToDetermineInitialState()
    {
        // Arrange
        var def = new WorkflowDefinition
        {
            Name = "Empty",
            States = new Dictionary<string, StateDefinition>()
        };

        // Act
        var result = Level2Validator.Validate(def);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.RuleId == "Reachability.UnreachableStates");
        Assert.Contains("initial state", result.Errors[0], StringComparison.OrdinalIgnoreCase);
    }
}
