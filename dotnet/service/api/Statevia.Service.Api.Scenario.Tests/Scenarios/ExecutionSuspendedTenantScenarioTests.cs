using System.Linq.Expressions;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Contracts.Security;
using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>
/// テナントの停止中に Worker が取った work item の扱いを、PostgreSQL と本物の Host で確かめるシナリオテスト。
/// </summary>
/// <remarks>
/// 受け付けた直後に停止した場合を確実に作るため、停止してから、受け付けと同じ形の work item を直接積む（停止中の API は 403 になる）。
/// </remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class ExecutionSuspendedTenantScenarioTests : ScenarioTestBase
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>テストクラスを初期化する。</summary>
    /// <param name="fixture">PostgreSQL コンテナフィクスチャ。</param>
    /// <param name="output">xUnit テスト出力ヘルパー。</param>
    public ExecutionSuspendedTenantScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
    }

    /// <summary>停止中に取られた再開は保留され、停止を解除すると適用されて、実行が最後まで進む。</summary>
    [SkippableFact]
    public async Task Resume_WhileTenantSuspended_IsAppliedAfterReactivation()
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var environment = await WorkerStopEnvironment.CreateAsync(Fixture.ConnectionString);
        var run = await StartWaitingAsync(environment);
        await SetLifecycleAsync(environment, TenantLifecycle.Suspended);
        var payload = new ExecutionResumeWorkItemPayload(ExecutionResumeWorkItemModes.Event, run.NodeId, "Go");
        var acceptedAt = DateTime.UtcNow;

        // Act
        await EnqueueAsync(environment, run.ExecutionId, ExecutionWorkItemKinds.Resume, JsonSerializer.Serialize(payload, ExecutionWorkItemPayloadJson.Options));
        await WaitForWorkItemAsync(environment, x => x.LeaseOwner == null && x.AvailableAt > acceptedAt.AddSeconds(30));
        await using (var db = environment.CreateDbContext())
            Assert.Equal(0, (await db.ExecutionWorkItems.SingleAsync()).Attempts);
        await SetLifecycleAsync(environment, TenantLifecycle.Active);
        await using (var db = environment.CreateDbContext())
            await db.ExecutionWorkItems.ExecuteUpdateAsync(x => x.SetProperty(row => row.AvailableAt, DateTime.UtcNow));

        // Assert
        await WaitForStatusAsync(environment, run.ExecutionId, ExecutionProjectionStatuses.Completed);
    }

    /// <summary>停止中に取られた Cancel は適用され、待機中の実行が取り消される。</summary>
    [SkippableFact]
    public async Task Cancel_WhileTenantSuspended_IsApplied()
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var environment = await WorkerStopEnvironment.CreateAsync(Fixture.ConnectionString);
        var run = await StartWaitingAsync(environment);
        await SetLifecycleAsync(environment, TenantLifecycle.Suspended);

        // Act
        await EnqueueAsync(environment, run.ExecutionId, ExecutionWorkItemKinds.Cancel, "{}");

        // Assert
        await WaitForStatusAsync(environment, run.ExecutionId, ExecutionProjectionStatuses.Cancelled);
    }

    /// <summary>実行を開始し、待機に着いて Engine から降りる（開始の work item が終わる）まで待つ。</summary>
    private static async Task<WaitingRun> StartWaitingAsync(WorkerStopEnvironment environment)
    {
        const string username = "suspended-tenant";
        var host = await environment.StartHostAsync(new WorkerStopSwitch());
        var seeder = new ScenarioDatabaseSeeder(environment.ConnectionString);
        var principalId = await seeder.SeedUserAsync(username, "Password1!");
        var projectId = await seeder.SeedProjectWithAccessAsync(ScenarioTenantIds.DefaultTenantId, principalId, ProjectAccessRole.Admin);
        var http = new ScenarioHttpClient(host);
        using var client = http.CreateAuthenticatedClient((await http.LoginAsync("default", username, "Password1!")).AccessToken, "default");
        using var created = await client.PostAsJsonAsync("/v1/definitions", new { name = "scenario-suspended-tenant", yaml = WaitWorkflow, projectId });
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var definitionId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("displayId").GetString();
        using var started = await client.PostAsJsonAsync("/v1/executions", new { definitionId, input = (object?)null });
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var executionId = (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("resourceId").GetGuid();

        string? nodeId = null;
        await WaitUntilAsync(async () =>
        {
            await using var db = environment.CreateDbContext();
            nodeId = await db.ExecutionWaits.IgnoreQueryFilters()
                .Where(x => x.ExecutionId == executionId)
                .Select(x => x.NodeId)
                .SingleOrDefaultAsync();
            return nodeId is not null && !await db.ExecutionWorkItems.AnyAsync();
        });
        return new WaitingRun(executionId, nodeId!);
    }

    private static async Task SetLifecycleAsync(WorkerStopEnvironment environment, TenantLifecycle lifecycle)
    {
        await using var db = environment.CreateDbContext();
        var updated = await db.Tenants.IgnoreQueryFilters()
            .Where(x => x.TenantId == ScenarioTenantIds.DefaultTenantId)
            .ExecuteUpdateAsync(x => x.SetProperty(row => row.Lifecycle, lifecycle));
        Assert.Equal(1, updated);
    }

    private static async Task EnqueueAsync(WorkerStopEnvironment environment, Guid executionId, string kind, string payload)
    {
        await using var db = environment.CreateDbContext();
        db.ExecutionWorkItems.Add(new ExecutionWorkItemRow
        {
            WorkItemId = Guid.NewGuid(),
            ExecutionId = executionId,
            Kind = kind,
            Payload = payload,
            AvailableAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private static Task WaitForWorkItemAsync(WorkerStopEnvironment environment, Expression<Func<ExecutionWorkItemRow, bool>> condition) =>
        WaitUntilAsync(async () =>
        {
            await using var db = environment.CreateDbContext();
            return await db.ExecutionWorkItems.AnyAsync(condition);
        });

    private static Task WaitForStatusAsync(WorkerStopEnvironment environment, Guid executionId, string status) =>
        WaitUntilAsync(async () =>
        {
            await using var db = environment.CreateDbContext();
            return await db.Executions.IgnoreQueryFilters().AnyAsync(x => x.ExecutionId == executionId && x.Status == status);
        });

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "条件が時間内に成り立ちませんでした。");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    private const string WaitWorkflow = $$"""
        workflow:
          name: scenario-suspended-tenant
        states:
          WaitA:
            wait:
              events:
                Go: AfterA
          AfterA:
            action: {{WorkerStopEnvironment.CountAction}}
            on: { Completed: { end: true } }
        """;

    private sealed record WaitingRun(Guid ExecutionId, string NodeId);
}
