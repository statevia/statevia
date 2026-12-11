using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Statevia.Infrastructure.Persistence.Repositories;
using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>
/// 実行 ID で絞った work item の取得（ドレイン中の Worker の Cancel の取得）を PostgreSQL で確かめるシナリオ。
/// </summary>
/// <remarks>
/// <para>取得の SQL は <c>FOR UPDATE SKIP LOCKED</c> を使うので、SQLite ではなく PostgreSQL で確かめる。</para>
/// <para>起動中のプロセス内 Worker が先に取らないように、work item は 1 時間後から取得できる状態で積み、取得の現在時刻を 2 時間後にする。</para>
/// </remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class ExecutionWorkQueueClaimScenarioTests : ScenarioTestBase
{
    private static readonly IReadOnlyList<string> CancelKinds = [ExecutionWorkItemKinds.Cancel];

    private readonly ScenarioDatabaseSeeder _seeder;
    private readonly ScenarioHttpClient _http;

    /// <summary>テストクラスを初期化する。</summary>
    /// <param name="fixture">PostgreSQL コンテナフィクスチャ。</param>
    /// <param name="output">xUnit テスト出力ヘルパー。</param>
    public ExecutionWorkQueueClaimScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _seeder = new ScenarioDatabaseSeeder(fixture.ConnectionString);
        _http = new ScenarioHttpClient(fixture.Factory!);
    }

    /// <summary>指定した実行の、指定した kind の work item だけを取得して lease を設定し、ほかの work item には触れない。</summary>
    [SkippableFact]
    public async Task ClaimForExecutions_ClaimsOnlyMatchingExecutionAndKind()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var (ownedExecutionId, otherExecutionId) = await StartTwoParkedExecutionsAsync();
        var enqueuedAt = DateTime.UtcNow;
        var ownedCancel = NewItem(ownedExecutionId, ExecutionWorkItemKinds.Cancel, enqueuedAt);
        var ownedResume = NewItem(ownedExecutionId, ExecutionWorkItemKinds.Resume, enqueuedAt);
        var otherCancel = NewItem(otherExecutionId, ExecutionWorkItemKinds.Cancel, enqueuedAt);
        var queue = CreateQueue();
        await queue.EnqueueManyAsync([ownedCancel, ownedResume, otherCancel], CancellationToken.None);

        // Act
        var claimed = await ClaimAsync(queue, "draining-worker", enqueuedAt, ownedExecutionId);

        // Assert
        var item = Assert.Single(claimed);
        Assert.Equal(ownedCancel.WorkItemId, item.WorkItemId);
        Assert.Equal("draining-worker", item.LeaseOwner);
        Assert.Equal(1, item.Attempts);
        Assert.Null(await ReadLeaseOwnerAsync(ownedResume.WorkItemId));
        Assert.Null(await ReadLeaseOwnerAsync(otherCancel.WorkItemId));
    }

    /// <summary>ほかの Worker が lease 中の work item は、実行 ID を指定しても取得しない。</summary>
    [SkippableFact]
    public async Task ClaimForExecutions_WhenLeaseHeldByOtherWorker_ReturnsEmpty()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var (executionId, _) = await StartTwoParkedExecutionsAsync();
        var enqueuedAt = DateTime.UtcNow;
        var cancel = NewItem(executionId, ExecutionWorkItemKinds.Cancel, enqueuedAt);
        var queue = CreateQueue();
        await queue.EnqueueAsync(cancel, CancellationToken.None);
        await ClaimAsync(queue, "other-worker", enqueuedAt, executionId);

        // Act
        var claimed = await ClaimAsync(queue, "draining-worker", enqueuedAt, executionId);

        // Assert
        Assert.Empty(claimed);
        Assert.Equal("other-worker", await ReadLeaseOwnerAsync(cancel.WorkItemId));
    }

    private ExecutionWorkQueue CreateQueue() =>
        new(Fixture.Factory!.Services.GetRequiredService<IDbContextFactory<CoreDbContext>>());

    private static Task<IReadOnlyList<ExecutionWorkItemRow>> ClaimAsync(
        ExecutionWorkQueue queue,
        string leaseOwner,
        DateTime enqueuedAt,
        Guid executionId) =>
        queue.ClaimForExecutionsAsync(
            leaseOwner,
            enqueuedAt.AddHours(2),
            TimeSpan.FromMinutes(1),
            limit: 10,
            CancelKinds,
            [executionId],
            CancellationToken.None);

    private static ExecutionWorkItemRow NewItem(Guid executionId, string kind, DateTime enqueuedAt) =>
        new()
        {
            WorkItemId = Guid.NewGuid(),
            ExecutionId = executionId,
            Kind = kind,
            Payload = "{}",
            AvailableAt = enqueuedAt.AddHours(1),
            Attempts = 0,
            CreatedAt = enqueuedAt
        };

    private async Task<string?> ReadLeaseOwnerAsync(Guid workItemId)
    {
        await using var db = new CoreDbContext(
            new DbContextOptionsBuilder<CoreDbContext>().UseNpgsql(Fixture.ConnectionString).Options);
        return await db.ExecutionWorkItems.IgnoreQueryFilters()
            .Where(item => item.WorkItemId == workItemId)
            .Select(item => item.LeaseOwner)
            .SingleAsync();
    }

    /// <summary>待機で止まった実行を 2 つ用意する（work item の外部キーを満たすため）。</summary>
    private async Task<(Guid First, Guid Second)> StartTwoParkedExecutionsAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var username = $"user-{suffix}";
        var principalId = await _seeder.SeedUserAsync(username, "Password1!");
        var projectId = await _seeder.SeedProjectWithAccessAsync(
            ScenarioTenantIds.DefaultTenantId,
            principalId,
            ProjectAccessRole.Admin);
        var login = await _http.LoginAsync("default", username, "Password1!");
        using var client = _http.CreateAuthenticatedClient(login.AccessToken, "default");

        using var createResponse = await client.PostAsJsonAsync("/v1/definitions", new
        {
            name = $"scenario-claim-for-executions-{suffix}",
            yaml = WorkflowYamlFixtures.WaitWorkflow(suffix),
            projectId
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var definition = await createResponse.Content.ReadFromJsonAsync<JsonElement>();
        var definitionId = definition.GetProperty("displayId").GetString()!;
        return (await StartParkedExecutionAsync(client, definitionId), await StartParkedExecutionAsync(client, definitionId));
    }

    private static async Task<Guid> StartParkedExecutionAsync(HttpClient client, string definitionId)
    {
        using var startResponse = await client.PostAsJsonAsync("/v1/executions", new { definitionId });
        Assert.Equal(HttpStatusCode.Created, startResponse.StatusCode);
        var started = await startResponse.Content.ReadFromJsonAsync<JsonElement>();
        await ExecutionSettleProbe.WaitUntilAsync(
            client,
            started.GetProperty("displayId").GetString()!,
            snapshot => snapshot.Waits.Count == 1,
            "waits が 1 件");
        return started.GetProperty("resourceId").GetGuid();
    }
}
