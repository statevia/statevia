using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Statevia.Service.Api.Scenario.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Scenarios;

/// <summary>
/// ネストした物理 Fork（祖父 → 中間の子 → 孫）で、中間の子が Engine の投影を通らずに終端しても、
/// 祖父の枝が終端の状態になり、祖父の合流が待ち続けないことを確かめるシナリオ。
/// </summary>
/// <remarks>
/// <para>定義は、祖父が <see cref="MidBranchState"/> と <see cref="QuickBranchState"/> に分岐し、<see cref="MidBranchState"/> の子がさらに
/// <see cref="Inner1State"/> と <see cref="Inner2State"/> に分岐する。孫はどちらも Wait で止まるので、中間の子は物理合流を待ち続ける。</para>
/// <para>中間の子を終端にする経路は 3 つ。孫の Cancel による合流の失敗、Fork の展開のリトライの上限、中間の子そのものへの Cancel。</para>
/// </remarks>
[Trait("Category", "Scenario")]
[Collection(nameof(PostgresScenarioCollection))]
public sealed class ExecutionNestedForkMiddleChildTerminalScenarioTests : ScenarioTestBase
{
    private const string MidBranchState = "Mid";
    private const string QuickBranchState = "Quick";
    private const string Inner1State = "Inner1";
    private const string Inner2State = "Inner2";
    private const string CanceledStatus = "CANCELED";
    private const string FailedStatus = "FAILED";
    private const string FailTriggerName = "scenario_fail_inner_branch_insert";
    private const string FailFunctionName = "scenario_fail_inner_branch_insert_fn";
    private static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(30);

    private readonly ScenarioDatabaseSeeder _seeder;
    private readonly ScenarioHttpClient _http;

    /// <summary>テストクラスを初期化する。</summary>
    /// <param name="fixture">PostgreSQL コンテナフィクスチャ。</param>
    /// <param name="output">xUnit テスト出力ヘルパー。</param>
    public ExecutionNestedForkMiddleChildTerminalScenarioTests(PostgresScenarioFixture fixture, ITestOutputHelper output)
        : base(fixture, output)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _seeder = new ScenarioDatabaseSeeder(fixture.ConnectionString);
        _http = new ScenarioHttpClient(fixture.Factory!);
    }

    /// <summary>
    /// 経路 1: 孫を Cancel して中間の子の合流が失敗すると、中間の子が Cancelled になり、祖父の枝も Cancelled になって祖父が終端に進む。
    /// </summary>
    [SkippableFact]
    public async Task CancelGrandchild_MiddleJoinFails_GrandparentReachesTerminal()
    {
        // Arrange
        SkipIfDockerUnavailable();
        using var arrangement = await ArrangeAsync();
        var root = await StartAsync(arrangement);
        await WaitForBranchStatusAsync(root.ResourceId, QuickBranchState, "Completed");
        var midId = await WaitForBranchStatusAsync(root.ResourceId, MidBranchState, "Running");
        var inner1Id = await WaitForBranchStatusAsync(midId, Inner1State, "Running");
        await WaitForBranchStatusAsync(midId, Inner2State, "Running");
        await WaitForWaitRowAsync(inner1Id);

        // Act
        using var cancel = await CancelAsync(arrangement, inner1Id.ToString("D"));

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
        await AssertGrandparentSettlesAsync(arrangement, root, midId);
    }

    /// <summary>
    /// 経路 2: 中間の子の Fork の展開がリトライの上限に達すると、中間の子が Failed になり、祖父の枝も Failed になって祖父が終端に進む。
    /// </summary>
    /// <remarks>孫の枝の行の挿入を DB のトリガーで失敗させて、展開を毎回失敗させる。</remarks>
    [SkippableFact]
    public async Task MiddleForkExpansionExhausted_GrandparentReachesTerminal()
    {
        // Arrange
        SkipIfDockerUnavailable();
        await using var failInner = await FailInnerBranchInsertAsync();
        using var arrangement = await ArrangeAsync();

        // Act
        var root = await StartAsync(arrangement);

        // Assert
        var midId = await WaitForBranchStatusAsync(root.ResourceId, MidBranchState, "Running");
        await AssertGrandparentSettlesAsync(arrangement, root, midId);
    }

    /// <summary>
    /// 経路 3: 物理合流を待つ中間の子を Cancel すると、中間の子が Cancelled になり、祖父の枝も Cancelled になって祖父が終端に進む。
    /// </summary>
    [SkippableFact]
    public async Task CancelMiddleChildWaitingJoin_GrandparentReachesTerminal()
    {
        // Arrange
        SkipIfDockerUnavailable();
        using var arrangement = await ArrangeAsync();
        var root = await StartAsync(arrangement);
        await WaitForBranchStatusAsync(root.ResourceId, QuickBranchState, "Completed");
        var midId = await WaitForBranchStatusAsync(root.ResourceId, MidBranchState, "Running");
        var inner1Id = await WaitForBranchStatusAsync(midId, Inner1State, "Running");
        var inner2Id = await WaitForBranchStatusAsync(midId, Inner2State, "Running");
        await WaitForWaitRowAsync(inner1Id);
        await WaitForWaitRowAsync(inner2Id);

        // Act
        using var cancel = await CancelAsync(arrangement, midId.ToString("D"));

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
        await AssertGrandparentSettlesAsync(arrangement, root, midId);
    }

    /// <summary>
    /// 祖父が終端になり、中間の子の枝が Running でないことを確かめる。収束しなければ、実行と枝の状態を出力してから失敗させる。
    /// </summary>
    /// <param name="arrangement">クライアントと定義。</param>
    /// <param name="root">祖父の実行。</param>
    /// <param name="midId">中間の子の実行 ID。</param>
    private async Task AssertGrandparentSettlesAsync(Arrangement arrangement, StartedExecution root, Guid midId)
    {
        try
        {
            var settled = await ExecutionSettleProbe.WaitUntilAsync(
                arrangement.Client,
                root.DisplayId,
                snapshot => snapshot.Status is CanceledStatus or FailedStatus,
                "祖父が終端",
                SettleTimeout);
            Assert.Contains(settled.Status, new[] { CanceledStatus, FailedStatus });
            Assert.NotEqual("Running", (await ReadBranchAsync(root.ResourceId, MidBranchState)).Status);
        }
        finally
        {
            await DumpTreeAsync(root.ResourceId, midId);
        }
    }

    /// <summary>祖父・中間の子・孫の実行の状態と枝の行をテスト出力に書く（再現の記録用）。</summary>
    /// <param name="rootId">祖父の実行 ID。</param>
    /// <param name="midId">中間の子の実行 ID。</param>
    private async Task DumpTreeAsync(Guid rootId, Guid midId)
    {
        using var scope = Fixture.Factory!.Services.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<CoreDbContext>>();
        await using var context = await dbFactory.CreateDbContextAsync();
        var branchRows = await context.ExecutionBranches
            .AsNoTracking()
            .Where(row => row.ParentExecutionId == rootId || row.ParentExecutionId == midId)
            .ToListAsync();
        var ids = branchRows.Select(row => row.ExecutionId).Append(rootId).Distinct().ToList();
        var executionRows = await context.Executions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(row => ids.Contains(row.ExecutionId))
            .ToListAsync();
        foreach (var execution in executionRows)
        {
            var role = execution.ExecutionId == rootId ? "root" : execution.ExecutionId == midId ? "mid" : "child";
            Output.WriteLine($"execution {role} {execution.ExecutionId} status={execution.Status}");
        }

        foreach (var branch in branchRows)
        {
            var parentRole = branch.ParentExecutionId == rootId ? "root" : "mid";
            Output.WriteLine($"branch parent={parentRole} state={branch.BranchState} child={branch.ExecutionId} status={branch.Status}");
        }
    }

    /// <summary>
    /// 祖父が <see cref="MidBranchState"/> と <see cref="QuickBranchState"/> に分岐し、<see cref="MidBranchState"/> がさらに 2 つの Wait の孫に分岐する定義を返す。
    /// </summary>
    /// <param name="nameSuffix">定義名に付ける一意のサフィックス。</param>
    /// <returns>YAML 文字列。</returns>
    private static string NestedForkWorkflow(string nameSuffix) => $"""
        workflow:
          name: scenario-nested-fork-mid-{nameSuffix}
        states:
          Start:
            on:
              Completed:
                fork: [{MidBranchState}, {QuickBranchState}]
          {MidBranchState}:
            on:
              Completed:
                fork: [{Inner1State}, {Inner2State}]
          {Inner1State}:
            wait:
              events:
                Go1: InnerJoin
          {Inner2State}:
            wait:
              events:
                Go2: InnerJoin
          InnerJoin:
            join:
              all: [{Inner1State}, {Inner2State}]
            on:
              Joined:
                next: MidDone
          MidDone:
            on:
              Completed:
                next: OuterJoin
          {QuickBranchState}:
            on:
              Completed:
                next: OuterJoin
          OuterJoin:
            join:
              all: [{MidBranchState}, {QuickBranchState}]
            on:
              Joined:
                next: End
          End:
            on:
              Completed:
                end: true
        """;

    /// <summary>
    /// 孫の枝（<see cref="Inner1State"/>）の行の挿入を失敗させるトリガーを置く。返り値を破棄するとトリガーを消す。
    /// </summary>
    /// <returns>トリガーを消すための破棄可能なオブジェクト。</returns>
    private async Task<IAsyncDisposable> FailInnerBranchInsertAsync()
    {
        await ExecuteSqlAsync($"""
            CREATE OR REPLACE FUNCTION {FailFunctionName}() RETURNS trigger AS $$
            BEGIN
              IF NEW.branch_state = '{Inner1State}' THEN
                RAISE EXCEPTION 'scenario: inner branch insert blocked';
              END IF;
              RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            DROP TRIGGER IF EXISTS {FailTriggerName} ON execution_branches;
            CREATE TRIGGER {FailTriggerName} BEFORE INSERT ON execution_branches
              FOR EACH ROW EXECUTE FUNCTION {FailFunctionName}();
            """);
        return new AsyncRelease(() => ExecuteSqlAsync($"""
            DROP TRIGGER IF EXISTS {FailTriggerName} ON execution_branches;
            DROP FUNCTION IF EXISTS {FailFunctionName}();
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
    /// 親の指定の枝が指定の状態になるまで待ち、子の実行 ID を返す。枝の行は API 越しには見えないので DB を直接読む。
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

    /// <summary>実行が Wait に入り、待機の行ができるまで待つ（開始前の Cancel の経路を通らないようにする）。</summary>
    /// <param name="executionId">実行 ID。</param>
    private async Task WaitForWaitRowAsync(Guid executionId)
    {
        var deadline = DateTime.UtcNow + ExecutionSettleProbe.DefaultTimeout;
        while (true)
        {
            using var scope = Fixture.Factory!.Services.CreateScope();
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<CoreDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            if (await context.ExecutionWaits.AsNoTracking().AnyAsync(row => row.ExecutionId == executionId))
                return;
            if (DateTime.UtcNow >= deadline)
                Assert.Fail($"実行 {executionId} の待機の行ができなかった。");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    /// <summary>利用者・Project・定義を作り、ログイン済みのクライアントを返す。</summary>
    /// <returns>クライアントと定義の表示 ID。</returns>
    private async Task<Arrangement> ArrangeAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var username = $"nestedfork-{suffix}";
        var principalId = await _seeder.SeedUserAsync(username, "Password1!");
        var projectId = await _seeder.SeedProjectWithAccessAsync(
            ScenarioTenantIds.DefaultTenantId,
            principalId,
            ProjectAccessRole.Admin);
        var login = await _http.LoginAsync("default", username, "Password1!");
        var client = _http.CreateAuthenticatedClient(login.AccessToken, "default");
        var createResponse = await client.PostAsJsonAsync("/v1/definitions", new
        {
            name = $"scenario-nested-fork-mid-{suffix}",
            yaml = NestedForkWorkflow(suffix),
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
