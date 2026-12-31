using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using Statevia.Service.Api.Services;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>
/// 同期で完了する組み込み Action（no-op）だけの終わらない循環が、Worker のプロセスを落とさず、Cancel で止まることを、PostgreSQL・API 内 Worker・Engine を通して確かめるシナリオ。
/// </summary>
/// <remarks>スタックがあふれると、テストの失敗ではなくテストのプロセスごと落ちる。</remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class ExecutionSynchronousLoopScenarioTests : ScenarioTestBase
{
    private readonly ScenarioDatabaseSeeder _seeder;
    private readonly ScenarioHttpClient _http;

    /// <summary>テストクラスを初期化する。</summary>
    /// <param name="fixture">PostgreSQL コンテナフィクスチャ。</param>
    /// <param name="output">xUnit テスト出力ヘルパー。</param>
    public ExecutionSynchronousLoopScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _seeder = new ScenarioDatabaseSeeder(fixture.ConnectionString);
        _http = new ScenarioHttpClient(fixture.Factory!);
    }

    /// <summary>ステップごとに渡し先を待つ通常の Worker で、循環が進み、Cancel で CANCELED になる。</summary>
    [SkippableFact]
    public async Task NoopLoop_WhenCanceled_Stops()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var (client, displayId) = await StartLoopAsync();

        try
        {
            await WaitUntilLoopingAsync(client, displayId);

            // Act
            using var response = await client.PostAsJsonAsync($"/v1/executions/{displayId}/cancel", new { });

            // Assert
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            await WaitUntilCanceledAsync(client, displayId);
        }
        finally
        {
            await StopLoopAsync(client, displayId);
        }
    }

    /// <summary>
    /// 循環の途中で Host が Engine の渡し先と通知を外しても（プロセスの停止処理と同じ。以後は保存を待たず、すべて同期で進む）、
    /// プロセスは落ちずに、Cancel で CANCELED になる。
    /// </summary>
    [SkippableFact]
    public async Task NoopLoop_WhenHandlersRemovedThenCanceled_StopsWithoutCrashing()
    {
        // Arrange
        SkipIfDockerUnavailable();
        var (client, displayId) = await StartLoopAsync();
        var registration = Fixture.Factory!.Services.GetServices<IHostedService>()
            .OfType<EngineHandlerRegistrationService>()
            .Single();

        try
        {
            await WaitUntilLoopingAsync(client, displayId);

            // Act
            await registration.StopAsync(CancellationToken.None);

            // 同期だけで進む間隔を空ける。修正前は、この間にスタックがあふれてプロセスごと落ちた。
            await Task.Delay(TimeSpan.FromSeconds(3));
            using var response = await client.PostAsJsonAsync($"/v1/executions/{displayId}/cancel", new { });

            // Assert
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            await WaitUntilCanceledAsync(client, displayId);
        }
        finally
        {
            // 同じ Host を使うほかのシナリオのために、渡し先と通知を戻す。
            await registration.StartAsync(CancellationToken.None);
            await StopLoopAsync(client, displayId);
        }
    }

    private static async Task WaitUntilLoopingAsync(HttpClient client, string displayId) =>
        await ExecutionSettleProbe.WaitUntilAsync(client, displayId, observed => observed.Nodes.Count >= 20, "循環の開始");

    /// <summary>途中で失敗したときに、終わらない循環を共有の Host に残さない。取り消し済みなら何も変わらないので、応答は見ない。</summary>
    private static async Task StopLoopAsync(HttpClient client, string displayId)
    {
        using var ignored = await client.PostAsJsonAsync($"/v1/executions/{displayId}/cancel", new { });
    }

    private static async Task WaitUntilCanceledAsync(HttpClient client, string displayId) =>
        await ExecutionSettleProbe.WaitUntilAsync(
            client,
            displayId,
            observed => observed.Status is "CANCELED",
            "取り消しの終端",
            timeout: TimeSpan.FromSeconds(60),
            acceptLaggingGraph: true);

    /// <summary>終わらない循環の実行を始める。呼び出し側が <see cref="StopLoopAsync"/> で止める。</summary>
    private async Task<(HttpClient Client, string DisplayId)> StartLoopAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var username = $"syncloop-{suffix}";
        var principalId = await _seeder.SeedUserAsync(username, "Password1!");
        var projectId = await _seeder.SeedProjectWithAccessAsync(
            ScenarioTenantIds.DefaultTenantId,
            principalId,
            ProjectAccessRole.Admin);
        var login = await _http.LoginAsync("default", username, "Password1!");
        var client = _http.CreateAuthenticatedClient(login.AccessToken, "default");
        using var created = await client.PostAsJsonAsync(
            "/v1/definitions",
            new { name = $"scenario-sync-loop-{suffix}", yaml = LoopWorkflow(suffix), projectId });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var definition = await created.Content.ReadFromJsonAsync<JsonElement>();
        using var started = await client.PostAsJsonAsync(
            "/v1/executions",
            new { definitionId = definition.GetProperty("displayId").GetString(), input = (object?)null });
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var execution = await started.Content.ReadFromJsonAsync<JsonElement>();
        return (client, execution.GetProperty("displayId").GetString()!);
    }

    // no-op は失敗しないので Done には着かない。終端へ着く遷移が無い定義は検証で拒まれるので置いている。
    private static string LoopWorkflow(string suffix) => $$"""
        workflow:
          name: scenario-sync-loop-{{suffix}}
        states:
          A:
            action: statevia.action.builtin.execution.noop
            on: { Completed: { next: B } }
          B:
            action: statevia.action.builtin.execution.noop
            on: { Completed: { next: A }, Failed: { next: Done } }
          Done:
            on: { Completed: { end: true } }
        """;
}
