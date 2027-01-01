using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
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
        var started = (await StartAsync(arrangement)).DisplayId;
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
                && onlyWait.NodeId != firstDecideNodeId
                && snapshot.Nodes.Count(node => node.NodeName == JoinStateName && node.Fact == JoinedFact) == 2,
            "2 回目の合流の後の待機");
        await ResumeAsync(arrangement, started, Assert.Single(secondWait.Waits).NodeId, "Done");

        // Assert
        Assert.Equal(ActiveStatus, secondWait.Status);
        await ExecutionSettleProbe.WaitUntilAsync(
            arrangement.Client,
            started,
            snapshot => snapshot.Status == CompletedStatus,
            "status=COMPLETED");
    }

    /// <summary>
    /// <c>noop</c> だけの循環で待機の再開を繰り返しても、再開のたびに次の待機へ着き、最後のグラフに閉じていないノードが残らない。
    /// </summary>
    /// <remarks>再開の後に Engine の進みを待たないので、保存と投影の順序だけで崩れないことを、回数を重ねて確かめる。</remarks>
    [SkippableFact]
    public async Task Resume_WhenRepeated_LeavesNoOpenNode()
    {
        // Arrange
        SkipIfDockerUnavailable();
        const int visits = 10;
        using var arrangement = await ArrangeAsync();
        var started = await StartAsync(arrangement);
        var waitNodeId = await WaitForPersistedWaitAsync(started.ExecutionId, previousNodeId: null);

        // Act
        for (var visit = 1; visit < visits; visit++)
        {
            await ResumeAsync(arrangement, started.DisplayId, waitNodeId, "Again");
            waitNodeId = await WaitForPersistedWaitAsync(started.ExecutionId, waitNodeId);
        }

        await ResumeAsync(arrangement, started.DisplayId, waitNodeId, "Done");
        var completed = await ExecutionSettleProbe.WaitUntilAsync(
            arrangement.Client,
            started.DisplayId,
            snapshot => snapshot.Status == CompletedStatus,
            "status=COMPLETED");

        // Assert
        Assert.Equal(visits, completed.Nodes.Count(node => node.NodeName == DecideStateName));
        Assert.DoesNotContain(completed.Nodes, node => string.IsNullOrEmpty(node.Fact));
    }

    /// <summary>
    /// グラフの書き込みが失敗し続けても、分岐・合流・待機・再開は進み、実行は終端になる。
    /// </summary>
    /// <remarks>グラフの更新を、データベースのトリガーですべて失敗させる。</remarks>
    [SkippableFact]
    public async Task Resume_WhenGraphWritesFail_StillCompletes()
    {
        // Arrange
        SkipIfDockerUnavailable();
        using var arrangement = await ArrangeAsync();
        await using var db = CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION scenario_reject_graph() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RAISE EXCEPTION ''graph write rejected by scenario''; END';
            CREATE TRIGGER scenario_reject_graph BEFORE UPDATE ON execution_graph_snapshots
            FOR EACH ROW EXECUTE FUNCTION scenario_reject_graph();
            """);
        try
        {
            // Act
            var started = await StartAsync(arrangement);
            var firstWaitNodeId = await WaitForPersistedWaitAsync(started.ExecutionId, previousNodeId: null);
            await ResumeAsync(arrangement, started.DisplayId, firstWaitNodeId, "Again");
            var secondWaitNodeId = await WaitForPersistedWaitAsync(started.ExecutionId, firstWaitNodeId);
            await ResumeAsync(arrangement, started.DisplayId, secondWaitNodeId, "Done");
            var completed = await ExecutionSettleProbe.WaitUntilAsync(
                arrangement.Client,
                started.DisplayId,
                snapshot => snapshot.Status == CompletedStatus,
                "status=COMPLETED",
                acceptLaggingGraph: true);

            // Assert
            Assert.False(completed.GraphUpToDate);
            Assert.Empty(completed.Nodes);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("""
                DROP TRIGGER scenario_reject_graph ON execution_graph_snapshots;
                DROP FUNCTION scenario_reject_graph();
                """);
        }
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

    /// <summary>実行を開始し、表示 ID と実行 ID を返す。</summary>
    /// <param name="arrangement">クライアントと定義。</param>
    /// <returns>実行の表示 ID と実行 ID。</returns>
    private static async Task<(string DisplayId, Guid ExecutionId)> StartAsync(Arrangement arrangement)
    {
        using var response = await arrangement.Client.PostAsJsonAsync(
            "/v1/executions",
            new { definitionId = arrangement.DefinitionId, input = (object?)null });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("displayId").GetString()!, body.GetProperty("resourceId").GetGuid());
    }

    /// <summary>グラフを読まずに、永続化された待機（<c>execution_waits</c>）が新しいノードで 1 件になるのを待ち、そのノード ID を返す。</summary>
    private async Task<string> WaitForPersistedWaitAsync(Guid executionId, string? previousNodeId)
    {
        var deadline = DateTime.UtcNow + ExecutionSettleProbe.DefaultTimeout;
        while (DateTime.UtcNow < deadline)
        {
            await using var db = CreateDbContext();
            var nodeIds = await db.ExecutionWaits.IgnoreQueryFilters().AsNoTracking()
                .Where(wait => wait.ExecutionId == executionId)
                .Select(wait => wait.NodeId)
                .ToListAsync();
            if (nodeIds is [var nodeId] && nodeId != previousNodeId)
                return nodeId;

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        throw new TimeoutException($"待機が保存されなかった: {executionId:D}");
    }

    private CoreDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<CoreDbContext>().UseNpgsql(Fixture.ConnectionString).Options);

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
