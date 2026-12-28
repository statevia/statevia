using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Statevia.Core.Application.Contracts.Services;
using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>
/// 物理 Fork の子の完了（<c>child.completed</c>）を受けた親の合流を、PostgreSQL・API 内 Worker・Engine・投影を通して確かめるシナリオ。
/// </summary>
/// <remarks>
/// <para>合流が済んだかは、投影ではなく Checkpoint から載せた Engine の実行グラフで判定する。
/// 合流の後の Action の途中で Worker が止まると、投影だけが合流済みになり、Checkpoint は合流の前の断面のまま残る。
/// テストの中で Worker を止められないので、その状態（投影の Join を Joined にした親）を DB に作って確かめる。</para>
/// <para>収束は固定 Sleep ではなく <see cref="ExecutionSettleProbe"/> の poll で待つ。</para>
/// </remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class ExecutionForkJoinResumeScenarioTests : ScenarioTestBase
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
    public ExecutionForkJoinResumeScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _seeder = new ScenarioDatabaseSeeder(fixture.ConnectionString);
        _http = new ScenarioHttpClient(fixture.Factory!);
    }

    /// <summary>
    /// 投影では合流済みでも、Checkpoint が合流の前なら、最後の子の完了で合流からやり直し、実行は終端まで進む。
    /// 合流の後の Action の途中で止まった Worker を引き継いだ場面の再現（以前は何もせずに終え、<c>ACTIVE</c> のまま取り残された）。
    /// </summary>
    [SkippableFact]
    public async Task ChildCompleted_WhenProjectionAheadOfCheckpoint_RedoesJoinAndCompletes()
    {
        // Arrange
        SkipIfDockerUnavailable();
        using var arrangement = await ArrangeAsync(ForkTwoWaitsWorkflow);
        var started = await StartAsync(arrangement);
        await ExecutionSettleProbe.WaitUntilAsync(
            arrangement.Client, started.DisplayId, snapshot => snapshot.Waits.Count == 2, "子の待機が 2 件");
        await PublishEventAsync(arrangement, started.DisplayId, "GoA");
        await ExecutionSettleProbe.WaitUntilAsync(
            arrangement.Client, started.DisplayId, snapshot => snapshot.Waits.Count == 1, "子の待機が 1 件");
        Assert.Equal(0, await WaitForNoOutstandingWorkItemsAsync(started.ResourceId));
        await MarkProjectionJoinedAsync(started.ResourceId);

        // Act
        await PublishEventAsync(arrangement, started.DisplayId, "GoB");

        // Assert
        var settled = await ExecutionSettleProbe.WaitUntilAsync(
            arrangement.Client,
            started.DisplayId,
            snapshot => snapshot.Status == CompletedStatus,
            "status=COMPLETED");
        Assert.Contains(settled.Nodes, node => node.NodeName == JoinStateName && node.Fact == JoinedFact);
        Assert.Equal(0, await WaitForNoOutstandingWorkItemsAsync(started.ResourceId));
    }

    /// <summary>
    /// 終端のグラフの投影が失敗し続けても、子の終端が親へ届いて合流し、親も終端になる。終端の Checkpoint は残り、
    /// 投影が動けるようになったら最後のグラフを書いて消える。
    /// </summary>
    [SkippableFact]
    public async Task TerminalRecording_WhenProjectionKeepsFailing_StillCompletesChildrenAndParent()
    {
        // Arrange
        SkipIfDockerUnavailable();
        using var arrangement = await ArrangeAsync(ForkTwoWaitsWorkflow);
        var started = await StartAsync(arrangement);
        await ExecutionSettleProbe.WaitUntilAsync(
            arrangement.Client, started.DisplayId, snapshot => snapshot.Waits.Count == 2, "子の待機が 2 件");
        Guid[] family = [started.ResourceId, .. await ReadChildExecutionIdsAsync(started.ResourceId)];
        IReadOnlyList<(string Status, bool HasCheckpoint)> whileFailing;

        // Act
        await using (await FailTerminalGraphWritesAsync(family))
        {
            await PublishEventAsync(arrangement, started.DisplayId, "GoA");
            await PublishEventAsync(arrangement, started.DisplayId, "GoB");
            await ExecutionSettleProbe.WaitUntilAsync(
                arrangement.Client, started.DisplayId, snapshot => snapshot.Status == CompletedStatus, "status=COMPLETED",
            acceptLaggingGraph: true);
            Assert.Equal(0, await WaitForNoOutstandingWorkItemsAsync(started.ResourceId));
            whileFailing = await ReadTerminalStateAsync(family);
        }

        await ProjectAsync(family);

        // Assert
        Assert.Equal(3, family.Length);
        Assert.All(whileFailing, state => Assert.Equal((ExecutionProjectionStatuses.Completed, true), state));
        Assert.All(
            await ReadTerminalStateAsync(family),
            state => Assert.Equal((ExecutionProjectionStatuses.Completed, false), state));
        var settled = await ExecutionSettleProbe.ObserveAsync(arrangement.Client, started.DisplayId);
        Assert.Contains(settled.Nodes, node => node.NodeName == JoinStateName && node.Fact == JoinedFact);
    }

    /// <summary>
    /// 合流の後に待機まで進んだ親へ <c>child.completed</c> が届き直しても、合流と待機は二重にならない。
    /// </summary>
    [SkippableFact]
    public async Task ChildCompleted_WhenRedeliveredAfterJoinReachedWait_DoesNotRepeatJoinOrWait()
    {
        // Arrange
        SkipIfDockerUnavailable();
        using var arrangement = await ArrangeAsync(ForkNoopThenDecideWorkflow);
        var started = await StartAsync(arrangement);
        var waiting = await ExecutionSettleProbe.WaitUntilAsync(
            arrangement.Client,
            started.DisplayId,
            snapshot => snapshot.Waits is [{ NodeName: DecideStateName }],
            "合流の後の待機が 1 件");
        var decideNodeId = Assert.Single(waiting.Waits).NodeId;
        var forkNodeId = await ReadForkNodeIdAsync(started.ResourceId);

        // Act
        await EnqueueChildCompletedAsync(started.ResourceId, forkNodeId);
        Assert.Equal(0, await WaitForNoOutstandingWorkItemsAsync(started.ResourceId));

        // Assert
        var after = await ExecutionSettleProbe.ObserveAsync(arrangement.Client, started.DisplayId);
        Assert.Equal(ActiveStatus, after.Status);
        Assert.Equal(decideNodeId, Assert.Single(after.Waits).NodeId);
        Assert.Single(after.Nodes, node => node.NodeName == JoinStateName);
        Assert.Single(after.Nodes, node => node.NodeName == DecideStateName);
    }

    /// <summary>
    /// 子の終わりを待つ親を recovery で載せ直しても、Worker は所有を握り続けずに降ろし、後の子の完了で合流して終わる。
    /// </summary>
    /// <remarks>載せたまま残すと、recovery の work item が無進捗の上限（既定 10 分）まで終わらず、合流も進まない。</remarks>
    [SkippableFact]
    public async Task Recovery_WhenParentWaitsForChildren_ReleasesParentAndJoinsLater()
    {
        // Arrange
        SkipIfDockerUnavailable();
        using var arrangement = await ArrangeAsync(ForkTwoWaitsWorkflow);
        var started = await StartAsync(arrangement);
        await ExecutionSettleProbe.WaitUntilAsync(
            arrangement.Client, started.DisplayId, snapshot => snapshot.Waits.Count == 2, "子の待機が 2 件");
        Assert.Equal(0, await WaitForNoOutstandingWorkItemsAsync(started.ResourceId));

        // Act
        await EnqueueRecoveryAsync(started.ResourceId);
        var outstandingAfterRecovery = await WaitForNoOutstandingWorkItemsAsync(started.ResourceId);
        await PublishEventAsync(arrangement, started.DisplayId, "GoA");
        await PublishEventAsync(arrangement, started.DisplayId, "GoB");

        // Assert
        Assert.Equal(0, outstandingAfterRecovery);
        var settled = await ExecutionSettleProbe.WaitUntilAsync(
            arrangement.Client, started.DisplayId, snapshot => snapshot.Status == CompletedStatus, "status=COMPLETED");
        Assert.Single(settled.Nodes, node => node.NodeName == JoinStateName);
    }

    /// <summary>
    /// 分岐した 2 つの枝が別々のイベント（<c>GoA</c> / <c>GoB</c>）を待ち、両方が届いたら合流して終わる定義を返す。
    /// </summary>
    /// <param name="nameSuffix">定義名に付ける一意のサフィックス。</param>
    /// <returns>YAML 文字列。</returns>
    private static string ForkTwoWaitsWorkflow(string nameSuffix) => $"""
        workflow:
          name: scenario-fork-join-resume-{nameSuffix}
        states:
          Start:
            on:
              Completed:
                fork: [AskA, AskB]
          AskA:
            wait:
              events:
                GoA: Join1
          AskB:
            wait:
              events:
                GoB: Join1
          Join1:
            join:
              all: [AskA, AskB]
            on:
              Joined:
                next: End
          End:
            on:
              Completed:
                end: true
        """;

    /// <summary>
    /// noop の 2 つの枝を分岐・合流したあと <c>Decide</c> で待ち、<c>Done</c> で終わる定義を返す。
    /// </summary>
    /// <param name="nameSuffix">定義名に付ける一意のサフィックス。</param>
    /// <returns>YAML 文字列。</returns>
    private static string ForkNoopThenDecideWorkflow(string nameSuffix) => $"""
        workflow:
          name: scenario-fork-join-decide-{nameSuffix}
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
                Done: End
          End:
            on:
              Completed:
                end: true
        """;

    /// <summary>破棄するまで、指定した実行の終端の後のグラフの書き込みを、DB のトリガーで失敗させる。</summary>
    private async Task<IAsyncDisposable> FailTerminalGraphWritesAsync(IReadOnlyList<Guid> executionIds)
    {
        var name = $"fail_terminal_graph_{Guid.NewGuid():N}";
        var ids = string.Join(", ", executionIds.Select(id => $"'{id:D}'"));
        await ExecuteSqlAsync($"""
            CREATE FUNCTION {name}() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF NEW.execution_id IN ({ids}) AND EXISTS (
                SELECT 1 FROM executions e WHERE e.execution_id = NEW.execution_id AND e.status <> 'Running') THEN
                RAISE EXCEPTION 'injected projection failure';
              END IF;
              RETURN NEW;
            END $$;
            CREATE TRIGGER {name} BEFORE UPDATE ON execution_graph_snapshots FOR EACH ROW EXECUTE FUNCTION {name}();
            """);
        return new SqlCleanup(() => ExecuteSqlAsync($"DROP FUNCTION {name}() CASCADE"));
    }

    private async Task ExecuteSqlAsync(string sql)
    {
        await using var context = CreateDbContext();
        await context.Database.ExecuteSqlRawAsync(sql);
    }

    private async Task<IReadOnlyList<Guid>> ReadChildExecutionIdsAsync(Guid parentExecutionId)
    {
        await using var context = CreateDbContext();
        return await context.ExecutionBranches
            .IgnoreQueryFilters()
            .Where(row => row.ParentExecutionId == parentExecutionId)
            .Select(row => row.ExecutionId)
            .ToListAsync();
    }

    private async Task<IReadOnlyList<(string Status, bool HasCheckpoint)>> ReadTerminalStateAsync(IReadOnlyList<Guid> executionIds)
    {
        await using var context = CreateDbContext();
        var states = await context.Executions
            .IgnoreQueryFilters()
            .Where(row => executionIds.Contains(row.ExecutionId))
            .Select(row => new
            {
                row.Status,
                HasCheckpoint = context.ExecutionCheckpoints.Any(c => c.ExecutionId == row.ExecutionId)
            })
            .ToListAsync();
        return [.. states.Select(state => (state.Status, state.HasCheckpoint))];
    }

    /// <summary>失敗の後の待ち時間を待たずに、投影をもう一度動かす。</summary>
    private async Task ProjectAsync(IReadOnlyList<Guid> executionIds)
    {
        using var scope = Fixture.Factory!.Services.CreateScope();
        var executions = scope.ServiceProvider.GetRequiredService<IExecutionService>();
        foreach (var executionId in executionIds)
            await executions.UpdateProjectionAsync(executionId, CancellationToken.None);
    }

    private CoreDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<CoreDbContext>().UseNpgsql(Fixture.ConnectionString).Options);

    /// <summary>破棄のときに後始末の SQL を流す。</summary>
    private sealed class SqlCleanup(Func<Task> cleanup) : IAsyncDisposable
    {
        /// <inheritdoc />
        public ValueTask DisposeAsync() => new(cleanup());
    }

    /// <summary>
    /// 親の投影のグラフに、分岐より後の時刻で Joined の Join ノードを足す。
    /// 合流の後の Action の途中で止まったときの「投影だけが合流済み」の状態を作る。
    /// </summary>
    /// <param name="executionId">親の実行 ID。</param>
    private async Task MarkProjectionJoinedAsync(Guid executionId)
    {
        using var scope = Fixture.Factory!.Services.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<CoreDbContext>>();
        await using var context = await dbFactory.CreateDbContextAsync();
        var snapshot = await context.ExecutionGraphSnapshots.SingleAsync(row => row.ExecutionId == executionId);
        var graph = JsonNode.Parse(snapshot.GraphJson)!.AsObject();
        var joinedAt = DateTime.UtcNow.ToString("O");
        graph["nodes"]!.AsArray().Add(new JsonObject
        {
            ["nodeId"] = $"injected-join-{Guid.NewGuid():N}",
            ["nodeName"] = JoinStateName,
            ["nodeType"] = "Join",
            ["startedAt"] = joinedAt,
            ["completedAt"] = joinedAt,
            ["fact"] = JoinedFact
        });
        snapshot.GraphJson = graph.ToJsonString();
        await context.SaveChangesAsync();
    }

    /// <summary>親の分岐の行から、Fork に到達したノードの ID を読む。</summary>
    /// <param name="executionId">親の実行 ID。</param>
    /// <returns>Fork 到達ノードの ID。</returns>
    private async Task<string> ReadForkNodeIdAsync(Guid executionId)
    {
        using var scope = Fixture.Factory!.Services.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<CoreDbContext>>();
        await using var context = await dbFactory.CreateDbContextAsync();
        return await context.ExecutionBranches
            .Where(row => row.ParentExecutionId == executionId)
            .Select(row => row.ForkNodeId)
            .Distinct()
            .SingleAsync();
    }

    /// <summary>子の完了の通知（<c>child.completed</c> の Resume）を、親へもう一度積む。</summary>
    /// <param name="executionId">親の実行 ID。</param>
    /// <param name="forkNodeId">Fork 到達ノードの ID。</param>
    private Task EnqueueChildCompletedAsync(Guid executionId, string forkNodeId) =>
        EnqueueResumeAsync(
            executionId,
            new ExecutionResumeWorkItemPayload(
                ExecutionResumeWorkItemModes.Event,
                forkNodeId,
                ExecutionWaitEventNames.ChildCompleted));

    /// <summary>所有の期限切れの後と同じ、recovery の Resume を積む。</summary>
    /// <param name="executionId">実行 ID。</param>
    private Task EnqueueRecoveryAsync(Guid executionId) =>
        EnqueueResumeAsync(executionId, new ExecutionResumeWorkItemPayload(ExecutionResumeWorkItemModes.Recovery));

    /// <summary>Resume の work item を積む。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="payload">Resume の内容。</param>
    private async Task EnqueueResumeAsync(Guid executionId, ExecutionResumeWorkItemPayload payload)
    {
        using var scope = Fixture.Factory!.Services.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<CoreDbContext>>();
        await using var context = await dbFactory.CreateDbContextAsync();
        var now = DateTime.UtcNow;
        context.ExecutionWorkItems.Add(new ExecutionWorkItemRow
        {
            WorkItemId = Guid.NewGuid(),
            ExecutionId = executionId,
            Kind = ExecutionWorkItemKinds.Resume,
            Payload = JsonSerializer.Serialize(payload, ExecutionWorkItemPayloadJson.Options),
            AvailableAt = now,
            Attempts = 0,
            CreatedAt = now
        });
        await context.SaveChangesAsync();
    }

    /// <summary>
    /// 実行の未完了 work item が 0 件になるまで、<see cref="ExecutionSettleProbe.DefaultTimeout"/> を上限に待ち、最後に読んだ件数を返す。
    /// DB の work item は <see cref="ExecutionSettleProbe"/> の API 越しの観測では見えないので、ここで直接読む。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <returns>最後に読んだ件数。</returns>
    private async Task<int> WaitForNoOutstandingWorkItemsAsync(Guid executionId)
    {
        var deadline = DateTime.UtcNow + ExecutionSettleProbe.DefaultTimeout;
        while (true)
        {
            using var scope = Fixture.Factory!.Services.CreateScope();
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<CoreDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            var count = await context.ExecutionWorkItems.CountAsync(item => item.ExecutionId == executionId);
            if (count == 0 || DateTime.UtcNow >= deadline)
                return count;
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    /// <summary>利用者・Project・定義を作り、ログイン済みのクライアントを返す。</summary>
    /// <param name="yamlFactory">一意のサフィックスから定義 YAML を作る関数。</param>
    /// <returns>クライアントと定義の表示 ID。</returns>
    private async Task<Arrangement> ArrangeAsync(Func<string, string> yamlFactory)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var username = $"forkjoin-{suffix}";
        var principalId = await _seeder.SeedUserAsync(username, "Password1!");
        var projectId = await _seeder.SeedProjectWithAccessAsync(
            ScenarioTenantIds.DefaultTenantId,
            principalId,
            ProjectAccessRole.Admin);
        var login = await _http.LoginAsync("default", username, "Password1!");
        var client = _http.CreateAuthenticatedClient(login.AccessToken, "default");
        var createResponse = await client.PostAsJsonAsync("/v1/definitions", new
        {
            name = $"scenario-fork-join-{suffix}",
            yaml = yamlFactory(suffix),
            projectId
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var definition = await createResponse.Content.ReadFromJsonAsync<JsonElement>();
        return new Arrangement(client, definition.GetProperty("displayId").GetString()!);
    }

    /// <summary>実行を開始し、表示 ID と実行 ID を返す。</summary>
    /// <param name="arrangement">クライアントと定義。</param>
    /// <returns>開始した実行。</returns>
    private static async Task<StartedExecution> StartAsync(Arrangement arrangement)
    {
        using var response = await arrangement.Client.PostAsJsonAsync(
            "/v1/executions",
            new { definitionId = arrangement.DefinitionId, input = (object?)null });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return new StartedExecution(
            body.GetProperty("displayId").GetString()!,
            body.GetProperty("resourceId").GetGuid());
    }

    /// <summary>実行へイベントを送り、受け付けられたことを確かめる。</summary>
    /// <param name="arrangement">クライアントと定義。</param>
    /// <param name="executionId">実行の表示 ID。</param>
    /// <param name="eventName">イベント名。</param>
    private static async Task PublishEventAsync(Arrangement arrangement, string executionId, string eventName)
    {
        using var response = await arrangement.Client.PostAsJsonAsync(
            $"/v1/executions/{executionId}/events",
            new { name = eventName });
        Assert.True(response.IsSuccessStatusCode, $"イベント {eventName} の送信が {(int)response.StatusCode} になった。");
    }

    /// <summary>開始した実行。</summary>
    /// <param name="DisplayId">表示 ID。</param>
    /// <param name="ResourceId">実行 ID。</param>
    private sealed record StartedExecution(string DisplayId, Guid ResourceId);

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
