using System.Text;
using Statevia.Core.Engine.Definition;
using Statevia.Service.Api.Application.Definition;

namespace Statevia.Service.Api.Tests.Application.Definition;

/// <summary>YAML のサイズの上限（256KB）に近い nodes 形式の定義でも、読み込みが短い時間で終わることのシナリオ。</summary>
/// <remarks>
/// どの形も、Join ごとに全 Fork の枝をたどり直す実装では数十秒から数分以上かかる。
/// 実際は 1 秒前後なので、遅い CI でも誤って失敗しないように制限時間を長めに取る。
/// </remarks>
public sealed class NodesWorkflowDefinitionLoaderTimeTests
{
    private const int MaxYamlBytes = 256 * 1024;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <summary>Fork-Join を深く入れ子にした定義を、枝の順序によらず短い時間で読み込み、各 Join を同じ段の Fork に対応させる。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Load_DeeplyNestedForkJoins_ResolvesEachJoinInTime(bool innerForkFirst)
    {
        // Arrange
        const int depth = 1700;
        string[] Branches(int i) => innerForkFirst ? [InnerHead(i, depth), $"a{i}"] : [$"a{i}", InnerHead(i, depth)];
        var nodes = new StringBuilder();
        nodes.AppendJoin("", Enumerable.Range(0, depth).Select(i =>
            Fork($"f{i}", Branches(i)) + Step($"a{i}", $"j{i}") + Join($"j{i}", i == 0 ? "e" : $"j{i - 1}")));
        nodes.Append(Step("z", $"j{depth - 1}"));

        // Act
        var definition = await LoadWithinLimitAsync("f0", nodes);

        // Assert
        Assert.All(
            Enumerable.Range(0, depth),
            i => Assert.Equal(Branches(i), definition.States[$"j{i}"].Join!.All));
    }

    /// <summary>Fork-Join を直列に多数並べた定義を短い時間で読み込む。</summary>
    [Fact]
    public async Task Load_ManySequentialForkJoins_ResolvesEachJoinInTime()
    {
        // Arrange
        const int pairCount = 1300;
        var nodes = new StringBuilder();
        nodes.AppendJoin("", Enumerable.Range(0, pairCount).Select(i =>
            Fork($"f{i}", $"a{i}", $"b{i}")
            + Step($"a{i}", $"j{i}")
            + Step($"b{i}", $"j{i}")
            + Join($"j{i}", i + 1 < pairCount ? $"f{i + 1}" : "e")));

        // Act
        var definition = await LoadWithinLimitAsync("f0", nodes);

        // Assert
        Assert.All(
            Enumerable.Range(0, pairCount),
            i => Assert.Equal([$"a{i}", $"b{i}"], definition.States[$"j{i}"].Join!.All));
    }

    /// <summary>多数の Fork が同じ長い鎖を通って 1 つの Join に着く定義を、短い時間で拒否する。</summary>
    [Fact]
    public async Task Load_ManyForksSharingLongChain_FailsMultipleForksInTime()
    {
        // Arrange
        const int forkCount = 1500;
        const int chainLength = 1500;
        var nodes = new StringBuilder(Wait("w", Enumerable.Range(0, forkCount).Select(i => $"f{i}")));
        nodes.AppendJoin("", Enumerable.Range(0, forkCount).Select(i => Fork($"f{i}", $"h{i}", "c0") + Step($"h{i}", "c0")));
        nodes.AppendJoin("", Enumerable.Range(0, chainLength).Select(i => Step($"c{i}", i + 1 < chainLength ? $"c{i + 1}" : "j")));
        nodes.Append(Join("j", "e"));

        // Act
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => LoadWithinLimitAsync("w", nodes));

        // Assert
        Assert.StartsWith("Join 'j' matches multiple forks (f0, f1, ", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>Fork だけが数千段つながる定義でも、スタックを使い切らずに短い時間で読み込む。</summary>
    [Fact]
    public async Task Load_ThousandsOfChainedForks_DoesNotExhaustStack()
    {
        // Arrange
        const int forkCount = 5000;
        var nodes = new StringBuilder();
        nodes.AppendJoin("", Enumerable.Range(0, forkCount).Select(i => Fork($"f{i}", "z", i + 1 < forkCount ? $"f{i + 1}" : "z")));
        nodes.Append(Step("z", "j")).Append(Join("j", "e"));

        // Act
        var definition = await LoadWithinLimitAsync("f0", nodes);

        // Assert
        Assert.Equal(["z", "z"], definition.States["j"].Join!.All);
    }

    /// <summary>多数の Fork が、行き先の違う内側の Fork の並びを枝ごとにたどり直す定義を、短い時間で拒否する。</summary>
    [Fact]
    public async Task Load_ManyForksOverManyInnerForks_FailsMultipleForksInTime()
    {
        // Arrange
        const int innerCount = 900;
        const int outerCount = 1800;
        var nodes = new StringBuilder(Wait("w", Enumerable.Range(0, outerCount).Select(i => $"o{i}")));
        nodes.Append(Wait("v", Enumerable.Range(0, innerCount).Select(i => $"f{i}")));
        nodes.AppendJoin("", Enumerable.Range(0, outerCount).Select(i => Fork($"o{i}", "v", "v")));
        nodes.AppendJoin("", Enumerable.Range(0, innerCount).Select(i =>
            Fork($"f{i}", $"b{i}", $"b{i}") + Step($"b{i}", $"j{i}") + Join($"j{i}", i + 1 < innerCount ? $"j{i + 1}" : "e")));

        // Act
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => LoadWithinLimitAsync("w", nodes));

        // Assert
        Assert.StartsWith("Join 'j1' matches multiple forks (o0, o1, ", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>行き来できる長い鎖の入口の側からだけ Join に着く定義を、短い時間で読み込む。供給が 1 回の反復で 1 段しか伝わらない形。</summary>
    [Fact]
    public async Task Load_LongCyclicBranch_ResolvesJoinInTime()
    {
        // Arrange
        const int length = 4000;
        var nodes = new StringBuilder(Fork("f", "x0", "a")).Append(Step("a", "j")).Append(Join("j", "e"));
        nodes.AppendJoin("", Enumerable.Range(0, length).Select(i =>
            Wait($"x{i}", new[] { i == 0 ? "j" : $"x{i - 1}", i + 1 < length ? $"x{i + 1}" : "x1" })));

        // Act
        var definition = await LoadWithinLimitAsync("f", nodes);

        // Assert
        Assert.Equal(["x0", "a"], definition.States["j"].Join!.All);
    }

    private static Task<WorkflowDefinition> LoadWithinLimitAsync(string first, StringBuilder nodes)
    {
        var yaml = $"version: 1\nworkflow: {{name: large}}\nnodes:\n- {{name: s, type: start, next: {first}}}\n{nodes}- {{name: e, type: end}}\n";
        Assert.InRange(Encoding.UTF8.GetByteCount(yaml), 1, MaxYamlBytes);
        return Task.Run(() => new NodesWorkflowDefinitionLoader().Load(yaml)).WaitAsync(Limit);
    }

    private static string InnerHead(int level, int depth) => level + 1 < depth ? $"f{level + 1}" : "z";

    private static string Step(string name, string next) => $"- {{name: {name}, type: action, action: x, next: {next}}}\n";

    private static string Join(string name, string next) => $"- {{name: {name}, type: join, next: {next}}}\n";

    private static string Fork(string name, params string[] branches) =>
        $"- {{name: {name}, type: fork, branches: [{string.Join(",", branches)}]}}\n";

    private static string Wait(string name, IEnumerable<string> targets) =>
        $"- {{name: {name}, type: wait, events: {{{string.Join(",", targets.Select((target, i) => $"k{i}: {target}"))}}}}}\n";
}
