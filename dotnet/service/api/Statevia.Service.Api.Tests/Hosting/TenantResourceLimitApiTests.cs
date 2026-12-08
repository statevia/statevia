using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Infrastructure.Persistence;
using Statevia.Service.Api.Tests.Infrastructure;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Statevia.Service.Api.Tests.Hosting;

/// <summary>
/// テナント内の作成件数がテナント上限（ソフトリミット）に達したとき、作成の 4 つのエンドポイントが
/// 422 <c>TENANT_LIMIT_EXCEEDED</c> と <c>details</c>（<c>limitKey</c>・<c>limit</c>）を返すことを確かめる。
/// </summary>
/// <remarks>
/// テスト用のホストは裏の処理（上書きの定期の読み直し）を動かさないので、上書きを直接与える
/// <see cref="FixedTenantLimitResolver"/> に差し替える。上限は、DB のいまの件数に合わせてテストごとに置く。
/// </remarks>
public sealed class TenantResourceLimitApiTests : IClassFixture<SecurityIntegrationWebApplicationFactory>, IDisposable
{
    private const string NodesYaml =
        """
        version: 1
        workflow:
          name: Minimal
        nodes:
          - name: start
            type: start
            next: endNode
          - name: endNode
            type: end
        """;

    private static readonly string[] WriterPermissions =
    [
        "projects.create", "definitions.read", "definitions.write", "executions.read", "executions.write"
    ];

    private readonly SecurityIntegrationWebApplicationFactory _factory;
    private readonly FixedTenantLimitResolver _limits = new();
    private readonly WebApplicationFactory<Statevia.Service.Api.Program> _app;

    /// <summary>新しいインスタンスを初期化する。</summary>
    /// <param name="factory">セキュリティ統合テスト用ファクトリ。</param>
    public TenantResourceLimitApiTests(SecurityIntegrationWebApplicationFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _factory = factory;
        _app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ITenantLimitResolver>();
            services.AddSingleton<ITenantLimitResolver>(_limits);
        }));
    }

    /// <inheritdoc />
    public void Dispose() => _app.Dispose();

    /// <summary>Project の件数が上限に達していると、<c>POST /v1/projects</c> は 422 で、Project は増えない。</summary>
    [Fact]
    public async Task PostProject_WhenProjectCountReachesLimit_ReturnsTenantLimitExceeded()
    {
        // Arrange
        var (client, _) = await CreateWriterWithProjectAsync("limit-project@example.com");
        using var writer = client;
        var before = await CountAsync(db => db.Projects.CountAsync(row => row.TenantId == TestTenantIds.DefaultTenantId));
        _limits.SetOverride(TestTenantIds.DefaultTenantId, TenantLimitCatalog.TenantProjects, before);

        // Act
        using var response = await writer.PostAsJsonAsync(
            new Uri("/v1/projects", UriKind.Relative),
            new { slug = "limit-new-project", displayName = "Limit" });

        // Assert
        await AssertTenantLimitExceededAsync(response, "tenant.projects", before);
        Assert.Equal(
            before,
            await CountAsync(db => db.Projects.CountAsync(row => row.TenantId == TestTenantIds.DefaultTenantId)));
    }

    /// <summary>Project の件数が上限より 1 少ないときは、<c>POST /v1/projects</c> は 201 で作成できる。</summary>
    [Fact]
    public async Task PostProject_WhenProjectCountIsOneBelowLimit_ReturnsCreated()
    {
        // Arrange
        var (client, _) = await CreateWriterWithProjectAsync("limit-project-below@example.com");
        using var writer = client;
        var before = await CountAsync(db => db.Projects.CountAsync(row => row.TenantId == TestTenantIds.DefaultTenantId));
        _limits.SetOverride(TestTenantIds.DefaultTenantId, TenantLimitCatalog.TenantProjects, before + 1);

        // Act
        using var response = await writer.PostAsJsonAsync(
            new Uri("/v1/projects", UriKind.Relative),
            new { slug = "limit-below-project", displayName = "Below" });

        // Assert
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    /// <summary>使っている定義の件数が上限に達していると、<c>POST /v1/definitions</c> は 422 で、定義は増えない。</summary>
    [Fact]
    public async Task PostDefinition_WhenDefinitionCountReachesLimit_ReturnsTenantLimitExceeded()
    {
        // Arrange
        var (client, projectId) = await CreateWriterWithProjectAsync("limit-definition@example.com");
        using var writer = client;
        await SeedDefinitionAsync(projectId, deleted: false);
        var before = await CountActiveDefinitionsAsync();
        _limits.SetOverride(TestTenantIds.DefaultTenantId, TenantLimitCatalog.TenantDefinitions, before);

        // Act
        using var response = await writer.PostAsJsonAsync(
            new Uri("/v1/definitions", UriKind.Relative),
            new { name = "limit-new-definition", yaml = NodesYaml, projectId });

        // Assert
        await AssertTenantLimitExceededAsync(response, "tenant.definitions", before);
        Assert.Equal(before, await CountActiveDefinitionsAsync());
    }

    /// <summary>
    /// 使っている定義の件数が上限に達していると、<c>POST /v1/definitions/{definitionId}/restore</c> は 422 で、
    /// 定義は削除済みのままになる。
    /// </summary>
    [Fact]
    public async Task PostDefinitionRestore_WhenDefinitionCountReachesLimit_ReturnsTenantLimitExceeded()
    {
        // Arrange
        var (client, projectId) = await CreateWriterWithProjectAsync("limit-restore@example.com");
        using var writer = client;
        await SeedDefinitionAsync(projectId, deleted: false);
        var deletedId = await SeedDefinitionAsync(projectId, deleted: true);
        var before = await CountActiveDefinitionsAsync();
        _limits.SetOverride(TestTenantIds.DefaultTenantId, TenantLimitCatalog.TenantDefinitions, before);

        // Act
        using var response = await writer.PostAsync(
            new Uri($"/v1/definitions/{deletedId}/restore", UriKind.Relative),
            content: null);

        // Assert
        await AssertTenantLimitExceededAsync(response, "tenant.definitions", before);
        Assert.Equal(before, await CountActiveDefinitionsAsync());
    }

    /// <summary>使っている定期実行の件数が上限に達していると、<c>POST /v1/schedules</c> は 422 で、定期実行は増えない。</summary>
    [Fact]
    public async Task PostSchedule_WhenScheduleCountReachesLimit_ReturnsTenantLimitExceeded()
    {
        // Arrange
        var (client, projectId) = await CreateWriterWithProjectAsync("limit-schedule@example.com");
        using var writer = client;
        var definitionId = await SeedDefinitionAsync(projectId, deleted: false);
        var runAsPrincipalId = await SeedRunAsServiceAccountAsync(projectId);
        await SeedScheduleAsync(definitionId, runAsPrincipalId);
        var before = await CountTenantSchedulesAsync();
        _limits.SetOverride(TestTenantIds.DefaultTenantId, TenantLimitCatalog.TenantSchedules, before);

        // Act
        using var response = await writer.PostAsJsonAsync(
            new Uri("/v1/schedules", UriKind.Relative),
            new
            {
                name = "limit-new-schedule",
                definitionId = definitionId.ToString("D"),
                cronExpression = "0 3 * * *",
                timeZone = "Asia/Tokyo",
                runAsPrincipalId
            });

        // Assert
        await AssertTenantLimitExceededAsync(response, "tenant.schedules", before);
        Assert.Equal(before, await CountTenantSchedulesAsync());
    }

    /// <summary>応答が 422 <c>TENANT_LIMIT_EXCEEDED</c> で、<c>details</c> が達した上限のキーと件数であることを確かめる。</summary>
    private static async Task AssertTenantLimitExceededAsync(HttpResponseMessage response, string limitKey, int limit)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{(int)response.StatusCode}: {body}");
        using var document = JsonDocument.Parse(body);
        var error = document.RootElement.GetProperty("error");
        var details = error.GetProperty("details");
        Assert.Equal(
            ("TENANT_LIMIT_EXCEEDED", $"The tenant limit '{limitKey}' ({limit}) has been reached.", limitKey, limit),
            (
                error.GetProperty("code").GetString(),
                error.GetProperty("message").GetString(),
                details.GetProperty("limitKey").GetString(),
                details.GetProperty("limit").GetInt32()));
    }

    /// <summary>作成に要る権限を持つユーザーと、そのユーザーが admin の Project を作り、認証済みのクライアントを返す。</summary>
    private async Task<(HttpClient Client, Guid ProjectId)> CreateWriterWithProjectAsync(string loginIdentifier)
    {
        var principalId = await _factory.SeedUserWithPermissionsAsync(loginIdentifier, "password", WriterPermissions);
        var projectId = Guid.NewGuid();
        await using (var db = await CreateDbContextAsync())
        {
            db.Projects.Add(new ProjectRow
            {
                ProjectId = projectId,
                TenantId = TestTenantIds.DefaultTenantId,
                Slug = $"p{projectId:N}"[..16],
                DisplayName = "limit",
                CreatedAt = DateTime.UtcNow
            });
            ProjectTestData.GrantAccess(db, projectId, principalId, ProjectAccessRole.Admin);
            await db.SaveChangesAsync();
        }

        var client = _app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            _factory.IssueBearerToken(principalId));
        client.DefaultRequestHeaders.Add("X-Tenant-Id", "default");
        client.DefaultRequestHeaders.Add("X-Idempotency-Key", Guid.NewGuid().ToString("D"));
        return (client, projectId);
    }

    /// <summary>Project に定義を 1 つ足す。<paramref name="deleted"/> なら論理削除済みにする。</summary>
    private async Task<Guid> SeedDefinitionAsync(Guid projectId, bool deleted)
    {
        var definitionId = Guid.NewGuid();
        await using var db = await CreateDbContextAsync();
        var (definition, _) = DefinitionTestData.AddDefinitionWithVersion(
            db,
            TestTenantIds.DefaultTenantId,
            definitionId,
            $"d{definitionId:N}"[..12],
            projectId);
        definition.DeletedAt = deleted ? DateTime.UtcNow : null;
        await db.SaveChangesAsync();
        return definitionId;
    }

    /// <summary>
    /// <c>executions.write</c> を持つ有効な ServiceAccount を作り、Project に executor で所属させる
    /// （有効な定期実行の発火準備検査を通すため）。
    /// </summary>
    private async Task<Guid> SeedRunAsServiceAccountAsync(Guid projectId)
    {
        await _factory.SeedApiKeyWithPermissionsAsync("executions.write");
        await using var db = await CreateDbContextAsync();
        var principalId = await db.Principals.IgnoreQueryFilters()
            .Where(row => row.TenantId == TestTenantIds.DefaultTenantId
                && row.PrincipalType == PrincipalType.ServiceAccount)
            .OrderByDescending(row => row.CreatedAt)
            .Select(row => row.PrincipalId)
            .FirstAsync();
        ProjectTestData.GrantAccess(db, projectId, principalId, ProjectAccessRole.Executor);
        await db.SaveChangesAsync();
        return principalId;
    }

    /// <summary>テナントの定期実行を 1 つ足す（件数の下限が 1 なので、上限に達した状態を作るのに要る）。</summary>
    private async Task SeedScheduleAsync(Guid definitionId, Guid runAsPrincipalId)
    {
        var now = DateTime.UtcNow;
        var scheduleId = Guid.NewGuid();
        await using var db = await CreateDbContextAsync();
        db.ExecutionSchedules.Add(new ExecutionScheduleRow
        {
            ScheduleId = scheduleId,
            TenantId = TestTenantIds.DefaultTenantId,
            DefinitionId = definitionId,
            RunAsPrincipalId = runAsPrincipalId,
            CreatedByPrincipalId = runAsPrincipalId,
            Name = $"s{scheduleId:N}"[..16],
            CronExpression = "0 3 * * *",
            TimeZone = "UTC",
            OverlapPolicy = "skip",
            Enabled = false,
            NextFireAt = now.AddHours(1),
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();
    }

    private Task<int> CountActiveDefinitionsAsync() =>
        CountAsync(db => db.Definitions.IgnoreQueryFilters()
            .CountAsync(row => row.TenantId == TestTenantIds.DefaultTenantId && row.DeletedAt == null));

    private Task<int> CountTenantSchedulesAsync() =>
        CountAsync(db => db.ExecutionSchedules.IgnoreQueryFilters()
            .CountAsync(row => row.TenantId == TestTenantIds.DefaultTenantId
                && row.DeletedAt == null
                && row.JobKey == null));

    private async Task<int> CountAsync(Func<CoreDbContext, Task<int>> count)
    {
        await using var db = await CreateDbContextAsync();
        return await count(db);
    }

    private async Task<CoreDbContext> CreateDbContextAsync()
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<CoreDbContext>>();
        return await dbFactory.CreateDbContextAsync();
    }
}
