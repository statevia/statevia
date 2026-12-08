using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Scheduling;
using Statevia.Service.Api.Application.Actions.Execution;

namespace Statevia.Service.Api.Tests.Contracts.Limits;

/// <summary>テナント上限のカタログのキー、型の判定、コード窓を確かめる。</summary>
public sealed class TenantLimitCatalogTests
{
    /// <summary>カタログは 8 キー（許可件数 2、Sandbox 3、テナント内の作成件数 3）をこの順で持つ。</summary>
    [Fact]
    public void All_ContainsEightKeysInListOrder()
    {
        // Arrange
        string[] expected =
        [
            "principal.grants.projects",
            "principal.grants.definitions",
            "sandbox.memoryMiB",
            "sandbox.cpu",
            "sandbox.timeoutSeconds",
            "tenant.projects",
            "tenant.definitions",
            "tenant.schedules",
        ];

        // Act
        var names = TenantLimitCatalog.All.Select(key => key.Name).ToArray();

        // Assert
        Assert.Equal(expected, names);
    }

    /// <summary>キー文字列で探すと、同じインスタンスが見つかる。</summary>
    [Fact]
    public void TryFind_WhenKnownName_ReturnsSameInstance()
    {
        // Arrange
        const string name = "sandbox.timeoutSeconds";

        // Act
        var found = TenantLimitCatalog.TryFind(name, out var key);

        // Assert
        Assert.True(found);
        Assert.Same(TenantLimitCatalog.SandboxTimeoutSeconds, key);
    }

    /// <summary>未知のキーと、大文字小文字だけ違うキーは見つからない。</summary>
    [Theory]
    [InlineData("sandbox.unknown")]
    [InlineData("Sandbox.TimeoutSeconds")]
    [InlineData("")]
    public void TryFind_WhenUnknownName_ReturnsFalse(string name)
    {
        // Arrange（なし）

        // Act
        var found = TenantLimitCatalog.TryFind(name, out var key);

        // Assert
        Assert.False(found);
        Assert.Null(key);
    }

    /// <summary>コード窓は要件のカタログ表どおり。</summary>
    [Fact]
    public void CodeWindows_MatchRequirementTable()
    {
        // Arrange（なし）

        // Act
        var windows = TenantLimitCatalog.All.ToDictionary(key => key.Name, key => (key.Minimum, key.Maximum));

        // Assert
        Assert.Equal((1m, 32m), windows["principal.grants.projects"]);
        Assert.Equal((1m, 128m), windows["principal.grants.definitions"]);
        Assert.Equal((64m, 8192m), windows["sandbox.memoryMiB"]);
        Assert.Equal((0.25m, 8.0m), windows["sandbox.cpu"]);
        Assert.Equal((10m, 3600m), windows["sandbox.timeoutSeconds"]);
        Assert.Equal((1m, 1000m), windows["tenant.projects"]);
        Assert.Equal((1m, 10000m), windows["tenant.definitions"]);
        Assert.Equal((1m, 2000m), windows["tenant.schedules"]);
    }

    /// <summary>テナント内の作成件数のキーは整数で、既定の定数はコード窓の内側にあり、コード絶対天井より小さい（上書きで上げる余地がある）。</summary>
    [Fact]
    public void TenantResourceKeys_AreIntegerAndDefaultsLeaveRoomBelowMaximum()
    {
        // Arrange
        (TenantLimitKey Key, int Default)[] keys =
        [
            (TenantLimitCatalog.TenantProjects, TenantLimitCatalog.DefaultTenantProjects),
            (TenantLimitCatalog.TenantDefinitions, TenantLimitCatalog.DefaultTenantDefinitions),
            (TenantLimitCatalog.TenantSchedules, TenantLimitCatalog.DefaultTenantSchedules),
        ];

        // Act
        var facts = keys.Select(pair => (pair.Key.Kind, WithinWindow: pair.Key.IsWithinCodeWindow(pair.Default), BelowMaximum: pair.Default < pair.Key.Maximum));

        // Assert
        Assert.All(facts, fact => Assert.Equal((TenantLimitValueKind.Integer, true, true), fact));
    }

    /// <summary>既存の上限の定数は、カタログのコード窓と同じ値を指す（正本が 1 つであることの固定）。</summary>
    [Fact]
    public void ExistingConstants_MatchCatalogWindows()
    {
        // Arrange（なし）

        // Act・Assert
        Assert.Equal(PrincipalResourceGrantLimits.MaxProjects, TenantLimitCatalog.PrincipalGrantProjects.Maximum);
        Assert.Equal(PrincipalResourceGrantLimits.MaxDefinitions, TenantLimitCatalog.PrincipalGrantDefinitions.Maximum);
        Assert.Equal(SandboxOptions.MinMemoryLimitMiB, TenantLimitCatalog.SandboxMemoryMiB.Minimum);
        Assert.Equal(SandboxOptions.MaxMemoryLimitMiB, TenantLimitCatalog.SandboxMemoryMiB.Maximum);
        Assert.Equal(SandboxOptions.MinCpuLimit, (double)TenantLimitCatalog.SandboxCpu.Minimum);
        Assert.Equal(SandboxOptions.MaxCpuLimit, (double)TenantLimitCatalog.SandboxCpu.Maximum);
        Assert.Equal(SandboxOptions.MinTimeoutSeconds, TenantLimitCatalog.SandboxTimeoutSeconds.Minimum);
        Assert.Equal(SandboxOptions.MaxTimeoutSeconds, TenantLimitCatalog.SandboxTimeoutSeconds.Maximum);
        Assert.Equal(EffectiveActionTimeoutSettings.MinSeconds, TenantLimitCatalog.SandboxTimeoutSeconds.Minimum);
        Assert.Equal(EffectiveActionTimeoutSettings.MaxSeconds, TenantLimitCatalog.SandboxTimeoutSeconds.Maximum);
    }

    /// <summary>整数キーは小数部が 0 の値だけを型として受け付ける。</summary>
    [Theory]
    [InlineData("16", true)]
    [InlineData("16.00", true)]
    [InlineData("16.5", false)]
    public void IsValidKind_WhenIntegerKey_AcceptsOnlyWholeNumbers(string text, bool expected)
    {
        // Arrange
        var value = decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

        // Act
        var valid = TenantLimitCatalog.PrincipalGrantProjects.IsValidKind(value);

        // Assert
        Assert.Equal(expected, valid);
    }

    /// <summary>CPU は小数第 2 位までを型として受け付け、第 3 位以下は拒否する。</summary>
    [Theory]
    [InlineData("1.5", true)]
    [InlineData("0.25", true)]
    [InlineData("0.255", false)]
    public void IsValidKind_WhenCpu_AcceptsUpToTwoDecimals(string text, bool expected)
    {
        // Arrange
        var value = decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

        // Act
        var valid = TenantLimitCatalog.SandboxCpu.IsValidKind(value);

        // Assert
        Assert.Equal(expected, valid);
    }

    /// <summary>コード窓の境界は内側に含み、1 つ外は外になる。</summary>
    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    [InlineData(3600, true)]
    [InlineData(3601, false)]
    public void IsWithinCodeWindow_WhenTimeout_IncludesBoundaries(int seconds, bool expected)
    {
        // Arrange（なし）

        // Act
        var within = TenantLimitCatalog.SandboxTimeoutSeconds.IsWithinCodeWindow(seconds);

        // Assert
        Assert.Equal(expected, within);
    }
}
