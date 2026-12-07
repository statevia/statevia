using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Infrastructure.Persistence;

namespace Statevia.Service.Api.Tests.Infrastructure.Security;

/// <summary>
/// ブートストラップ CLI の <c>limit</c> の本体（<see cref="TenantLimitBootstrap"/>）が、検証に通った上書きだけを書き、検証に落ちたときは上書きを変えないことを確かめる（要件 1）。
/// </summary>
public sealed class TenantLimitBootstrapTests
{
    private static TenantLimitBootstrap Create(SqliteTestDatabase database, TenantLimitCeilingOptions? ceiling = null) =>
        new(
            database.Factory,
            new PlatformDataAccess(database.Factory, new DefaultIdGenerator()),
            TenantLimitDeployment.Create(null, null, null, 60, ceiling ?? new TenantLimitCeilingOptions()));

    private static async Task<List<(Guid TenantId, string LimitKey, decimal Value)>> ReadRowsAsync(SqliteTestDatabase database)
    {
        await using var db = database.Factory.CreateDbContext();
        return (await db.TenantLimitOverrides.AsNoTracking().ToListAsync())
            .Select(row => (row.TenantId, row.LimitKey, row.ValueNumeric))
            .OrderBy(row => row.TenantId)
            .ThenBy(row => row.LimitKey, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>上書きが無いキーへの set は行を足し、変更前は無しを返す。</summary>
    [Fact]
    public async Task SetAsync_WhenNoOverride_AddsRow()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var bootstrap = Create(database);

        // Act
        var result = await bootstrap.SetAsync("default", "sandbox.cpu", 1.5m, CancellationToken.None);

        // Assert
        Assert.Equal((TestTenantIds.DefaultTenantId, "default", (decimal?)null, (decimal?)1.5m), (result.TenantId, result.TenantKey, result.Before, result.After));
        Assert.Equal([(TestTenantIds.DefaultTenantId, "sandbox.cpu", 1.5m)], await ReadRowsAsync(database));
    }

    /// <summary>上書きがあるキーへの set は値を置き換え、変更前の値を返す。</summary>
    [Fact]
    public async Task SetAsync_WhenOverrideExists_ReplacesValue()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var bootstrap = Create(database);
        await bootstrap.SetAsync("default", "sandbox.timeoutSeconds", 120m, CancellationToken.None);

        // Act
        var result = await bootstrap.SetAsync("default", "sandbox.timeoutSeconds", 300m, CancellationToken.None);

        // Assert
        Assert.Equal(((decimal?)120m, (decimal?)300m), (result.Before, result.After));
        Assert.Equal([(TestTenantIds.DefaultTenantId, "sandbox.timeoutSeconds", 300m)], await ReadRowsAsync(database));
    }

    /// <summary>未知のキー・型の不一致・コード窓の外・デプロイ天井の外の set は拒否し、既存の上書きを変えない。</summary>
    /// <param name="keyName">キー文字列。</param>
    /// <param name="valueText">値（インバリアントカルチャの文字列）。</param>
    /// <param name="expectedMessage">拒否の 1 文。</param>
    [Theory]
    [InlineData("sandbox.disk", "10", "Unknown limit key: sandbox.disk. Known keys: principal.grants.projects, principal.grants.definitions, sandbox.memoryMiB, sandbox.cpu, sandbox.timeoutSeconds, tenant.projects, tenant.definitions, tenant.schedules.")]
    [InlineData("tenant.projects", "10.5", "Value for tenant.projects must be an integer.")]
    [InlineData("tenant.projects", "1001", "Value for tenant.projects must be between 1 and 1000.")]
    [InlineData("tenant.definitions", "0", "Value for tenant.definitions must be between 1 and 10000.")]
    [InlineData("sandbox.memoryMiB", "512.5", "Value for sandbox.memoryMiB must be an integer.")]
    [InlineData("sandbox.cpu", "1.125", "Value for sandbox.cpu must have at most 2 decimal places.")]
    [InlineData("sandbox.memoryMiB", "32", "Value for sandbox.memoryMiB must be between 64 and 8192.")]
    [InlineData("sandbox.memoryMiB", "2048", "Value for sandbox.memoryMiB must not exceed the deployment ceiling 1024.")]
    public async Task SetAsync_WhenValidationFails_ThrowsAndKeepsRows(string keyName, string valueText, string expectedMessage)
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var bootstrap = Create(database, new TenantLimitCeilingOptions { MemoryLimitMiB = 1024 });
        await bootstrap.SetAsync("default", "sandbox.memoryMiB", 512m, CancellationToken.None);
        var value = decimal.Parse(valueText, CultureInfo.InvariantCulture);

        // Act
        var exception = await Record.ExceptionAsync(() => bootstrap.SetAsync("default", keyName, value, CancellationToken.None));

        // Assert
        Assert.Equal(expectedMessage, Assert.IsType<ArgumentException>(exception).Message);
        Assert.Equal([(TestTenantIds.DefaultTenantId, "sandbox.memoryMiB", 512m)], await ReadRowsAsync(database));
    }

    /// <summary>存在しないテナントへの set は拒否し、上書きを書かない。</summary>
    [Fact]
    public async Task SetAsync_WhenTenantMissing_ThrowsAndWritesNothing()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var bootstrap = Create(database);

        // Act
        var exception = await Record.ExceptionAsync(() => bootstrap.SetAsync("missing", "sandbox.cpu", 1m, CancellationToken.None));

        // Assert
        Assert.Equal("Tenant 'missing' not found.", Assert.IsType<InvalidOperationException>(exception).Message);
        Assert.Empty(await ReadRowsAsync(database));
    }

    /// <summary>unset は対象のキーの上書きだけを消し、変更前の値を返す。</summary>
    [Fact]
    public async Task UnsetAsync_WhenOverrideExists_RemovesOnlyThatKey()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var bootstrap = Create(database);
        await bootstrap.SetAsync("default", "sandbox.cpu", 1.5m, CancellationToken.None);
        await bootstrap.SetAsync("default", "sandbox.timeoutSeconds", 120m, CancellationToken.None);

        // Act
        var result = await bootstrap.UnsetAsync("default", "sandbox.cpu", CancellationToken.None);

        // Assert
        Assert.Equal(((decimal?)1.5m, (decimal?)null), (result.Before, result.After));
        Assert.Equal([(TestTenantIds.DefaultTenantId, "sandbox.timeoutSeconds", 120m)], await ReadRowsAsync(database));
    }

    /// <summary>上書きが無いキーの unset も成功する。</summary>
    [Fact]
    public async Task UnsetAsync_WhenNoOverride_Succeeds()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var bootstrap = Create(database);

        // Act
        var result = await bootstrap.UnsetAsync("default", "sandbox.cpu", CancellationToken.None);

        // Assert
        Assert.Equal(((decimal?)null, (decimal?)null), (result.Before, result.After));
        Assert.Empty(await ReadRowsAsync(database));
    }

    /// <summary>テナント内の作成件数のキーは、既定より上でコード絶対天井の内側の値を set でき、list に上書きとして出る。</summary>
    [Fact]
    public async Task SetAsync_WhenTenantResourceKeyAboveDefault_StoresAndListsOverride()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var bootstrap = Create(database);

        // Act
        var result = await bootstrap.SetAsync("default", "tenant.projects", 800m, CancellationToken.None);
        var list = await bootstrap.ListAsync("default", CancellationToken.None);

        // Assert
        var projects = Assert.Single(list.Resolutions, resolution => resolution.Key == TenantLimitCatalog.TenantProjects);
        Assert.Equal(((decimal?)null, (decimal?)800m), (result.Before, result.After));
        Assert.Equal(((decimal?)800m, TenantLimitValueSource.Override, 1000m), (projects.Value, projects.Source, projects.Ceiling));
    }

    /// <summary>上書きが無くても、list はカタログの 8 キーを出どころつきで返す。</summary>
    [Fact]
    public async Task ListAsync_WhenNoOverride_ReturnsAllKeysWithDeploymentValues()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var bootstrap = Create(database);

        // Act
        var result = await bootstrap.ListAsync("default", CancellationToken.None);

        // Assert
        Assert.Equal(
            [
                ("principal.grants.projects", (decimal?)32m, TenantLimitValueSource.DeploymentDefault),
                ("principal.grants.definitions", (decimal?)128m, TenantLimitValueSource.DeploymentDefault),
                ("sandbox.memoryMiB", (decimal?)null, TenantLimitValueSource.RuntimeDefault),
                ("sandbox.cpu", (decimal?)null, TenantLimitValueSource.RuntimeDefault),
                ("sandbox.timeoutSeconds", (decimal?)60m, TenantLimitValueSource.DeploymentDefault),
                ("tenant.projects", (decimal?)200m, TenantLimitValueSource.DeploymentDefault),
                ("tenant.definitions", (decimal?)2000m, TenantLimitValueSource.DeploymentDefault),
                ("tenant.schedules", (decimal?)500m, TenantLimitValueSource.DeploymentDefault),
            ],
            result.Resolutions.Select(resolution => (resolution.Key.Name, resolution.Value, resolution.Source)));
    }

    /// <summary>list は対象のテナントの上書きだけを反映し、別のテナントの上書きは混ぜない。</summary>
    [Fact]
    public async Task ListAsync_AppliesOnlyThatTenantOverrides()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var bootstrap = Create(database);
        await bootstrap.SetAsync("t1", "sandbox.timeoutSeconds", 300m, CancellationToken.None);

        // Act
        var defaultTenant = await bootstrap.ListAsync("default", CancellationToken.None);
        var t1 = await bootstrap.ListAsync("t1", CancellationToken.None);

        // Assert
        var defaultTimeout = Assert.Single(defaultTenant.Resolutions, resolution => resolution.Key == TenantLimitCatalog.SandboxTimeoutSeconds);
        var t1Timeout = Assert.Single(t1.Resolutions, resolution => resolution.Key == TenantLimitCatalog.SandboxTimeoutSeconds);
        Assert.Equal(((decimal?)60m, TenantLimitValueSource.DeploymentDefault), (defaultTimeout.Value, defaultTimeout.Source));
        Assert.Equal(((decimal?)300m, TenantLimitValueSource.Override), (t1Timeout.Value, t1Timeout.Source));
    }

    /// <summary>set の保存の直前に別の変更が同じ上書きを先に足していたら、同時の変更として再実行を促す 1 文で拒否する。</summary>
    [Fact]
    public async Task SetAsync_WhenSameKeyAddedConcurrently_ThrowsConcurrentChange()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        var options = new DbContextOptionsBuilder<CoreDbContext>(database.Options)
            .AddInterceptors(new InsertBeforeSaveInterceptor(database))
            .Options;
        var bootstrap = new TenantLimitBootstrap(
            new InterceptedFactory(options, database),
            new PlatformDataAccess(database.Factory, new DefaultIdGenerator()),
            TenantLimitDeployment.Create(null, null, null, 60, new TenantLimitCeilingOptions()));

        // Act
        var exception = await Record.ExceptionAsync(() => bootstrap.SetAsync("default", "sandbox.cpu", 1.5m, CancellationToken.None));

        // Assert
        var concurrent = Assert.IsType<InvalidOperationException>(exception);
        Assert.Equal("sandbox.cpu for tenant 'default' was changed at the same time. Run the command again.", concurrent.Message);
        Assert.IsAssignableFrom<DbUpdateException>(concurrent.InnerException);
        Assert.Equal([(TestTenantIds.DefaultTenantId, "sandbox.cpu", 2m)], await ReadRowsAsync(database));
    }

    /// <summary>保存の直前に、別の DbContext で同じテナント・同じキーの上書きを先に足す（同時の set を再現する）。</summary>
    private sealed class InsertBeforeSaveInterceptor(SqliteTestDatabase database) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await using var other = database.Factory.CreateDbContext();
            other.TenantLimitOverrides.Add(new TenantLimitOverrideRow
            {
                TenantId = TestTenantIds.DefaultTenantId,
                LimitKey = "sandbox.cpu",
                ValueNumeric = 2m,
                UpdatedAt = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc),
            });
            await other.SaveChangesAsync(cancellationToken);
            return result;
        }
    }

    /// <summary>割り込みを付けた設定で DbContext を作る（テナントのクエリフィルタは CLI と同じく無効）。</summary>
    private sealed class InterceptedFactory(DbContextOptions<CoreDbContext> options, SqliteTestDatabase database) : IDbContextFactory<CoreDbContext>
    {
        public CoreDbContext CreateDbContext() =>
            new(options, database.TenantAccessor, DisabledTenantQueryFilterOptions.Instance);
    }
}
