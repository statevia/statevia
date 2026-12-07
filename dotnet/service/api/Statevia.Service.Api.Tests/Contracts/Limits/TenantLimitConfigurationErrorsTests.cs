using Statevia.Core.Application.Contracts.Limits;

namespace Statevia.Service.Api.Tests.Contracts.Limits;

/// <summary>
/// テナント上限のデプロイ天井と設定済みの既定の矛盾を、起動時の検証が拒否する構成を確かめる（要件 2-5）。
/// </summary>
public sealed class TenantLimitConfigurationErrorsTests
{
    private const int DockerDefaultSeconds = 60;

    private static IReadOnlyList<string> Find(
        int? memoryMiB = null,
        decimal? cpu = null,
        int? timeoutSeconds = null,
        int dockerDefaultSeconds = DockerDefaultSeconds,
        TenantLimitCeilingOptions? ceiling = null) =>
        TenantLimitDeployment.FindConfigurationErrors(memoryMiB, cpu, timeoutSeconds, dockerDefaultSeconds, ceiling ?? new TenantLimitCeilingOptions());

    /// <summary>天井キーも既定も無い構成は、矛盾が無い。</summary>
    [Fact]
    public void FindConfigurationErrors_WhenNothingConfigured_ReturnsEmpty()
    {
        // Arrange・Act
        var errors = Find();

        // Assert
        Assert.Empty(errors);
    }

    /// <summary>天井キーがコード窓の外なら、そのキーを名指しして拒否する。</summary>
    [Fact]
    public void FindConfigurationErrors_WhenCeilingOutsideCodeWindow_ReturnsCeilingError()
    {
        // Arrange・Act
        var errors = Find(ceiling: new TenantLimitCeilingOptions { PrincipalGrantProjects = 33 });

        // Assert
        var error = Assert.Single(errors);
        Assert.Equal("Statevia:ExecutionPolicy:LimitCeiling:PrincipalGrantProjects must be between 1 and 32 when set.", error);
    }

    /// <summary>テナント内の作成件数の天井キーがコード窓の外なら、そのキーを名指しして拒否する。</summary>
    /// <param name="projects">Project の件数の天井キー。</param>
    /// <param name="definitions">定義の件数の天井キー。</param>
    /// <param name="schedules">定期実行の件数の天井キー。</param>
    /// <param name="expected">拒否の 1 文。</param>
    [Theory]
    [InlineData(1001, null, null, "Statevia:ExecutionPolicy:LimitCeiling:TenantProjects must be between 1 and 1000 when set.")]
    [InlineData(null, 0, null, "Statevia:ExecutionPolicy:LimitCeiling:TenantDefinitions must be between 1 and 10000 when set.")]
    [InlineData(null, null, 2001, "Statevia:ExecutionPolicy:LimitCeiling:TenantSchedules must be between 1 and 2000 when set.")]
    public void FindConfigurationErrors_WhenTenantResourceCeilingOutsideCodeWindow_ReturnsCeilingError(
        int? projects,
        int? definitions,
        int? schedules,
        string expected)
    {
        // Arrange
        var ceiling = new TenantLimitCeilingOptions { TenantProjects = projects, TenantDefinitions = definitions, TenantSchedules = schedules };

        // Act
        var errors = Find(ceiling: ceiling);

        // Assert
        Assert.Equal(expected, Assert.Single(errors));
    }

    /// <summary>テナント内の作成件数の天井キーが既定より下でも、コード窓の内側なら拒否しない（既定をその天井まで下げる）。</summary>
    [Fact]
    public void FindConfigurationErrors_WhenTenantResourceCeilingBelowDefault_ReturnsEmpty()
    {
        // Arrange・Act
        var errors = Find(ceiling: new TenantLimitCeilingOptions { TenantProjects = 10, TenantDefinitions = 10, TenantSchedules = 10 });

        // Assert
        Assert.Empty(errors);
    }

    /// <summary>CPU の天井キーが小数第 3 位以下を持つなら拒否する。</summary>
    [Fact]
    public void FindConfigurationErrors_WhenCpuCeilingHasThreeDecimals_ReturnsKindError()
    {
        // Arrange・Act
        var errors = Find(ceiling: new TenantLimitCeilingOptions { CpuLimit = 1.125m });

        // Assert
        var error = Assert.Single(errors);
        Assert.Equal("Statevia:ExecutionPolicy:LimitCeiling:CpuLimit must have at most 2 decimal places.", error);
    }

    /// <summary>設定済みの既定がコード窓の外なら拒否する（API の Sandbox 検証を持たない Scheduler でも止まる）。</summary>
    [Fact]
    public void FindConfigurationErrors_WhenDefaultOutsideCodeWindow_ReturnsDefaultError()
    {
        // Arrange・Act
        var errors = Find(memoryMiB: 32);

        // Assert
        var error = Assert.Single(errors);
        Assert.Equal("Statevia:ExecutionPolicy:Sandbox:MemoryLimitMiB must be between 64 and 8192 when set.", error);
    }

    /// <summary>設定済みの既定が天井キーを超えるなら拒否する。</summary>
    [Fact]
    public void FindConfigurationErrors_WhenDefaultAboveCeiling_ReturnsExceedError()
    {
        // Arrange・Act
        var errors = Find(cpu: 2m, ceiling: new TenantLimitCeilingOptions { CpuLimit = 1.5m });

        // Assert
        var error = Assert.Single(errors);
        Assert.Equal("Statevia:ExecutionPolicy:Sandbox:CpuLimit must not exceed Statevia:ExecutionPolicy:LimitCeiling:CpuLimit.", error);
    }

    /// <summary>メモリの既定が無く天井キーだけがある構成は、天井を既定にするので拒否しない。</summary>
    [Fact]
    public void FindConfigurationErrors_WhenOnlyMemoryCeilingConfigured_ReturnsEmpty()
    {
        // Arrange・Act
        var errors = Find(ceiling: new TenantLimitCeilingOptions { MemoryLimitMiB = 1024 });

        // Assert
        Assert.Empty(errors);
    }

    /// <summary><c>Sandbox:TimeoutSeconds</c> が無く、Docker 既定秒がタイムアウトの天井キーを超えるなら拒否する。</summary>
    [Fact]
    public void FindConfigurationErrors_WhenTimeoutUnsetAndDockerDefaultAboveCeiling_ReturnsDockerError()
    {
        // Arrange・Act
        var errors = Find(ceiling: new TenantLimitCeilingOptions { TimeoutSeconds = 30 });

        // Assert
        var error = Assert.Single(errors);
        Assert.Equal(
            "Statevia:ExecutionPolicy:Sandbox:Docker:DefaultTimeoutSeconds must not exceed Statevia:ExecutionPolicy:LimitCeiling:TimeoutSeconds.",
            error);
    }

    /// <summary><c>Sandbox:TimeoutSeconds</c> が天井の内側なら、Docker 既定秒が天井を超えていても拒否しない。</summary>
    [Fact]
    public void FindConfigurationErrors_WhenTimeoutSetWithinCeiling_IgnoresDockerDefault()
    {
        // Arrange・Act
        var errors = Find(timeoutSeconds: 20, ceiling: new TenantLimitCeilingOptions { TimeoutSeconds = 30 });

        // Assert
        Assert.Empty(errors);
    }

    /// <summary>天井キーが窓の外なら、既定との大小は比べず窓の外の指摘だけを返す。</summary>
    [Fact]
    public void FindConfigurationErrors_WhenCeilingOutsideWindowAndBelowDefault_ReturnsOnlyWindowError()
    {
        // Arrange・Act
        var errors = Find(timeoutSeconds: 60, ceiling: new TenantLimitCeilingOptions { TimeoutSeconds = 5 });

        // Assert
        var error = Assert.Single(errors);
        Assert.Equal("Statevia:ExecutionPolicy:LimitCeiling:TimeoutSeconds must be between 10 and 3600 when set.", error);
    }
}
