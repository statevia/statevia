using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Statevia.Core.Application.Contracts;
using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using Statevia.Service.Api.Services;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>
/// Worker のプロセスが途中で落ちた実行を、別の Worker が最後に保存したステップから続けることを、PostgreSQL と本物の Host で確かめるシナリオ。
/// </summary>
/// <remarks>
/// <para>落とす位置ごとに、Action の呼ばれた回数（<c>State 名#届けた回数</c>）と、最後の状態を見る。保存済みの Action は呼び直されず、結果の分からない Action だけが届け直される。</para>
/// <para>落ちた Worker は、データベースへ何も書けない状態にして再現する（<see cref="WorkerStopSwitch"/>）。lease が切れるのは待たずに、期限を書き換える。</para>
/// </remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class ExecutionWorkerStopScenarioTests : ScenarioTestBase
{
    private const string ActiveStatus = "ACTIVE";
    private const string CompletedStatus = "COMPLETED";
    private const string FailedStatus = "FAILED";
    private const string CanceledStatus = "CANCELED";

    /// <summary>テストクラスを初期化する。</summary>
    /// <param name="fixture">PostgreSQL コンテナフィクスチャ。</param>
    /// <param name="output">xUnit テスト出力ヘルパー。</param>
    public ExecutionWorkerStopScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }

    /// <summary>最初の待機より前で落ちた実行も、保存したステップから続き、待機を経て完了する。</summary>
    /// <param name="point">落とす位置。</param>
    /// <param name="state">Action の前後で落とすときの State。</param>
    /// <param name="expectedCalls">2 つの Worker を通した Action の呼び出し（カンマ区切り）。</param>
    [SkippableTheory]
    [InlineData(WorkerStopPoint.BeforeFirstSave, null, "First#1,Second#1,Last#1")]
    [InlineData(WorkerStopPoint.BeforeAction, "First", "First#2,Second#1,Last#1")]
    [InlineData(WorkerStopPoint.AfterAction, "First", "First#1,First#2,Second#1,Last#1")]
    [InlineData(WorkerStopPoint.AfterAction, "Second", "First#1,Second#1,Second#2,Last#1")]
    public async Task StopBeforeFirstWait_ContinuesFromSavedStep(WorkerStopPoint point, string? state, string expectedCalls)
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var environment = await WorkerStopEnvironment.CreateAsync(Fixture.ConnectionString);
        var stopped = new WorkerStopSwitch { Point = point, State = state };
        var run = await StartAsync(environment, stopped, LinearWorkflow(WorkerStopEnvironment.CountAction));
        await stopped.WaitUntilStoppedAsync();

        // Act
        var successor = new WorkerStopSwitch();
        var client = await TakeOverAsync(environment, run, successor);
        await ResumeAsync(client, run);

        // Assert
        await WaitForStatusAsync(client, run, CompletedStatus);
        Assert.Equal(expectedCalls, string.Join(',', stopped.Calls.Concat(successor.Calls)));
    }

    /// <summary>待機を閉じた保存の後に落ちても、同じ再開の work item が続きを進める。再開は 1 回だけで、監査イベントも 1 件のまま。</summary>
    [SkippableFact]
    public async Task StopAfterClosingWait_ContinuesWithoutResumingTwice()
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var environment = await WorkerStopEnvironment.CreateAsync(Fixture.ConnectionString);
        var stopped = new WorkerStopSwitch { Point = WorkerStopPoint.BeforeAction, State = "Last" };
        var run = await StartAsync(environment, stopped, LinearWorkflow(WorkerStopEnvironment.CountAction));
        await ResumeAsync(run.Client, run);
        await stopped.WaitUntilStoppedAsync();

        // Act
        var successor = new WorkerStopSwitch();
        var client = await TakeOverAsync(environment, run, successor);

        // Assert
        await WaitForStatusAsync(client, run, CompletedStatus);
        Assert.Equal(["Last#2"], successor.Calls);
        Assert.Equal(1, await CountEventsAsync(environment, run, EventStoreEventType.EventPublished));
    }

    /// <summary>
    /// <c>no-redeliver</c> の Action の途中で落ちたら、待機の前でも後でも、二度呼ばずに、結果不明の失敗にする。
    /// </summary>
    /// <param name="state">途中で落とす Action の State。</param>
    [SkippableTheory]
    [InlineData("First")]
    [InlineData("Last")]
    public async Task StopInNoRedeliverAction_FailsWithoutCallingTwice(string state)
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var environment = await WorkerStopEnvironment.CreateAsync(Fixture.ConnectionString);
        var stopped = new WorkerStopSwitch { Point = WorkerStopPoint.AfterAction, State = state };
        var run = await StartAsync(environment, stopped, LinearWorkflow(WorkerStopEnvironment.CountOnceAction));
        if (state == "Last")
            await ResumeAsync(run.Client, run);
        await stopped.WaitUntilStoppedAsync();

        // Act
        var successor = new WorkerStopSwitch();
        var client = await TakeOverAsync(environment, run, successor);

        // Assert
        await WaitForStatusAsync(client, run, FailedStatus);
        Assert.Empty(successor.Calls);
        Assert.Contains(NodeFailureCodes.ActionOutcomeUnknown, await ReadGraphAsync(environment, run.ExecutionId), StringComparison.Ordinal);
    }

    /// <summary>分岐の途中のどこで落ちても、子は枝の数だけで、枝の Action も合流も 1 回ずつになる。</summary>
    /// <param name="point">落とす位置。</param>
    /// <param name="state">Action の前で落とすときの State。</param>
    /// <param name="expectedAfterJoin">合流の後の Action の、引き継いだ Worker での呼び出し。</param>
    [SkippableTheory]
    [InlineData(WorkerStopPoint.BeforeForkExpansion, null, "AfterJoin#1")]
    [InlineData(WorkerStopPoint.AfterForkExpansion, null, "AfterJoin#1")]
    [InlineData(WorkerStopPoint.BeforeAction, "AfterJoin", "AfterJoin#2")]
    public async Task StopAroundFork_CreatesEachChildOnceAndJoinsOnce(WorkerStopPoint point, string? state, string expectedAfterJoin)
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var environment = await WorkerStopEnvironment.CreateAsync(Fixture.ConnectionString);
        var stopped = new WorkerStopSwitch { Point = point, State = state };
        var run = await StartAsync(environment, stopped, ForkWorkflow);
        await stopped.WaitUntilStoppedAsync();

        // Act
        var successor = new WorkerStopSwitch();
        var client = await TakeOverAsync(environment, run, successor);

        // Assert
        // 落ちた Worker で終わっていた子のグラフは、定期の追いつきが後から書くので、待たない。
        var settled = await ExecutionSettleProbe.WaitUntilAsync(
            client,
            run.DisplayId,
            snapshot => snapshot.Status == CompletedStatus && snapshot.Nodes.Any(node => node is { NodeName: "AfterJoin", Fact: "Completed" }),
            "status=COMPLETED で、親の最後のグラフがある",
            timeout: TimeSpan.FromSeconds(30),
            acceptLaggingGraph: true);
        await using var db = environment.CreateDbContext();
        Assert.Equal(2, await db.ExecutionBranches.CountAsync(x => x.ParentExecutionId == run.ExecutionId));
        Assert.Equal(
            ["BranchA#1", "BranchB#1"],
            stopped.Calls.Concat(successor.Calls).Where(call => call.StartsWith("Branch", StringComparison.Ordinal)).Order());
        Assert.Equal(expectedAfterJoin, Assert.Single(successor.Calls, call => call.StartsWith("AfterJoin", StringComparison.Ordinal)));
        Assert.Single(settled.Nodes, node => node.NodeName == "Join1");
    }

    /// <summary>動いている Action のノードは、保存した Checkpoint から実行中としてグラフに出る。その投影を取りこぼしても、別のプロセスの追いつきが、所有中のまま拾う。</summary>
    [SkippableFact]
    public async Task RunningAction_WhenProjectionMissed_IsCaughtUpWhileOwned()
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var environment = await WorkerStopEnvironment.CreateAsync(Fixture.ConnectionString);
        var holding = new WorkerStopSwitch { HoldsActions = true };
        var run = await StartAsync(environment, holding, LinearWorkflow(WorkerStopEnvironment.CountAction));
        await WaitUntilAsync(async () => await HasRunningFirstNodeAsync(run));
        await using (var db = environment.CreateDbContext())
        {
            await db.ExecutionGraphSnapshots.IgnoreQueryFilters().Where(x => x.ExecutionId == run.ExecutionId)
                .ExecuteUpdateAsync(x => x.SetProperty(row => row.GraphJson, """{"nodes":[],"edges":[]}""").SetProperty(row => row.ProjectedSeq, 0));
            await db.ExecutionCheckpoints.Where(x => x.ExecutionId == run.ExecutionId)
                .ExecuteUpdateAsync(x => x.SetProperty(row => row.UpdatedAt, DateTime.UtcNow.AddMinutes(-1)));
        }

        var other = await environment.StartHostAsync(new WorkerStopSwitch());

        // Act
        await other.Services.GetServices<IHostedService>()
            .OfType<ExecutionProjectionCatchUpHostedService>()
            .Single()
            .EnqueueLaggingAsync(CancellationToken.None);

        // Assert
        await WaitUntilAsync(async () => await HasRunningFirstNodeAsync(run));
        Assert.NotNull((await ReadCheckpointAsync(environment, run.ExecutionId)).OwnerWorkerId);
        holding.Stop();
    }

    private static async Task<bool> HasRunningFirstNodeAsync(StartedRun run) =>
        (await ExecutionSettleProbe.ObserveAsync(run.Client, run.DisplayId)).Nodes
            .Any(node => node.NodeName == "First" && string.IsNullOrEmpty(node.Fact));

    /// <summary>Cancel を受け付けた実行の Worker が Action の途中で落ちたら、Action を届け直さずに取り消す。</summary>
    [SkippableFact]
    public async Task StopAfterCancelAccepted_CancelsWithoutRedelivering()
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var environment = await WorkerStopEnvironment.CreateAsync(Fixture.ConnectionString);
        var stopped = new WorkerStopSwitch { HoldsActions = true };
        var run = await StartAsync(environment, stopped, LinearWorkflow(WorkerStopEnvironment.CountAction));
        await WaitUntilAsync(() => stopped.Calls.Count == 1);
        stopped.Stop();
        await MarkCancelRequestedAsync(environment, run.ExecutionId);

        // Act
        var successor = new WorkerStopSwitch();
        var client = await TakeOverAsync(environment, run, successor);
        using var cancel = await client.PostAsJsonAsync($"/v1/executions/{run.DisplayId}/cancel", new { });

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
        await WaitForStatusAsync(client, run, CanceledStatus);
        Assert.Empty(successor.Calls);
        await WaitUntilAsync(async () => await CountEventsAsync(environment, run, EventStoreEventType.WorkflowCancelled) == 1);
    }

    /// <summary>復元できない実行は、繰り返さずに失敗にし、途中だったノードに理由を残す。Cancel を受け付け済みなら取り消しにする。</summary>
    /// <param name="damage">落ちた後に、実行の記録をどう変えるか。</param>
    /// <param name="cancelRequested">Cancel を受け付け済みか。</param>
    /// <param name="expectedStatus">最後の状態。</param>
    /// <param name="expectedCode">グラフに残る失敗理由。無ければ null。</param>
    [SkippableTheory]
    [InlineData("broken", false, FailedStatus, NodeFailureCodes.ExecutionRestoreFailed)]
    [InlineData("broken", true, CanceledStatus, null)]
    [InlineData("definition", false, FailedStatus, NodeFailureCodes.ExecutionRestoreFailed)]
    [InlineData("definition", true, CanceledStatus, null)]
    [InlineData("limit", false, FailedStatus, NodeFailureCodes.ExecutionRestoreLimitExceeded)]
    [InlineData("limit", true, CanceledStatus, null)]
    public async Task TakeOver_WhenCheckpointCannotBeRestored_EndsExecution(
        string damage,
        bool cancelRequested,
        string expectedStatus,
        string? expectedCode)
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var environment = await WorkerStopEnvironment.CreateAsync(Fixture.ConnectionString);
        var stopped = new WorkerStopSwitch { HoldsActions = true };
        var run = await StartAsync(environment, stopped, LinearWorkflow(WorkerStopEnvironment.CountAction));

        // Checkpoint を読めないときは投影のグラフに理由を残すので、途中のノードが投影されるまで待ってから落とす。
        await WaitUntilAsync(async () => stopped.Calls.Count == 1
            && (await ReadGraphAsync(environment, run.ExecutionId)).Contains("First", StringComparison.Ordinal));
        stopped.Stop();
        await DamageCheckpointAsync(environment, run.ExecutionId, damage);
        if (cancelRequested)
            await MarkCancelRequestedAsync(environment, run.ExecutionId);

        // Act
        var successor = new WorkerStopSwitch();
        var client = await TakeOverAsync(environment, run, successor);
        if (cancelRequested)
        {
            using var cancel = await client.PostAsJsonAsync($"/v1/executions/{run.DisplayId}/cancel", new { });
        }

        // Assert
        await WaitForStatusAsync(client, run, expectedStatus);
        Assert.Empty(successor.Calls);
        var graph = await ReadGraphAsync(environment, run.ExecutionId);
        Assert.Equal(expectedCode is not null, graph.Contains(expectedCode ?? "execution.restore_", StringComparison.Ordinal));
    }

    /// <summary>形式の版が新しい Checkpoint は、失敗にも、試行の回数にも数えずに、新しい Worker に任せる。</summary>
    [SkippableFact]
    public async Task TakeOver_WhenCheckpointIsNewer_LeavesExecutionForNewerWorker()
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var environment = await WorkerStopEnvironment.CreateAsync(Fixture.ConnectionString);
        var stopped = new WorkerStopSwitch { Point = WorkerStopPoint.AfterAction, State = "First" };
        var run = await StartAsync(environment, stopped, LinearWorkflow(WorkerStopEnvironment.CountAction));
        await stopped.WaitUntilStoppedAsync();
        await DamageCheckpointAsync(environment, run.ExecutionId, "newer");
        var generationBefore = (await ReadCheckpointAsync(environment, run.ExecutionId)).OwnerGeneration;

        // Act
        var successor = new WorkerStopSwitch();
        var client = await TakeOverAsync(environment, run, successor);

        // 引き継ぐ Worker が所有を取り、手放すまで待つ。
        await WaitUntilAsync(async () =>
        {
            var row = await ReadCheckpointAsync(environment, run.ExecutionId);
            return row.OwnerGeneration > generationBefore && row.OwnerWorkerId is null;
        });

        // Assert
        var observed = await ExecutionSettleProbe.ObserveAsync(client, run.DisplayId);
        Assert.Equal(ActiveStatus, observed.Status);
        Assert.Empty(successor.Calls);
        Assert.Equal(0, (await ReadCheckpointAsync(environment, run.ExecutionId)).RestoreCount);
        await using var db = environment.CreateDbContext();
        var item = await db.ExecutionWorkItems.AsNoTracking().SingleAsync(x => x.ExecutionId == run.ExecutionId && x.Kind == ExecutionWorkItemKinds.Start);
        Assert.InRange(item.Attempts, 0, 1);
    }

    /// <summary>分岐の子が復元の上限に達したら、子の失敗が親へ伝わり、親も失敗で終わる。</summary>
    [SkippableFact]
    public async Task TakeOver_WhenForkChildReachesRestoreLimit_FailsParent()
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var environment = await WorkerStopEnvironment.CreateAsync(Fixture.ConnectionString);
        var stopped = new WorkerStopSwitch { Point = WorkerStopPoint.AfterAction, State = "BranchA" };
        var run = await StartAsync(environment, stopped, ForkWorkflow);
        await stopped.WaitUntilStoppedAsync();
        Guid childId;
        await using (var db = environment.CreateDbContext())
        {
            childId = await db.ExecutionBranches
                .Where(x => x.ParentExecutionId == run.ExecutionId && x.BranchState == "BranchA")
                .Select(x => x.ExecutionId)
                .SingleAsync();
        }

        await DamageCheckpointAsync(environment, childId, "limit");

        // Act
        var client = await TakeOverAsync(environment, run, new WorkerStopSwitch());

        // Assert
        await WaitForStatusAsync(client, run, FailedStatus, acceptLaggingGraph: true);
        Assert.Contains(NodeFailureCodes.ExecutionRestoreLimitExceeded, await ReadGraphAsync(environment, childId), StringComparison.Ordinal);
    }

    /// <summary>落ちる前に Cancel を受け付けていた状態にする。Cancel の work item は、引き継ぐ Host の API から積む（落ちた Host は受け付けられない）。</summary>
    private static async Task MarkCancelRequestedAsync(WorkerStopEnvironment environment, Guid executionId)
    {
        await using var db = environment.CreateDbContext();
        await db.Executions.IgnoreQueryFilters().Where(x => x.ExecutionId == executionId)
            .ExecuteUpdateAsync(x => x.SetProperty(row => row.CancelRequested, true));
    }

    private static async Task DamageCheckpointAsync(WorkerStopEnvironment environment, Guid executionId, string damage)
    {
        await using var db = environment.CreateDbContext();
        var checkpoint = db.ExecutionCheckpoints.Where(x => x.ExecutionId == executionId);
        var updated = await (damage switch
        {
            "broken" => checkpoint.ExecuteUpdateAsync(x => x.SetProperty(row => row.CheckpointJson, "{broken")),
            "newer" => checkpoint.ExecuteUpdateAsync(x => x.SetProperty(row => row.SchemaVersion, 999)),
            "definition" => db.Executions.IgnoreQueryFilters().Where(x => x.ExecutionId == executionId)
                .ExecuteUpdateAsync(x => x.SetProperty(row => row.GraphHash, new string('0', 64))),
            "limit" => checkpoint.ExecuteUpdateAsync(x => x.SetProperty(row => row.RestoreCount, 10)),
            _ => throw new ArgumentOutOfRangeException(nameof(damage), damage, message: null)
        });
        Assert.Equal(1, updated);
    }

    private static async Task<ExecutionCheckpointDocument> ReadCheckpointAsync(WorkerStopEnvironment environment, Guid executionId)
    {
        await using var db = environment.CreateDbContext();
        return await db.ExecutionCheckpoints.AsNoTracking().SingleAsync(x => x.ExecutionId == executionId);
    }

    private static async Task<string> ReadGraphAsync(WorkerStopEnvironment environment, Guid executionId)
    {
        await using var db = environment.CreateDbContext();
        return await db.ExecutionGraphSnapshots.IgnoreQueryFilters()
            .Where(x => x.ExecutionId == executionId)
            .Select(x => x.GraphJson)
            .SingleAsync();
    }

    private static async Task<int> CountEventsAsync(WorkerStopEnvironment environment, StartedRun run, EventStoreEventType type)
    {
        await using var db = environment.CreateDbContext();
        var name = type.ToString();
        return await db.EventStore.IgnoreQueryFilters().CountAsync(x => x.ExecutionId == run.ExecutionId && x.Type == name);
    }

    private static Task WaitUntilAsync(Func<bool> condition) => WaitUntilAsync(() => Task.FromResult(condition()));

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + ExecutionSettleProbe.DefaultTimeout;
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "条件が時間内に成り立ちませんでした。");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    private static Task<ExecutionSnapshot> WaitForStatusAsync(
        HttpClient client,
        StartedRun run,
        string status,
        bool acceptLaggingGraph = false) =>
        ExecutionSettleProbe.WaitUntilAsync(
            client,
            run.DisplayId,
            snapshot => snapshot.Status == status,
            $"status={status}",
            timeout: TimeSpan.FromSeconds(30),
            acceptLaggingGraph);

    private static async Task ResumeAsync(HttpClient client, StartedRun run)
    {
        var waiting = await ExecutionSettleProbe.WaitUntilAsync(
            client,
            run.DisplayId,
            snapshot => snapshot.Waits.Count == 1,
            "waits が 1 件",
            timeout: TimeSpan.FromSeconds(30));
        using var response = await client.PostAsJsonAsync(
            $"/v1/executions/{run.DisplayId}/nodes/{Uri.EscapeDataString(waiting.Waits[0].NodeId)}/resume",
            new { resumeKey = "Go" });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    /// <summary>落とす Host を起動し、定義を作って実行を始める。</summary>
    private static async Task<StartedRun> StartAsync(WorkerStopEnvironment environment, WorkerStopSwitch stop, string yaml)
    {
        var host = await environment.StartHostAsync(stop);
        var seeder = new ScenarioDatabaseSeeder(environment.ConnectionString);
        const string username = "worker-stop";
        var principalId = await seeder.SeedUserAsync(username, "Password1!");
        var projectId = await seeder.SeedProjectWithAccessAsync(ScenarioTenantIds.DefaultTenantId, principalId, ProjectAccessRole.Admin);
        var token = await LoginAsync(host, username);
        var client = new ScenarioHttpClient(host).CreateAuthenticatedClient(token, "default");
        using var created = await client.PostAsJsonAsync("/v1/definitions", new { name = "scenario-worker-stop", yaml, projectId });
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var definition = await created.Content.ReadFromJsonAsync<JsonElement>();
        using var started = await client.PostAsJsonAsync(
            "/v1/executions",
            new { definitionId = definition.GetProperty("displayId").GetString(), input = (object?)null });
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var execution = await started.Content.ReadFromJsonAsync<JsonElement>();
        return new StartedRun(
            client,
            username,
            execution.GetProperty("displayId").GetString()!,
            execution.GetProperty("resourceId").GetGuid());
    }

    /// <summary>落ちた Worker の lease を切らし、引き継ぐ Host を起動する。</summary>
    private static async Task<HttpClient> TakeOverAsync(WorkerStopEnvironment environment, StartedRun run, WorkerStopSwitch successor)
    {
        await environment.ExpireLeasesAsync();
        var host = await environment.StartHostAsync(successor);
        return new ScenarioHttpClient(host).CreateAuthenticatedClient(await LoginAsync(host, run.Username), "default");
    }

    private static async Task<string> LoginAsync(WebApplicationFactory<Statevia.Service.Api.Program> host, string username) =>
        (await new ScenarioHttpClient(host).LoginAsync("default", username, "Password1!")).AccessToken;

    private static string LinearWorkflow(string action) => $$"""
        workflow:
          name: scenario-worker-stop
        states:
          First:
            action: {{action}}
            on: { Completed: { next: Second } }
          Second:
            action: {{action}}
            on: { Completed: { next: Approve } }
          Approve:
            wait:
              events:
                Go: Last
          Last:
            action: {{action}}
            on: { Completed: { end: true } }
        """;

    private const string ForkWorkflow = $$"""
        workflow:
          name: scenario-worker-stop
        states:
          Split:
            on: { Completed: { fork: [BranchA, BranchB] } }
          BranchA:
            action: {{WorkerStopEnvironment.CountAction}}
            on: { Completed: { next: Join1 } }
          BranchB:
            action: {{WorkerStopEnvironment.CountAction}}
            on: { Completed: { next: Join1 } }
          Join1:
            join:
              all: [BranchA, BranchB]
            on: { Joined: { next: AfterJoin } }
          AfterJoin:
            action: {{WorkerStopEnvironment.CountAction}}
            on: { Completed: { end: true } }
        """;

    private sealed record StartedRun(HttpClient Client, string Username, string DisplayId, Guid ExecutionId);
}
