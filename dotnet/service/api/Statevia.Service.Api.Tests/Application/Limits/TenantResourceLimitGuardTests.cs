using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Limits;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Application.Limits;

/// <summary>
/// テナント内の作成件数とテナント上限の実効値の比較（<see cref="TenantResourceLimitGuard"/>）を確かめる。
/// </summary>
public sealed class TenantResourceLimitGuardTests
{
    private static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");

    /// <summary>件数が実効値より 1 少ないときは作成を通す。</summary>
    [Fact]
    public void EnsureBelowLimit_WhenCountIsOneBelowLimit_DoesNotThrow()
    {
        // Arrange
        var limits = new FixedTenantLimitResolver();
        limits.SetOverride(TenantA, TenantLimitCatalog.TenantProjects, 3m);
        var guard = new TenantResourceLimitGuard(limits);

        // Act
        var exception = Record.Exception(() => guard.EnsureBelowLimit(TenantA, TenantLimitCatalog.TenantProjects, 2));

        // Assert
        Assert.Null(exception);
    }

    /// <summary>件数が実効値と同じか、既に超えているときは、キーと上限を持つ例外で拒否する。</summary>
    /// <param name="currentCount">いまの件数。</param>
    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void EnsureBelowLimit_WhenCountReachesOrExceedsLimit_Throws(int currentCount)
    {
        // Arrange
        var limits = new FixedTenantLimitResolver();
        limits.SetOverride(TenantA, TenantLimitCatalog.TenantDefinitions, 3m);
        var guard = new TenantResourceLimitGuard(limits);

        // Act
        var exception = Record.Exception(() => guard.EnsureBelowLimit(TenantA, TenantLimitCatalog.TenantDefinitions, currentCount));

        // Assert
        var exceeded = Assert.IsType<TenantLimitExceededException>(exception);
        Assert.Equal(("tenant.definitions", 3), (exceeded.LimitKey, exceeded.Limit));
        Assert.Equal("The tenant limit 'tenant.definitions' (3) has been reached.", exceeded.Message);
    }

    /// <summary>上書きの無いテナントは既定（定期実行は 500）で判定し、無制限にしない。</summary>
    [Fact]
    public void EnsureBelowLimit_WhenNoOverride_UsesDeploymentDefault()
    {
        // Arrange
        var guard = new TenantResourceLimitGuard(new FixedTenantLimitResolver());

        // Act
        var below = Record.Exception(() => guard.EnsureBelowLimit(TenantA, TenantLimitCatalog.TenantSchedules, 499));
        var reached = Record.Exception(() => guard.EnsureBelowLimit(TenantA, TenantLimitCatalog.TenantSchedules, 500));

        // Assert
        Assert.Null(below);
        Assert.Equal(500, Assert.IsType<TenantLimitExceededException>(reached).Limit);
    }

    /// <summary>テナント A の上書きは、テナント B の判定に使わない。</summary>
    [Fact]
    public void EnsureBelowLimit_WhenOtherTenantHasOverride_UsesOwnTenantLimit()
    {
        // Arrange
        var limits = new FixedTenantLimitResolver();
        limits.SetOverride(TenantA, TenantLimitCatalog.TenantProjects, 1m);
        var guard = new TenantResourceLimitGuard(limits);

        // Act
        var tenantA = Record.Exception(() => guard.EnsureBelowLimit(TenantA, TenantLimitCatalog.TenantProjects, 1));
        var tenantB = Record.Exception(() => guard.EnsureBelowLimit(TenantB, TenantLimitCatalog.TenantProjects, 1));

        // Assert
        Assert.IsType<TenantLimitExceededException>(tenantA);
        Assert.Null(tenantB);
    }

    /// <summary>上限を下げたあとに件数が上限を大きく超えていても、例外の上限は下げたあとの実効値になる。</summary>
    [Fact]
    public void EnsureBelowLimit_WhenLimitLoweredBelowExistingCount_ReportsLoweredLimit()
    {
        // Arrange
        var limits = new FixedTenantLimitResolver();
        limits.SetOverride(TenantA, TenantLimitCatalog.TenantDefinitions, 10m);
        var guard = new TenantResourceLimitGuard(limits);

        // Act
        var exception = Record.Exception(() => guard.EnsureBelowLimit(TenantA, TenantLimitCatalog.TenantDefinitions, 255));

        // Assert
        Assert.Equal(10, Assert.IsType<TenantLimitExceededException>(exception).Limit);
    }
}
