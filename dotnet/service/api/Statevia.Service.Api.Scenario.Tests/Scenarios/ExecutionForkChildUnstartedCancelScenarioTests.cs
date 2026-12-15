using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>
/// 開始前に Cancel された物理 Fork の子が、枝の状態を書いて親へ知らせ、親の合流が待ち続けないことを、PostgreSQL・API 内 Worker・Engine・投影を通して確かめるシナリオ。
/// </summary>
/// <remarks>
/// <para>子は作られた直後に Worker が開始するので、そのままでは開始前に Cancel できない。
/// テストの間だけ、枝 <see cref="HeldBranchState"/> の Start の work item を作られたときに 1 時間先へ延ばすトリガーを DB に置き、子を開始前のまま止める。
/// Cancel は Start とは別の枠で取られるので、止めた子の Cancel は開始前の Cancel の経路を通る。</para>
/// <para>収束は固定 Sleep ではなく poll で待つ。実行の状態は <see cref="ExecutionSettleProbe"/> で API 越しに待つ。枝の行は API 越しには見えないので、DB を直接 poll する（<see cref="WaitForBranchStatusAsync"/>）。</para>
/// </remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class ExecutionForkChildUnstartedCancelScenarioTests : ScenarioTestBase
{
    private const string HeldBranchState = "HeldUnstarted";
    private const string QuickBranchState = "Quick";
    private const string CanceledStatus = "CANCELED";
    private const string FailedStatus = "FAILED";
    private const string HoldTriggerName = "scenario_hold_unstarted_fork_child";
    private const string HoldFunctionName = "scenario_hold_unstarted_fork_child_fn";

    private readonly ScenarioDatabaseSeeder _seeder;
    private readonly ScenarioHttpClient _http;

    /// <summary>テストクラスを初期化する。</summary>
    /// <param name="fixture">PostgreSQL コンテナフィクスチャ。</param>
    /// <param name="output">xUnit テスト出力ヘルパー。</param>
    public ExecutionForkChildUnstartedCancelScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _seeder = new ScenarioDatabaseSeeder(fixture.ConnectionString);
        _http = new ScenarioHttpClient(fixture.Factory!);
    }

    /// <summary>
    /// 開始前の子だけを Cancel すると、枝が Cancelled になり、もう 1 つの子が終わった後に親が合流を判定して終端に進む
    /// （以前は枝が Running のまま残り、親が待ち続けた）。
    /// </summary>
    [SkippableFact]
    public async Task CancelUnstartedChild_ParentReachesTerminal()
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var hold = await HoldBranchStartAsync();
        using var arrangement = await ArrangeAsync();
        var parent = await StartAsync(arrangement);
        await WaitForBranchStatusAsync(parent.ResourceId, QuickBranchState, "Completed");
        var held = await ReadBranchAsync(parent.ResourceId, HeldBranchState);

        // Act
        using var cancel = await CancelAsync(arrangement, held.ExecutionId.ToString("D"));

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
        var settled = await ExecutionSettleProbe.WaitUntilAsync(
            arrangement.Client,
            parent.DisplayId,
            snapshot => snapshot.Status is CanceledStatus or FailedStatus,
            "親が終端");
        Assert.Equal(CanceledStatus, settled.Status);
        Assert.Equal("Cancelled", (await ReadBranchAsync(parent.ResourceId, HeldBranchState)).Status);
    }

    /// <summary>
    /// 親を Cancel して開始前の子へ連鎖しても、親と子が終端になり、子の枝も Cancelled になる（以前は枝が Running のまま残った）。
    /// </summary>
    [SkippableFact]
    public async Task CancelParent_CascadesToUnstartedChild_MarksBranchCancelled()
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var hold = await HoldBranchStartAsync();
        using var arrangement = await ArrangeAsync();
        var parent = await StartAsync(arrangement);
        await WaitForBranchStatusAsync(parent.ResourceId, QuickBranchState, "Completed");

        // Act
        using var cancel = await CancelAsync(arrangement, parent.DisplayId);

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
        var settled = await ExecutionSettleProbe.WaitUntilAsync(
            arrangement.Client,
            parent.DisplayId,
            snapshot => snapshot.Status is CanceledStatus or FailedStatus,
            "親が終端");
        Assert.Equal(CanceledStatus, settled.Status);
        await WaitForBranchStatusAsync(parent.ResourceId, HeldBranchState, "Cancelled");
    }

    /// <summary>
    /// 分岐した 2 つの noop の枝（<see cref="QuickBranchState"/> と <see cref="HeldBranchState"/>）が合流して終わる定義を返す。
    /// </summary>
    /// <param name="nameSuffix">定義名に付ける一意のサフィックス。</param>
    /// <returns>YAML 文字列。</returns>
    private static string ForkQuickAndHeldWorkflow(string nameSuffix) => $"""
        workflow:
          name: scenario-fork-unstarted-cancel-{nameSuffix}
        states:
          Start:
            on:
              Completed:
                fork: [{QuickBranchState}, {HeldBranchState}]
          {QuickBranchState}:
            on:
              Completed:
                next: Join1
          {HeldBranchState}:
            on:
              Completed:
                next: Join1
          Join1:
            join:
              all: [{QuickBranchState}, {HeldBranchState}]
            on:
              Joined:
                next: End
          End:
            on:
              Completed:
                end: true
        """;

    /// <summary>
    /// 枝 <see cref="HeldBranchState"/> の Start の work item を、作られたときに 1 時間先へ延ばすトリガーを置く。
    /// 返り値を破棄するとトリガーを消す。
    /// </summary>
    /// <returns>トリガーを消すための破棄可能なオブジェクト。</returns>
    private async Task<IAsyncDisposable> HoldBranchStartAsync()
    {
        await ExecuteSqlAsync($"""
            CREATE OR REPLACE FUNCTION {HoldFunctionName}() RETURNS trigger AS $$
            BEGIN
              IF NEW.kind = 'Start' AND (NEW.payload::jsonb -> 'request' ->> 'initialState') = '{HeldBranchState}' THEN
                NEW.available_at := now() + interval '1 hour';
              END IF;
              RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            DROP TRIGGER IF EXISTS {HoldTriggerName} ON execution_work_items;
            CREATE TRIGGER {HoldTriggerName} BEFORE INSERT ON execution_work_items
              FOR EACH ROW EXECUTE FUNCTION {HoldFunctionName}();
            """);
        return new AsyncRelease(() => ExecuteSqlAsync($"""
            DROP TRIGGER IF EXISTS {HoldTriggerName} ON execution_work_items;
            DROP FUNCTION IF EXISTS {HoldFunctionName}();
            """));
    }

    /// <summary>テスト用の SQL を実行する（パラメーターを取らない固定の文だけに使う）。</summary>
    /// <param name="sql">実行する SQL。</param>
    private async Task ExecuteSqlAsync(string sql)
    {
        using var scope = Fixture.Factory!.Services.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<CoreDbContext>>();
        await using var context = await dbFactory.CreateDbContextAsync();
        await context.Database.ExecuteSqlRawAsync(sql);
    }

    /// <summary>親の指定の枝の行を読む。</summary>
    /// <param name="parentExecutionId">親の実行 ID。</param>
    /// <param name="branchState">枝の先頭の State 名。</param>
    /// <returns>枝の行。</returns>
    private async Task<ExecutionBranchRow> ReadBranchAsync(Guid parentExecutionId, string branchState)
    {
        using var scope = Fixture.Factory!.Services.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<CoreDbContext>>();
        await using var context = await dbFactory.CreateDbContextAsync();
        return await context.ExecutionBranches
            .AsNoTracking()
            .SingleAsync(row => row.ParentExecutionId == parentExecutionId && row.BranchState == branchState);
    }

    /// <summary>
    /// 親の指定の枝が指定の状態になるまで、<see cref="ExecutionSettleProbe.DefaultTimeout"/> を上限に待ち、子の実行 ID を返す。
    /// 枝の行は API 越しの観測では見えないので、DB を直接読む。
    /// </summary>
    /// <param name="parentExecutionId">親の実行 ID。</param>
    /// <param name="branchState">枝の先頭の State 名。</param>
    /// <param name="status">待つ枝の状態。</param>
    /// <returns>子の実行 ID。</returns>
    private async Task<Guid> WaitForBranchStatusAsync(Guid parentExecutionId, string branchState, string status)
    {
        var deadline = DateTime.UtcNow + ExecutionSettleProbe.DefaultTimeout;
        while (true)
        {
            using var scope = Fixture.Factory!.Services.CreateScope();
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<CoreDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            var branch = await context.ExecutionBranches
                .AsNoTracking()
                .SingleOrDefaultAsync(row => row.ParentExecutionId == parentExecutionId && row.BranchState == branchState);
            if (branch is not null && branch.Status == status)
                return branch.ExecutionId;
            if (DateTime.UtcNow >= deadline)
                Assert.Fail($"枝 {branchState} が {status} にならなかった（最後に読んだ状態: {branch?.Status ?? "行なし"}）。");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    /// <summary>利用者・Project・定義を作り、ログイン済みのクライアントを返す。</summary>
    /// <returns>クライアントと定義の表示 ID。</returns>
    private async Task<Arrangement> ArrangeAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var username = $"forkcancel-{suffix}";
        var principalId = await _seeder.SeedUserAsync(username, "Password1!");
        var projectId = await _seeder.SeedProjectWithAccessAsync(
            ScenarioTenantIds.DefaultTenantId,
            principalId,
            ProjectAccessRole.Admin);
        var login = await _http.LoginAsync("default", username, "Password1!");
        var client = _http.CreateAuthenticatedClient(login.AccessToken, "default");
        var createResponse = await client.PostAsJsonAsync("/v1/definitions", new
        {
            name = $"scenario-fork-unstarted-cancel-{suffix}",
            yaml = ForkQuickAndHeldWorkflow(suffix),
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

    /// <summary>実行の Cancel を送る。</summary>
    /// <param name="arrangement">クライアントと定義。</param>
    /// <param name="executionId">実行の表示 ID または実行 ID。</param>
    /// <returns>応答。</returns>
    private static Task<HttpResponseMessage> CancelAsync(Arrangement arrangement, string executionId) =>
        arrangement.Client.PostAsJsonAsync($"/v1/executions/{executionId}/cancel", new { });

    /// <summary>開始した実行。</summary>
    /// <param name="DisplayId">表示 ID。</param>
    /// <param name="ResourceId">実行 ID。</param>
    private sealed record StartedExecution(string DisplayId, Guid ResourceId);

    /// <summary>破棄のときに非同期の後始末を 1 回だけ行う。</summary>
    /// <param name="release">後始末。</param>
    private sealed class AsyncRelease(Func<Task> release) : IAsyncDisposable
    {
        /// <inheritdoc />
        public async ValueTask DisposeAsync() => await release();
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
