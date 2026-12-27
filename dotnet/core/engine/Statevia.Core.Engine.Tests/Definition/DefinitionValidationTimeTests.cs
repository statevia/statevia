using System.Text;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Definition.Validation;
using Xunit;

namespace Statevia.Core.Engine.Tests.Definition;

/// <summary>YAML のサイズの上限（256KB）に近い定義でも、検証が短い時間で終わることのシナリオ。</summary>
/// <remarks>
/// どの形も、全経路や状態の組ごとにグラフをたどる実装では数十秒から終わらない時間になる。
/// 実際は 1 秒前後なので、遅い CI でも誤って失敗しないように制限時間を長めに取る。
/// </remarks>
public class DefinitionValidationTimeTests
{
    private const int MaxYamlBytes = 256 * 1024;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    /// <summary>Join を 2 つずつ層に並べ、各 Join が次の層の 2 つを待つ定義でも、循環なしと短い時間で判定する。</summary>
    [Fact]
    public async Task Validate_DeepJoinLayers_CompletesWithoutCircularJoin()
    {
        // Arrange
        const int layers = 1900;
        var definition = Load(JoinLayers(layers, lastDependency: "start"));

        // Act
        var result = await ValidateWithinLimitAsync(() => Level2Validator.Validate(definition));

        // Assert
        Assert.True(result.IsValid, string.Join("; ", result.Errors.Take(3)));
    }

    /// <summary>多数の枝が同じ長い鎖を通って 1 つの Join に着く定義を、短い時間で CrossBranch として拒否する。</summary>
    [Fact]
    public async Task Validate_ManyBranchesSharingLongChain_FailsCrossBranchInTime()
    {
        // Arrange
        const int branchCount = 3500;
        const int chainLength = 1800;
        var heads = Enumerable.Range(0, branchCount).Select(i => $"b{i}").ToArray();
        var yaml = new StringBuilder("workflow: {name: fan}\nstates:\n").Append(Fork("start", heads));
        yaml.AppendJoin("", heads.Select(head => Next(head, "c0")));
        yaml.AppendJoin("", Enumerable.Range(0, chainLength)
            .Select(i => Next($"c{i}", i + 1 < chainLength ? $"c{i + 1}" : "join")));
        yaml.Append(Join("join", heads));
        var definition = Load(yaml.ToString());

        // Act
        var result = await ValidateWithinLimitAsync(() => DefinitionValidator.Validate(definition));

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.RuleId == "ForkRegion.CrossBranch" && i.StateName == "c0");
    }

    /// <summary>多数の Fork が同じ枝と同じ Join を使う定義を、短い時間で AmbiguousJoin として拒否する。</summary>
    [Fact]
    public async Task Validate_ManyForksSharingOneJoin_FailsAmbiguousJoinInTime()
    {
        // Arrange
        const int forkCount = 4500;
        var forks = Enumerable.Range(0, forkCount).Select(i => $"f{i}").ToArray();
        var yaml = new StringBuilder("workflow: {name: shared}\nstates:\n").Append(Fork("start", forks));
        yaml.AppendJoin("", forks.Select(fork => Fork(fork, ["a", "b"])));
        yaml.Append(Next("a", "join")).Append(Next("b", "join")).Append(Join("join", ["a", "b"]));
        var definition = Load(yaml.ToString());

        // Act
        var result = await ValidateWithinLimitAsync(() => DefinitionValidator.Validate(definition));

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.RuleId == "ForkRegion.AmbiguousJoin" && i.StateName == "join");
    }

    /// <summary>Fork-Join を直列に多数並べた合法な定義を、短い時間で受け入れる。</summary>
    [Fact]
    public async Task Validate_ManySequentialForkJoins_PassesInTime()
    {
        // Arrange
        const int pairCount = 1700;
        var yaml = new StringBuilder("workflow: {name: serial}\nstates:\n");
        yaml.AppendJoin("", Enumerable.Range(0, pairCount).Select(i =>
            Fork($"f{i}", [$"a{i}"])
            + Next($"a{i}", $"j{i}")
            + Join($"j{i}", [$"a{i}"], i + 1 < pairCount ? $"f{i + 1}" : null)));
        var definition = Load(yaml.ToString());

        // Act
        var result = await ValidateWithinLimitAsync(() => DefinitionValidator.Validate(definition));

        // Assert
        Assert.True(result.IsValid, string.Join("; ", result.Errors.Take(3)));
    }

    private static Task<ValidationResult> ValidateWithinLimitAsync(Func<ValidationResult> validate) =>
        Task.Run(validate).WaitAsync(Limit);

    private static WorkflowDefinition Load(string yaml)
    {
        Assert.InRange(Encoding.UTF8.GetByteCount(yaml), 1, MaxYamlBytes);
        return new StateWorkflowDefinitionLoader().Load(yaml);
    }

    private static string JoinLayers(int layers, string lastDependency)
    {
        var names = Enumerable.Range(0, layers).SelectMany(i => new[] { $"a{i}", $"b{i}" }).ToArray();
        var yaml = new StringBuilder("workflow: {name: layers}\nstates:\n").Append(Fork("start", names));
        yaml.AppendJoin("", Enumerable.Range(0, layers).Select(i =>
        {
            string[] dependencies = i + 1 < layers ? [$"a{i + 1}", $"b{i + 1}"] : [lastDependency];
            return Join($"a{i}", dependencies) + Join($"b{i}", dependencies);
        }));
        return yaml.ToString();
    }

    private static string Next(string name, string next) =>
        $"  {name}: {{on: {{Completed: {{next: {next}}}}}}}\n";

    private static string Fork(string name, string[] branches) =>
        $"  {name}: {{on: {{Completed: {{fork: [{string.Join(",", branches)}]}}}}}}\n";

    private static string Join(string name, string[] all, string? next = null) =>
        $"  {name}: {{join: {{all: [{string.Join(",", all)}]}}, on: {{Joined: {{{(next is null ? "end: true" : $"next: {next}")}}}}}}}\n";
}
