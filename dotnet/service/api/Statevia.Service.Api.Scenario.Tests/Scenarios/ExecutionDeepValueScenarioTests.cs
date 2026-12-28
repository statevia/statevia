using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>
/// 実行時に深くなりすぎた値を作る実行が、Action を繰り返さず、理由の分かる失敗で終わることを、PostgreSQL・API 内 Worker・Engine・投影を通して確かめるシナリオ。
/// </summary>
/// <remarks>
/// 以前は実行の記録を JSON に書けず、開始の work item が上限まで再試行されて Action がやり直されるか、
/// Fork の親が合流で失敗して work item の無い <c>ACTIVE</c> のまま残った。
/// </remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class ExecutionDeepValueScenarioTests : ScenarioTestBase
{
    private const string TooDeepCode = "execution.value.too_deep";

    private readonly ScenarioDatabaseSeeder _seeder;
    private readonly ScenarioHttpClient _http;

    /// <summary>テストクラスを初期化する。</summary>
    /// <param name="fixture">PostgreSQL コンテナフィクスチャ。</param>
    /// <param name="output">xUnit テスト出力ヘルパー。</param>
    public ExecutionDeepValueScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _seeder = new ScenarioDatabaseSeeder(fixture.ConnectionString);
        _http = new ScenarioHttpClient(fixture.Factory!);
    }

    /// <summary>直列の状態で input が深くなりすぎると、その状態のノードが失敗理由を持ち、実行は再試行されずに FAILED になる。</summary>
    [SkippableFact]
    public async Task SequentialStates_WhenInputTooDeep_FailsWithReason()
    {
        // Arrange
        SkipIfDockerUnavailable();

        // Act
        var run = await RunUntilTerminalAsync(SequentialWorkflow);

        // Assert
        Assert.Equal("FAILED", run.Snapshot.Status);
        Assert.Equal((TooDeepCode, 1), (await ReadFailureCodeAsync(run, "C"), run.Snapshot.Nodes.Count(node => node.NodeName == "A")));
    }

    /// <summary>Fork の枝の中で input が深くなりすぎると、枝が失敗し、親も ACTIVE のまま残らず FAILED になる。</summary>
    [SkippableFact]
    public async Task ForkBranch_WhenInputTooDeep_FailsParent()
    {
        // Arrange
        SkipIfDockerUnavailable();

        // Act
        var run = await RunUntilTerminalAsync(suffix => ForkWorkflow(suffix, innerSegments: 30, outerSegments: 30));

        // Assert
        Assert.Equal("FAILED", run.Snapshot.Status);
        Assert.Equal(TooDeepCode, await ReadFailureCodeAsync(run, "L2"));
    }

    /// <summary>枝の output は上限ちょうどでも、合流の input が枝の名前で 1 段深くなって上限を超えると、親が FAILED になる。</summary>
    [SkippableFact]
    public async Task Join_WhenBranchNameMakesInputTooDeep_FailsParent()
    {
        // Arrange
        SkipIfDockerUnavailable();

        // Act
        var run = await RunUntilTerminalAsync(suffix => ForkWorkflow(suffix, innerSegments: 29, outerSegments: 29));

        // Assert
        Assert.Equal("FAILED", run.Snapshot.Status);
        Assert.Equal(TooDeepCode, await ReadFailureCodeAsync(run, "Join1"));
    }

    /// <summary>分岐先の input が深すぎると、枝を始めずに FAILED になり、理由は分岐先のノードに残る。</summary>
    [SkippableFact]
    public async Task ForkBranchHead_WhenInputTooDeep_FailsWithoutStartingBranches()
    {
        // Arrange
        SkipIfDockerUnavailable();

        // Act
        var run = await RunUntilTerminalAsync(suffix => ForkWorkflow(suffix, innerSegments: 1, outerSegments: 1)
            .ReplaceLineEndings("\n")
            .Replace("  Start:\n", $"  Start:\n    input: {{ {Segments(30)}: x }}\n", StringComparison.Ordinal)
            .Replace("{ a: x }", $"{{ {Segments(30)}: $.states.Start.output }}", StringComparison.Ordinal));

        // Assert
        Assert.Equal("FAILED", run.Snapshot.Status);
        Assert.Equal(TooDeepCode, await ReadFailureCodeAsync(run, "L"));
    }

    /// <summary>合流の input が上限ちょうどなら、合流して COMPLETED になる。</summary>
    [SkippableFact]
    public async Task Join_WhenInputAtMaxDepth_Completes()
    {
        // Arrange
        SkipIfDockerUnavailable();

        // Act
        var run = await RunUntilTerminalAsync(suffix => ForkWorkflow(suffix, innerSegments: 28, outerSegments: 29));

        // Assert
        Assert.Equal("COMPLETED", run.Snapshot.Status);
    }

    private static string Segments(int count) => string.Join('.', Enumerable.Repeat("a", count));

    private static string SequentialWorkflow(string suffix) => $$"""
        workflow:
          name: scenario-deep-sequential-{{suffix}}
        states:
          A:
            input: { {{Segments(25)}}: x }
            on: { Completed: { next: B } }
          B:
            input: { {{Segments(25)}}: $.states.A.output }
            on: { Completed: { next: C } }
          C:
            input: { {{Segments(25)}}: $.states.B.output }
            on: { Completed: { end: true } }
        """;

    private static string ForkWorkflow(string suffix, int innerSegments, int outerSegments) => $$"""
        workflow:
          name: scenario-deep-fork-{{suffix}}
        states:
          Start:
            on: { Completed: { fork: [L, R] } }
          L:
            input: { {{Segments(innerSegments)}}: x }
            on: { Completed: { next: L2 } }
          L2:
            input: { {{Segments(outerSegments)}}: $.states.L.output }
            on: { Completed: { next: Join1 } }
          R:
            on: { Completed: { next: Join1 } }
          Join1:
            join: { all: [L, R] }
            on: { Joined: { next: End } }
          End:
            on: { Completed: { end: true } }
        """;

    /// <summary>定義を作って実行し、終端になるまで待つ。</summary>
    private async Task<FinishedRun> RunUntilTerminalAsync(Func<string, string> yamlFactory)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var username = $"deepvalue-{suffix}";
        var principalId = await _seeder.SeedUserAsync(username, "Password1!");
        var projectId = await _seeder.SeedProjectWithAccessAsync(
            ScenarioTenantIds.DefaultTenantId,
            principalId,
            ProjectAccessRole.Admin);
        var login = await _http.LoginAsync("default", username, "Password1!");
        var client = _http.CreateAuthenticatedClient(login.AccessToken, "default");
        using var created = await client.PostAsJsonAsync(
            "/v1/definitions",
            new { name = $"scenario-deep-{suffix}", yaml = yamlFactory(suffix), projectId });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var definition = await created.Content.ReadFromJsonAsync<JsonElement>();
        using var started = await client.PostAsJsonAsync(
            "/v1/executions",
            new { definitionId = definition.GetProperty("displayId").GetString(), input = (object?)null });
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var execution = await started.Content.ReadFromJsonAsync<JsonElement>();
        var displayId = execution.GetProperty("displayId").GetString()!;
        var snapshot = await ExecutionSettleProbe.WaitUntilAsync(
            client,
            displayId,
            observed => observed.Status is "COMPLETED" or "FAILED" or "CANCELED",
            "終端");
        return new FinishedRun(client, displayId, snapshot);
    }

    /// <summary>実行グラフから、状態のノードの失敗理由の公開コードを読む。</summary>
    private static async Task<string?> ReadFailureCodeAsync(FinishedRun run, string stateName)
    {
        using var graph = await run.Client.GetFromJsonAsync<JsonDocument>(
            $"/v1/executions/{Uri.EscapeDataString(run.DisplayId)}/graph");
        return graph!.RootElement.GetProperty("nodes").EnumerateArray()
            .Where(node => node.GetProperty("nodeName").GetString() == stateName)
            .Select(node => node.TryGetProperty("failure", out var failure) ? failure.GetProperty("code").GetString() : null)
            .Single();
    }

    /// <summary>終端になった実行。</summary>
    private sealed record FinishedRun(HttpClient Client, string DisplayId, ExecutionSnapshot Snapshot);
}
