using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts;
using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>
/// 1 つの Execution が複数の待機と動いている Action を同時に持つとき、Host がほかの枝を止めず、再開も失わないことを、PostgreSQL と本物の Host で確かめるシナリオ。
/// </summary>
/// <remarks>枝を 1 つの Execution の中で動かす構成（<see cref="LogicalForkEngineProxy"/>）で動かす。Worker の <c>MaxConcurrency</c> は既定の 1。</remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class ExecutionMultipleWaitsScenarioTests : ScenarioTestBase
{
    private const string CompletedStatus = "COMPLETED";

    /// <summary>テストクラスを初期化する。</summary>
    /// <param name="fixture">PostgreSQL コンテナフィクスチャ。</param>
    /// <param name="output">xUnit テスト出力ヘルパー。</param>
    public ExecutionMultipleWaitsScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }

    /// <summary>片方の枝が待機に着いても、もう片方の枝で動いている Action は打ち切られず、1 回だけ呼ばれて終わる。</summary>
    [SkippableFact]
    public async Task BranchReachesWait_WhileSiblingActionRuns_DoesNotAbortSibling()
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var environment = await WorkerStopEnvironment.CreateAsync(Fixture.ConnectionString);
        var worker = new WorkerStopSwitch { HeldState = "Slow" };
        var run = await StartAsync(environment, worker, WaitAndSlowWorkflow);
        await WaitForWaitsAsync(run, 1);

        // Act
        await Task.Delay(TimeSpan.FromSeconds(2));
        worker.ReleaseHeldState();
        await ResumeAsync(run, "WaitA");

        // Assert
        await WaitForCompletedAsync(run);
        Assert.Equal(["AfterA#1", "AfterJoin#1", "Slow#1"], worker.Calls.Order(StringComparer.Ordinal));
    }

    /// <summary>もう片方の枝の Action が動いている間に待機を再開すると、その Action の終わりを待たずに先へ進む。</summary>
    [SkippableFact]
    public async Task Resume_WhileSiblingActionRuns_ProgressesWithoutWaiting()
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var environment = await WorkerStopEnvironment.CreateAsync(Fixture.ConnectionString);
        var worker = new WorkerStopSwitch { HeldState = "Slow" };
        var run = await StartAsync(environment, worker, WaitAndSlowWorkflow);
        await WaitForWaitsAsync(run, 1);
        await WaitUntilAsync(() => worker.Calls.Contains("Slow#1"));

        // Act
        await ResumeAsync(run, "WaitA");

        // Assert
        await WaitUntilAsync(() => worker.Calls.Contains("AfterA#1"));
        worker.ReleaseHeldState();
        await WaitForCompletedAsync(run);
        Assert.Equal(["AfterA#1", "AfterJoin#1", "Slow#1"], worker.Calls.Order(StringComparer.Ordinal));
        Assert.Equal(1, await CountResumesAsync(environment, run));
    }

    /// <summary>2 つの枝の待機を、ほかの枝の Action が動いている間に続けて再開しても、両方が進み、再開の監査イベントが 2 件残る。</summary>
    [SkippableFact]
    public async Task ResumeTwoWaits_Together_RecordsBothResumes()
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var environment = await WorkerStopEnvironment.CreateAsync(Fixture.ConnectionString);
        var worker = new WorkerStopSwitch { HeldState = "Slow" };
        var run = await StartAsync(environment, worker, TwoWaitsAndSlowWorkflow);
        await WaitForWaitsAsync(run, 2);

        // Act
        await Task.WhenAll(ResumeAsync(run, "WaitA"), ResumeAsync(run, "WaitB"));

        // Assert
        await WaitUntilAsync(() => worker.Calls.Contains("AfterA#1") && worker.Calls.Contains("AfterB#1"));
        worker.ReleaseHeldState();
        await WaitForCompletedAsync(run);
        Assert.Equal(["AfterA#1", "AfterB#1", "AfterJoin#1", "Slow#1"], worker.Calls.Order(StringComparer.Ordinal));
        Assert.Equal(2, await CountResumesAsync(environment, run));
    }

    /// <summary>2 台の Worker が動いていても、動いている実行への再開は所有している Worker に届き、ほかの枝の終わりを待たずに進む。</summary>
    [SkippableFact]
    public async Task ResumeTwoWaits_WithTwoWorkers_ReachesOwner()
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var environment = await WorkerStopEnvironment.CreateAsync(Fixture.ConnectionString);
        var worker = new WorkerStopSwitch { HeldState = "Slow" };
        var run = await StartAsync(environment, worker, TwoWaitsAndSlowWorkflow);
        using var otherHost = await environment.StartHostAsync(worker, usesLogicalFork: true);
        using var otherClient = otherHost.CreateClient();
        await WaitForWaitsAsync(run, 2);

        // Act
        await ResumeAsync(run, "WaitA");
        await ResumeAsync(run, "WaitB");

        // Assert
        await WaitUntilAsync(() => worker.Calls.Contains("AfterA#1") && worker.Calls.Contains("AfterB#1"));
        worker.ReleaseHeldState();
        await WaitForCompletedAsync(run);
        Assert.Equal(["AfterA#1", "AfterB#1", "AfterJoin#1", "Slow#1"], worker.Calls.Order(StringComparer.Ordinal));
        Assert.Equal(2, await CountResumesAsync(environment, run));
    }

    /// <summary>休止して降ろすことと再開が重なるように、2 つの待機を少しずつずらして再開しても、どの再開も失われず、二重にも適用されない。</summary>
    [SkippableFact]
    public async Task ResumeTwoWaits_WhileExecutionIsBeingUnloaded_LosesNothing()
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var environment = await WorkerStopEnvironment.CreateAsync(Fixture.ConnectionString);
        var worker = new WorkerStopSwitch { HeldState = "Slow" };
        var first = await StartAsync(environment, worker, TwoWaitsAndSlowWorkflow);
        worker.ReleaseHeldState();
        StartedRun[] runs = [first, .. await Task.WhenAll(Enumerable.Range(0, 9).Select(_ => StartExecutionAsync(first.Client, first.DefinitionId)))];

        // Act
        foreach (var (run, index) in runs.Select((run, index) => (run, index)))
        {
            await WaitForWaitsAsync(run, 2);
            await ResumeAsync(run, "WaitA");
            await Task.Delay(TimeSpan.FromMilliseconds(index * 40));
            await ResumeAsync(run, "WaitB");
        }

        // Assert
        foreach (var run in runs)
        {
            await WaitForCompletedAsync(run);
            Assert.Equal(2, await CountResumesAsync(environment, run));
        }

        Assert.All(
            worker.Calls.GroupBy(call => call),
            calls => Assert.Equal(runs.Length, calls.Count()));
    }

    private static async Task<int> CountResumesAsync(WorkerStopEnvironment environment, StartedRun run)
    {
        await using var db = environment.CreateDbContext();
        return await db.EventStore.IgnoreQueryFilters()
            .CountAsync(x => x.ExecutionId == run.ExecutionId && x.Type == nameof(EventStoreEventType.EventPublished));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + ExecutionSettleProbe.DefaultTimeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "条件が時間内に成り立ちませんでした。");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    private static Task<ExecutionSnapshot> WaitForCompletedAsync(StartedRun run) =>
        ExecutionSettleProbe.WaitUntilAsync(
            run.Client,
            run.DisplayId,
            snapshot => snapshot.Status == CompletedStatus,
            $"status={CompletedStatus}",
            timeout: TimeSpan.FromSeconds(30));

    private static Task<ExecutionSnapshot> WaitForWaitsAsync(StartedRun run, int count) =>
        ExecutionSettleProbe.WaitUntilAsync(
            run.Client,
            run.DisplayId,
            snapshot => snapshot.Waits.Count == count,
            $"waits が {count} 件",
            timeout: TimeSpan.FromSeconds(30));

    private static async Task ResumeAsync(StartedRun run, string state)
    {
        var observed = await ExecutionSettleProbe.ObserveAsync(run.Client, run.DisplayId);
        var node = Assert.Single(observed.Nodes, node => node.NodeName == state);
        using var response = await run.Client.PostAsJsonAsync(
            $"/v1/executions/{run.DisplayId}/nodes/{Uri.EscapeDataString(node.NodeId)}/resume",
            new { resumeKey = "Go" });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static async Task<StartedRun> StartAsync(WorkerStopEnvironment environment, WorkerStopSwitch worker, string yaml)
    {
        const string username = "multiple-waits";
        var host = await environment.StartHostAsync(worker, usesLogicalFork: true);
        var seeder = new ScenarioDatabaseSeeder(environment.ConnectionString);
        var principalId = await seeder.SeedUserAsync(username, "Password1!");
        var projectId = await seeder.SeedProjectWithAccessAsync(ScenarioTenantIds.DefaultTenantId, principalId, ProjectAccessRole.Admin);
        var http = new ScenarioHttpClient(host);
        var client = http.CreateAuthenticatedClient((await http.LoginAsync("default", username, "Password1!")).AccessToken, "default");
        using var created = await client.PostAsJsonAsync("/v1/definitions", new { name = "scenario-multiple-waits", yaml, projectId });
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var definition = await created.Content.ReadFromJsonAsync<JsonElement>();
        return await StartExecutionAsync(client, definition.GetProperty("displayId").GetString()!);
    }

    private static async Task<StartedRun> StartExecutionAsync(HttpClient client, string definitionId)
    {
        using var started = await client.PostAsJsonAsync("/v1/executions", new { definitionId, input = (object?)null });
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var execution = await started.Content.ReadFromJsonAsync<JsonElement>();
        return new StartedRun(
            client,
            definitionId,
            execution.GetProperty("displayId").GetString()!,
            execution.GetProperty("resourceId").GetGuid());
    }

    private const string WaitAndSlowWorkflow = $$"""
        workflow:
          name: scenario-multiple-waits
        states:
          Split:
            on: { Completed: { fork: [WaitA, Slow] } }
          WaitA:
            wait:
              events:
                Go: AfterA
          AfterA:
            action: {{WorkerStopEnvironment.CountAction}}
            on: { Completed: { next: Join1 } }
          Slow:
            action: {{WorkerStopEnvironment.CountAction}}
            on: { Completed: { next: Join1 } }
          Join1:
            join:
              all: [WaitA, Slow]
            on: { Joined: { next: AfterJoin } }
          AfterJoin:
            action: {{WorkerStopEnvironment.CountAction}}
            on: { Completed: { end: true } }
        """;

    private const string TwoWaitsAndSlowWorkflow = $$"""
        workflow:
          name: scenario-multiple-waits
        states:
          Split:
            on: { Completed: { fork: [WaitA, WaitB, Slow] } }
          WaitA:
            wait:
              events:
                Go: AfterA
          AfterA:
            action: {{WorkerStopEnvironment.CountAction}}
            on: { Completed: { next: Join1 } }
          WaitB:
            wait:
              events:
                Go: AfterB
          AfterB:
            action: {{WorkerStopEnvironment.CountAction}}
            on: { Completed: { next: Join1 } }
          Slow:
            action: {{WorkerStopEnvironment.CountAction}}
            on: { Completed: { next: Join1 } }
          Join1:
            join:
              all: [WaitA, WaitB, Slow]
            on: { Joined: { next: AfterJoin } }
          AfterJoin:
            action: {{WorkerStopEnvironment.CountAction}}
            on: { Completed: { end: true } }
        """;

    private sealed record StartedRun(HttpClient Client, string DefinitionId, string DisplayId, Guid ExecutionId);
}
