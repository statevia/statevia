using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>
/// 循環で同じ物理 Fork を 2 回訪れたときの合流を、PostgreSQL・API 内 Worker・Engine・投影を通して確かめるシナリオ。
/// </summary>
/// <remarks>
/// <para>2 回目の分岐の展開の Checkpoint は、1 回目の合流の後の待機より後の断面である。
/// 以前はこれを「保存済みの待機より古い断面」とみなして保存を飛ばし、2 回目の合流が起きずに <c>ACTIVE</c> のまま止まった。</para>
/// <para>収束は固定 Sleep ではなく <see cref="ExecutionSettleProbe"/> の poll で待つ。</para>
/// </remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class ExecutionForkRevisitScenarioTests : ScenarioTestBase
{
    private const string ActiveStatus = "ACTIVE";
    private const string CompletedStatus = "COMPLETED";
    private const string JoinStateName = "Join1";
    private const string DecideStateName = "Decide";
    private const string JoinedFact = "Joined";

    private readonly ScenarioDatabaseSeeder _seeder;
    private readonly ScenarioHttpClient _http;

    /// <summary>テストクラスを初期化する。</summary>
    /// <param name="fixture">PostgreSQL コンテナフィクスチャ。</param>
    /// <param name="output">xUnit テスト出力ヘルパー。</param>
    public ExecutionForkRevisitScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _seeder = new ScenarioDatabaseSeeder(fixture.ConnectionString);
        _http = new ScenarioHttpClient(fixture.Factory!);
    }

    /// <summary>
    /// 循環で同じ分岐を 2 回訪れると、訪問ごとに合流して待機へ戻り、<c>Done</c> で終端まで進む。
    /// </summary>
    [SkippableFact]
    public async Task Resume_WhenSameForkVisitedTwice_JoinsEachVisitAndCompletes()
    {
        // Arrange
        SkipIfDockerUnavailable();
        using var arrangement = await ArrangeAsync();
        var started = await StartAsync(arrangement);
        var firstWait = await ExecutionSettleProbe.WaitUntilAsync(
            arrangement.Client,
            started,
            snapshot => snapshot.Waits is [{ NodeName: DecideStateName }],
            "1 回目の合流の後の待機");
        var firstDecideNodeId = Assert.Single(firstWait.Waits).NodeId;

        // Act
        await ResumeAsync(arrangement, started, firstDecideNodeId, "Again");
        var secondWait = await ExecutionSettleProbe.WaitUntilAsync(
            arrangement.Client,
            started,
            snapshot => snapshot.Waits is [{ NodeName: DecideStateName } onlyWait]
                && onlyWait.NodeId != firstDecideNodeId,
            "2 回目の合流の後の待機");
        await ResumeAsync(arrangement, started, Assert.Single(secondWait.Waits).NodeId, "Done");

        // Assert
        Assert.Equal(ActiveStatus, secondWait.Status);
        Assert.Equal(2, secondWait.Nodes.Count(node => node.NodeName == JoinStateName && node.Fact == JoinedFact));
        await ExecutionSettleProbe.WaitUntilAsync(
            arrangement.Client,
            started,
            snapshot => snapshot.Status == CompletedStatus,
            "status=COMPLETED");
    }

    /// <summary>
    /// noop の 2 つの枝を分岐・合流したあと <c>Decide</c> で待ち、<c>Again</c> で分岐へ戻り、<c>Done</c> で終わる定義を返す。
    /// </summary>
    /// <param name="nameSuffix">定義名に付ける一意のサフィックス。</param>
    /// <returns>YAML 文字列。</returns>
    private static string ForkLoopWorkflow(string nameSuffix) => $"""
        workflow:
          name: scenario-fork-revisit-{nameSuffix}
        states:
          Start:
            on:
              Completed:
                next: Split
          Split:
            on:
              Completed:
                fork: [BranchA, BranchB]
          BranchA:
            on:
              Completed:
                next: Join1
          BranchB:
            on:
              Completed:
                next: Join1
          Join1:
            join:
              all: [BranchA, BranchB]
            on:
              Joined:
                next: Decide
          Decide:
            wait:
              events:
                Again: Split
                Done: End
          End:
            on:
              Completed:
                end: true
        """;

    /// <summary>利用者・Project・定義を作り、ログイン済みのクライアントを返す。</summary>
    /// <returns>クライアントと定義の表示 ID。</returns>
    private async Task<Arrangement> ArrangeAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var username = $"forkrevisit-{suffix}";
        var principalId = await _seeder.SeedUserAsync(username, "Password1!");
        var projectId = await _seeder.SeedProjectWithAccessAsync(
            ScenarioTenantIds.DefaultTenantId,
            principalId,
            ProjectAccessRole.Admin);
        var login = await _http.LoginAsync("default", username, "Password1!");
        var client = _http.CreateAuthenticatedClient(login.AccessToken, "default");
        var createResponse = await client.PostAsJsonAsync("/v1/definitions", new
        {
            name = $"scenario-fork-revisit-{suffix}",
            yaml = ForkLoopWorkflow(suffix),
            projectId
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var definition = await createResponse.Content.ReadFromJsonAsync<JsonElement>();
        return new Arrangement(client, definition.GetProperty("displayId").GetString()!);
    }

    /// <summary>実行を開始し、表示 ID を返す。</summary>
    /// <param name="arrangement">クライアントと定義。</param>
    /// <returns>実行の表示 ID。</returns>
    private static async Task<string> StartAsync(Arrangement arrangement)
    {
        using var response = await arrangement.Client.PostAsJsonAsync(
            "/v1/executions",
            new { definitionId = arrangement.DefinitionId, input = (object?)null });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("displayId").GetString()!;
    }

    /// <summary>待機のノードを再開し、受け付けられたことを確かめる。</summary>
    /// <param name="arrangement">クライアントと定義。</param>
    /// <param name="executionId">実行の表示 ID。</param>
    /// <param name="nodeId">待機のノード ID。</param>
    /// <param name="resumeKey">再開のイベント名。</param>
    private static async Task ResumeAsync(Arrangement arrangement, string executionId, string nodeId, string resumeKey)
    {
        using var response = await arrangement.Client.PostAsJsonAsync(
            $"/v1/executions/{executionId}/nodes/{Uri.EscapeDataString(nodeId)}/resume",
            new { resumeKey });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    /// <summary>ログイン済みのクライアントと、作った定義の表示 ID。</summary>
    /// <param name="client">ログイン済みのクライアント。</param>
    /// <param name="definitionId">定義の表示 ID。</param>
    private sealed class Arrangement(HttpClient client, string definitionId) : IDisposable
    {
        /// <summary>ログイン済みのクライアント。</summary>
        public HttpClient Client { get; } = client;

        /// <summary>定義の表示 ID。</summary>
        public string DefinitionId { get; } = definitionId;

        /// <inheritdoc />
        public void Dispose() => Client.Dispose();
    }
}
