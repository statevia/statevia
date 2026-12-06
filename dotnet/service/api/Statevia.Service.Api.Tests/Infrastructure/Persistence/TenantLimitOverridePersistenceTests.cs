using Microsoft.EntityFrameworkCore;

using Statevia.Core.Application.Contracts.Security;
using Statevia.Infrastructure.Persistence;

namespace Statevia.Service.Api.Tests.Infrastructure.Persistence;

/// <summary>テナント上限の上書き表（tenant_limit_overrides）のスキーマと制約。</summary>
public sealed class TenantLimitOverridePersistenceTests
{
    private static readonly DateTime UpdatedAt = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>EF モデルの主キーが (tenant_id, limit_key)、テナント外部キーが Restrict で、値が小数第 2 位までである。</summary>
    [Fact]
    public void Model_MatchesTenantLimitOverridesEr()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        using var db = database.Factory.CreateDbContext();

        // Act
        var entity = db.Model.FindEntityType(typeof(TenantLimitOverrideRow))!;
        var primaryKey = entity.FindPrimaryKey()!.Properties.Select(property => property.GetColumnName()).ToArray();
        var foreignKey = Assert.Single(entity.GetForeignKeys());
        var value = entity.FindProperty(nameof(TenantLimitOverrideRow.ValueNumeric))!;

        // Assert
        Assert.Equal("tenant_limit_overrides", entity.GetTableName());
        Assert.Equal(["tenant_id", "limit_key"], primaryKey);
        Assert.Equal(typeof(TenantRow), foreignKey.PrincipalEntityType.ClrType);
        Assert.Equal(DeleteBehavior.Restrict, foreignKey.DeleteBehavior);
        Assert.Equal(64, entity.FindProperty(nameof(TenantLimitOverrideRow.LimitKey))!.GetMaxLength());
        Assert.Equal(10, value.GetPrecision());
        Assert.Equal(2, value.GetScale());
    }

    /// <summary>同じテナントの同じキーを二重に保存できない。</summary>
    [Fact]
    public async Task SaveChanges_WhenSameTenantAndKeyAddedTwice_Throws()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        await using (var first = database.Factory.CreateDbContext())
        {
            first.TenantLimitOverrides.Add(CreateRow(TestTenantIds.DefaultTenantId, "sandbox.memoryMiB", 512m));
            await first.SaveChangesAsync();
        }

        await using var second = database.Factory.CreateDbContext();
        second.TenantLimitOverrides.Add(CreateRow(TestTenantIds.DefaultTenantId, "sandbox.memoryMiB", 1024m));

        // Act
        var exception = await Record.ExceptionAsync(() => second.SaveChangesAsync());

        // Assert
        Assert.IsType<DbUpdateException>(exception);
    }

    /// <summary>同じキーでもテナントが違えば別々に保存でき、テナントのクエリフィルタで自テナントの上書きだけが見える。</summary>
    [Fact]
    public async Task SaveChanges_WhenSameKeyInOtherTenant_KeepsBothAndFiltersByTenant()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        await using (var write = database.Factory.CreateDbContext())
        {
            write.TenantLimitOverrides.Add(CreateRow(TestTenantIds.DefaultTenantId, "sandbox.cpu", 1.5m));
            write.TenantLimitOverrides.Add(CreateRow(TestTenantIds.T1TenantId, "sandbox.cpu", 0.25m));
            await write.SaveChangesAsync();
        }

        // Act
        await using var read = new CoreDbContext(database.Options, database.TenantAccessor, EnabledTenantQueryFilterOptions.Instance);
        var visible = await read.TenantLimitOverrides.ToListAsync();
        var all = await read.TenantLimitOverrides.IgnoreQueryFilters().CountAsync();

        // Assert
        var row = Assert.Single(visible);
        Assert.Equal(TestTenantIds.DefaultTenantId, row.TenantId);
        Assert.Equal(1.5m, row.ValueNumeric);
        Assert.Equal(2, all);
    }

    /// <summary>存在しないテナントの上書きは外部キーで保存できない。</summary>
    [Fact]
    public async Task SaveChanges_WhenTenantDoesNotExist_Throws()
    {
        // Arrange
        using var database = new SqliteTestDatabase();
        await using var db = database.Factory.CreateDbContext();
        db.TenantLimitOverrides.Add(CreateRow(Guid.Parse("01800000-0000-7000-8000-0000000000ff"), "sandbox.timeoutSeconds", 120m));

        // Act
        var exception = await Record.ExceptionAsync(() => db.SaveChangesAsync());

        // Assert
        Assert.IsType<DbUpdateException>(exception);
    }

    private static TenantLimitOverrideRow CreateRow(Guid tenantId, string limitKey, decimal value) => new()
    {
        TenantId = tenantId,
        LimitKey = limitKey,
        ValueNumeric = value,
        UpdatedAt = UpdatedAt,
    };
}
