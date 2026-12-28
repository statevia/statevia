using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Definition.Validation;
using Xunit;

namespace Statevia.Core.Engine.Tests.Definition;

/// <summary>定義の検証エラーの件数と、状態名・<c>on</c> のキーの長さの上限。</summary>
public sealed class DefinitionValidationLimitsTests
{
    private const string TooLong = "is too long (maximum length is 256 characters)";

    /// <summary>上限ちょうど（256 文字）の状態名と on のキーは通る。</summary>
    [Fact]
    public void Validate_NamesAtLimit_Succeeds()
    {
        // Arrange
        var name = new string('s', IdentifierCharset.StateNameMaxLength);
        var fact = new string('f', IdentifierCharset.StateNameMaxLength);
        var definition = Define((name, new() { ["Completed"] = new() { End = true }, [fact] = new() { End = true } }));

        // Act
        var result = DefinitionValidator.Validate(definition);

        // Assert
        Assert.Empty(result.Errors);
    }

    /// <summary>上限を 1 文字超える状態名は、先頭だけを載せたエラーになる。</summary>
    [Fact]
    public void Validate_StateNameOverLimit_FailsWithPreview()
    {
        // Arrange
        var name = new string('s', IdentifierCharset.StateNameMaxLength + 1);
        var definition = Define((name, new() { ["Completed"] = new() { End = true } }));

        // Act
        var result = DefinitionValidator.Validate(definition);

        // Assert
        var error = Assert.Single(result.Errors);
        Assert.Contains(TooLong, error, StringComparison.Ordinal);
        Assert.DoesNotContain(name, error, StringComparison.Ordinal);
    }

    /// <summary>長すぎる on のキーの下に不正な cases が並んでも、キーの長さのエラーだけを返す。</summary>
    [Fact]
    public void Validate_FactNameOverLimitWithManyBrokenCases_ReportsOnlyFactLength()
    {
        // Arrange
        var fact = new string('f', 100_000);
        var definition = Define(("A", new() { [fact] = BrokenCases(2_000) }));

        // Act
        var result = DefinitionValidator.Validate(definition);

        // Assert
        var error = Assert.Single(result.Errors);
        Assert.Contains(TooLong, error, StringComparison.Ordinal);
        Assert.InRange(error.Length, 0, 300);
    }

    /// <summary>エラーがちょうど上限の件数なら、打ち切りの知らせを足さない。</summary>
    [Fact]
    public void Validate_ErrorsAtLimit_DoesNotAppendTruncationIssue()
    {
        // Arrange
        var definition = DefineUnknownForks(DefinitionValidator.MaxIssues);

        // Act
        var result = DefinitionValidator.Validate(definition);

        // Assert
        Assert.Equal(DefinitionValidator.MaxIssues, result.Issues.Count);
        Assert.DoesNotContain(DefinitionValidator.TruncationNotice, result.Issues);
    }

    /// <summary>エラーが上限を超えると、上限の件数と打ち切りの知らせだけを返す。</summary>
    [Theory]
    [InlineData(DefinitionValidator.MaxIssues + 1)]
    [InlineData(5_000)]
    public void Validate_ErrorsOverLimit_TruncatesAndAppendsNotice(int errorCount)
    {
        // Arrange
        var definition = DefineUnknownForks(errorCount);

        // Act
        var result = DefinitionValidator.Validate(definition);

        // Assert
        Assert.Equal(DefinitionValidator.MaxIssues + 1, result.Issues.Count);
        Assert.Equal(DefinitionValidator.TruncationNotice, result.Issues[^1]);
        Assert.Equal("Structural.StateGraph", result.Issues[0].RuleId);
    }

    /// <summary>1 つの状態の cases に大量のエラーがあっても、件数の上限で打ち切る。</summary>
    [Fact]
    public void Validate_ManyBrokenCases_Truncates()
    {
        // Arrange
        var definition = Define(("A", new() { ["Completed"] = BrokenCases(5_000) }));

        // Act
        var result = DefinitionValidator.Validate(definition);

        // Assert
        Assert.Equal(DefinitionValidator.MaxIssues + 1, result.Issues.Count);
        Assert.Equal(DefinitionValidator.TruncationNotice, result.Issues[^1]);
    }

    /// <summary>Fork 領域の指摘も、件数の上限で打ち切る。</summary>
    [Fact]
    public void Validate_ManyForkRegionIssues_Truncates()
    {
        // Arrange: 対応する Join の無い Fork を 1 本の鎖に並べる
        const int forkCount = 150;
        var states = Enumerable.Range(0, forkCount)
            .SelectMany(index => new (string, Dictionary<string, TransitionDefinition>)[]
            {
                ($"F{index}", new() { ["Completed"] = new() { Fork = [$"X{index}", $"Y{index}"] } }),
                ($"X{index}", new()
                {
                    ["Completed"] = index + 1 < forkCount ? new() { Next = $"F{index + 1}" } : new() { End = true }
                }),
                ($"Y{index}", new() { ["Completed"] = new() { End = true } }),
            })
            .ToArray();

        // Act
        var result = DefinitionValidator.Validate(Define(states));

        // Assert
        Assert.StartsWith("ForkRegion.", result.Issues[0].RuleId, StringComparison.Ordinal);
        Assert.Equal(DefinitionValidator.MaxIssues + 1, result.Issues.Count);
        Assert.Equal(DefinitionValidator.TruncationNotice, result.Issues[^1]);
    }

    private static TransitionDefinition BrokenCases(int count) =>
        new()
        {
            Cases = Enumerable.Range(0, count)
                .Select(_ => new TransitionCaseDefinition
                {
                    When = new ConditionExpressionDefinition { Path = "$.x", Op = "bogus" },
                    Transition = new TransitionDefinition { End = true },
                })
                .ToArray(),
            Default = new TransitionDefinition { End = true },
        };

    /// <summary>未定義の状態への fork を <paramref name="count"/> 件持つ定義（エラーは count 件）。</summary>
    private static WorkflowDefinition DefineUnknownForks(int count) =>
        Define(
            ("A", new() { ["Completed"] = new() { Fork = Enumerable.Range(0, count).Select(index => $"U{index}").ToArray() } }),
            ("B", new() { ["Completed"] = new() { End = true } }));

    private static WorkflowDefinition Define(params (string Name, Dictionary<string, TransitionDefinition> On)[] states) =>
        new()
        {
            Name = "Limits",
            States = states.ToDictionary(state => state.Name, state => new StateDefinition { On = state.On }),
        };
}
