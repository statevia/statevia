using Statevia.Core.Application.Contracts.Limits;

namespace Statevia.Service.Api.Tests.Contracts.Limits;

/// <summary>
/// テナント上限のデプロイ既定・デプロイ天井の推論と、実効値の計算、上書きの検証を確かめる（要件 2 と天井推論の表）。
/// </summary>
public sealed class TenantLimitDeploymentTests
{
    private const int DockerDefaultSeconds = 60;

    private static TenantLimitDeployment Create(
        int? memoryMiB = null,
        decimal? cpu = null,
        int? timeoutSeconds = null,
        int dockerDefaultSeconds = DockerDefaultSeconds,
        TenantLimitCeilingOptions? ceiling = null) =>
        TenantLimitDeployment.Create(memoryMiB, cpu, timeoutSeconds, dockerDefaultSeconds, ceiling ?? new TenantLimitCeilingOptions());

    /// <summary>要件 2-1: 上書きが無いテナントの許可件数は、現行の定数 32 / 128 になる。</summary>
    [Fact]
    public void Resolve_WhenNoOverride_GrantsUseCurrentConstants()
    {
        // Arrange
        var deployment = Create();

        // Act
        var projects = deployment.Resolve(TenantLimitCatalog.PrincipalGrantProjects, null);
        var definitions = deployment.Resolve(TenantLimitCatalog.PrincipalGrantDefinitions, null);

        // Assert
        Assert.Equal((32m, TenantLimitValueSource.DeploymentDefault), (projects.Value, projects.Source));
        Assert.Equal((128m, TenantLimitValueSource.DeploymentDefault), (definitions.Value, definitions.Source));
    }

    /// <summary>要件 2-1: 上書きも既定も無いメモリと CPU は、ランタイム既定のまま（値を渡さない）。</summary>
    [Fact]
    public void Resolve_WhenNoOverrideAndNoDefault_MemoryAndCpuStayRuntimeDefault()
    {
        // Arrange
        var deployment = Create();

        // Act
        var memory = deployment.Resolve(TenantLimitCatalog.SandboxMemoryMiB, null);
        var cpu = deployment.Resolve(TenantLimitCatalog.SandboxCpu, null);

        // Assert
        Assert.Equal((null, TenantLimitValueSource.RuntimeDefault), (memory.Value, memory.Source));
        Assert.Equal((null, TenantLimitValueSource.RuntimeDefault), (cpu.Value, cpu.Source));
    }

    /// <summary>要件 2-1: <c>Sandbox:TimeoutSeconds</c> が無いときのタイムアウトは Docker 既定秒になる。</summary>
    [Fact]
    public void Resolve_WhenNoOverrideAndNoTimeoutSetting_TimeoutUsesDockerDefault()
    {
        // Arrange
        var deployment = Create(dockerDefaultSeconds: 90);

        // Act
        var timeout = deployment.Resolve(TenantLimitCatalog.SandboxTimeoutSeconds, null);

        // Assert
        Assert.Equal((90m, TenantLimitValueSource.DeploymentDefault), (timeout.Value, timeout.Source));
    }

    /// <summary>要件 2-1: 設定済みの既定があれば、上書きの無いテナントはその値になる。</summary>
    [Fact]
    public void Resolve_WhenNoOverrideAndDefaultConfigured_UsesConfiguredDefault()
    {
        // Arrange
        var deployment = Create(memoryMiB: 512, cpu: 1.5m, timeoutSeconds: 120);

        // Act
        var memory = deployment.Resolve(TenantLimitCatalog.SandboxMemoryMiB, null);
        var cpu = deployment.Resolve(TenantLimitCatalog.SandboxCpu, null);
        var timeout = deployment.Resolve(TenantLimitCatalog.SandboxTimeoutSeconds, null);

        // Assert
        Assert.Equal(512m, memory.Value);
        Assert.Equal(1.5m, cpu.Value);
        Assert.Equal(120m, timeout.Value);
    }

    /// <summary>要件 2-2: コード窓とデプロイ天井の内側の上書きは、そのまま実効値になる。</summary>
    [Fact]
    public void Resolve_WhenOverrideWithinCeiling_UsesOverride()
    {
        // Arrange
        var deployment = Create(memoryMiB: 512);

        // Act
        var memory = deployment.Resolve(TenantLimitCatalog.SandboxMemoryMiB, 256m);

        // Assert
        Assert.Equal((256m, TenantLimitValueSource.Override), (memory.Value, memory.Source));
    }

    /// <summary>要件 2-3: 天井キーが無いとき、メモリと CPU の天井は設定済みの既定値になる。</summary>
    [Fact]
    public void For_WhenDefaultConfiguredWithoutCeiling_MemoryAndCpuCeilingIsDefault()
    {
        // Arrange
        var deployment = Create(memoryMiB: 512, cpu: 1.5m);

        // Act
        var memory = deployment.For(TenantLimitCatalog.SandboxMemoryMiB);
        var cpu = deployment.For(TenantLimitCatalog.SandboxCpu);

        // Assert
        Assert.Equal(512m, memory.Ceiling);
        Assert.Equal(1.5m, cpu.Ceiling);
    }

    /// <summary>天井推論: 既定も天井キーも無いメモリと CPU の天井は、コード絶対天井になる。</summary>
    [Fact]
    public void For_WhenNeitherDefaultNorCeiling_MemoryAndCpuCeilingIsCodeMaximum()
    {
        // Arrange
        var deployment = Create();

        // Act
        var memory = deployment.For(TenantLimitCatalog.SandboxMemoryMiB);
        var cpu = deployment.For(TenantLimitCatalog.SandboxCpu);

        // Assert
        Assert.Equal(8192m, memory.Ceiling);
        Assert.Equal(8.0m, cpu.Ceiling);
    }

    /// <summary>要件 2-3: <c>Sandbox:TimeoutSeconds</c> が無いときのタイムアウトの天井は 3600 で、Docker 既定秒を天井にしない。</summary>
    [Fact]
    public void For_WhenNoTimeoutSetting_TimeoutCeilingIs3600NotDockerDefault()
    {
        // Arrange
        var deployment = Create(dockerDefaultSeconds: 90);

        // Act
        var timeout = deployment.For(TenantLimitCatalog.SandboxTimeoutSeconds);

        // Assert
        Assert.Equal(3600m, timeout.Ceiling);
    }

    /// <summary>天井推論: <c>Sandbox:TimeoutSeconds</c> があれば、タイムアウトの天井はその値になる。</summary>
    [Fact]
    public void For_WhenTimeoutConfigured_TimeoutCeilingIsConfiguredSeconds()
    {
        // Arrange
        var deployment = Create(timeoutSeconds: 120);

        // Act
        var timeout = deployment.For(TenantLimitCatalog.SandboxTimeoutSeconds);

        // Assert
        Assert.Equal(120m, timeout.Ceiling);
    }

    /// <summary>天井推論: 天井キーが無い許可件数の天井は、コード絶対天井 32 / 128 になる。</summary>
    [Fact]
    public void For_WhenNoGrantCeiling_GrantCeilingIsCodeMaximum()
    {
        // Arrange
        var deployment = Create();

        // Act
        var projects = deployment.For(TenantLimitCatalog.PrincipalGrantProjects);
        var definitions = deployment.For(TenantLimitCatalog.PrincipalGrantDefinitions);

        // Assert
        Assert.Equal(32m, projects.Ceiling);
        Assert.Equal(128m, definitions.Ceiling);
    }

    /// <summary>天井キーがあれば、既定の有無にかかわらずその値が天井になる。設定済みの既定は起動時の比較のために残る。</summary>
    [Fact]
    public void For_WhenCeilingConfigured_UsesCeilingAndKeepsConfiguredDefault()
    {
        // Arrange
        var deployment = Create(memoryMiB: 512, ceiling: new TenantLimitCeilingOptions { MemoryLimitMiB = 2048 });

        // Act
        var memory = deployment.For(TenantLimitCatalog.SandboxMemoryMiB);

        // Assert
        Assert.Equal(new TenantLimitDeploymentValue(512m, 512m, 2048m), memory);
    }

    /// <summary>既定が無く天井キーだけがあるメモリと CPU は、上書きの無いテナントでもその天井が実効値になる（無制限にしない）。</summary>
    [Fact]
    public void Resolve_WhenOnlyCeilingConfigured_MemoryAndCpuUseCeilingAsDefault()
    {
        // Arrange
        var deployment = Create(ceiling: new TenantLimitCeilingOptions { MemoryLimitMiB = 1024, CpuLimit = 2m });

        // Act
        var memory = deployment.Resolve(TenantLimitCatalog.SandboxMemoryMiB, null);
        var cpu = deployment.Resolve(TenantLimitCatalog.SandboxCpu, null);

        // Assert
        Assert.Equal((1024m, TenantLimitValueSource.DeploymentDefault), (memory.Value, memory.Source));
        Assert.Equal((2m, TenantLimitValueSource.DeploymentDefault), (cpu.Value, cpu.Source));
    }

    /// <summary>天井キーだけのときに天井を既定にしても、起動時の比較に使う設定済みの既定は null のまま残る。</summary>
    [Fact]
    public void For_WhenOnlyCeilingConfigured_ConfiguredDefaultStaysNull()
    {
        // Arrange
        var deployment = Create(ceiling: new TenantLimitCeilingOptions { MemoryLimitMiB = 1024 });

        // Act
        var memory = deployment.For(TenantLimitCatalog.SandboxMemoryMiB);

        // Assert
        Assert.Equal(new TenantLimitDeploymentValue(null, 1024m, 1024m), memory);
    }

    /// <summary>要件 2-4: 既定より高く天井キーの内側の上書きは、そのテナントだけを上げる。</summary>
    [Fact]
    public void Resolve_WhenOverrideAboveDefaultWithinCeiling_RaisesOnlyThatTenant()
    {
        // Arrange
        var deployment = Create(memoryMiB: 512, ceiling: new TenantLimitCeilingOptions { MemoryLimitMiB = 2048 });

        // Act
        var overridden = deployment.Resolve(TenantLimitCatalog.SandboxMemoryMiB, 1024m);
        var other = deployment.Resolve(TenantLimitCatalog.SandboxMemoryMiB, null);

        // Assert
        Assert.Equal(1024m, overridden.Value);
        Assert.Equal(512m, other.Value);
    }

    /// <summary>許可件数の天井キーを下げると、上書きの無いテナントの実効値は既定 32 からその天井へ下がる。</summary>
    [Fact]
    public void Resolve_WhenGrantCeilingBelowConstant_ClampsDefaultToCeiling()
    {
        // Arrange
        var deployment = Create(ceiling: new TenantLimitCeilingOptions { PrincipalGrantProjects = 16 });

        // Act
        var projects = deployment.Resolve(TenantLimitCatalog.PrincipalGrantProjects, null);

        // Assert
        Assert.Equal((16m, 16m), (projects.Value, projects.Ceiling));
    }

    /// <summary>上書きも天井キーも無いテナント内の作成件数は、既定 200 / 2,000 / 500 が実効値で、天井はコード絶対天井 1,000 / 10,000 / 2,000 になる。</summary>
    [Fact]
    public void Resolve_WhenNoOverride_TenantResourceCountsUseDefaultsUnderCodeMaximum()
    {
        // Arrange
        var deployment = Create();

        // Act
        var projects = deployment.Resolve(TenantLimitCatalog.TenantProjects, null);
        var definitions = deployment.Resolve(TenantLimitCatalog.TenantDefinitions, null);
        var schedules = deployment.Resolve(TenantLimitCatalog.TenantSchedules, null);

        // Assert
        Assert.Equal((200m, TenantLimitValueSource.DeploymentDefault, 1000m), (projects.Value, projects.Source, projects.Ceiling));
        Assert.Equal((2000m, TenantLimitValueSource.DeploymentDefault, 10000m), (definitions.Value, definitions.Source, definitions.Ceiling));
        Assert.Equal((500m, TenantLimitValueSource.DeploymentDefault, 2000m), (schedules.Value, schedules.Source, schedules.Ceiling));
    }

    /// <summary>テナント内の作成件数は、既定より上でコード絶対天井の内側の上書きを保存でき、そのテナントだけが上がる。</summary>
    [Fact]
    public void Resolve_WhenTenantResourceOverrideAboveDefault_RaisesOnlyThatTenant()
    {
        // Arrange
        var deployment = Create();

        // Act
        var validation = deployment.ValidateOverride(TenantLimitCatalog.TenantProjects, 800m);
        var overridden = deployment.Resolve(TenantLimitCatalog.TenantProjects, 800m);
        var other = deployment.Resolve(TenantLimitCatalog.TenantProjects, null);

        // Assert
        Assert.Equal(TenantLimitOverrideValidation.Valid, validation);
        Assert.Equal((800m, TenantLimitValueSource.Override), (overridden.Value, overridden.Source));
        Assert.Equal(200m, other.Value);
    }

    /// <summary>テナント内の作成件数の天井キーを既定より下げると、上書きの無いテナントの実効値もその天井まで下がる。</summary>
    [Fact]
    public void Resolve_WhenTenantResourceCeilingBelowDefault_ClampsDefaultToCeiling()
    {
        // Arrange
        var deployment = Create(ceiling: new TenantLimitCeilingOptions { TenantDefinitions = 300 });

        // Act
        var definitions = deployment.Resolve(TenantLimitCatalog.TenantDefinitions, null);

        // Assert
        Assert.Equal((300m, 300m), (definitions.Value, definitions.Ceiling));
    }

    /// <summary>テナント内の作成件数の天井キーを既定より上に置くと、既定は変わらず、上書きできる上端だけがその天井になる。</summary>
    [Fact]
    public void Resolve_WhenTenantResourceCeilingAboveDefault_KeepsDefaultAndLimitsOverride()
    {
        // Arrange
        var deployment = Create(ceiling: new TenantLimitCeilingOptions { TenantSchedules = 1000 });

        // Act
        var schedules = deployment.Resolve(TenantLimitCatalog.TenantSchedules, null);
        var aboveCeiling = deployment.ValidateOverride(TenantLimitCatalog.TenantSchedules, 1500m);

        // Assert
        Assert.Equal((500m, 1000m), (schedules.Value, schedules.Ceiling));
        Assert.Equal(TenantLimitOverrideValidation.AboveDeploymentCeiling, aboveCeiling);
    }

    /// <summary>テナント内の作成件数は、コード絶対天井を超える値と小数を上書きとして保存できない。</summary>
    [Fact]
    public void ValidateOverride_WhenTenantResourceOutsideWindowOrFraction_Rejects()
    {
        // Arrange
        var deployment = Create();

        // Act
        var aboveMaximum = deployment.ValidateOverride(TenantLimitCatalog.TenantProjects, 1001m);
        var belowMinimum = deployment.ValidateOverride(TenantLimitCatalog.TenantProjects, 0m);
        var fraction = deployment.ValidateOverride(TenantLimitCatalog.TenantProjects, 10.5m);

        // Assert
        Assert.Equal(TenantLimitOverrideValidation.OutsideCodeWindow, aboveMaximum);
        Assert.Equal(TenantLimitOverrideValidation.OutsideCodeWindow, belowMinimum);
        Assert.Equal(TenantLimitOverrideValidation.KindMismatch, fraction);
    }

    /// <summary>天井を下げて再起動した後に残る、天井より高い上書き行は天井で頭打ちになる。</summary>
    [Fact]
    public void Resolve_WhenStoredOverrideAboveCeiling_ClampsToCeiling()
    {
        // Arrange
        var deployment = Create(timeoutSeconds: 120);

        // Act
        var timeout = deployment.Resolve(TenantLimitCatalog.SandboxTimeoutSeconds, 600m);

        // Assert
        Assert.Equal((120m, TenantLimitValueSource.Override), (timeout.Value, timeout.Source));
    }

    /// <summary>既定の無いメモリでも上書きがあれば実効値は上書きで、天井はコード絶対天井 8192 になる（ランタイム既定に倒れない）。</summary>
    [Fact]
    public void Resolve_WhenOverrideWithoutDefault_UsesOverrideUnderCodeMaximum()
    {
        // Arrange
        var deployment = Create();

        // Act
        var memory = deployment.Resolve(TenantLimitCatalog.SandboxMemoryMiB, 4096m);

        // Assert
        Assert.Equal((4096m, TenantLimitValueSource.Override, 8192m), (memory.Value, memory.Source, memory.Ceiling));
    }

    /// <summary>コード下限より低い保存済みの上書きは、コード下限まで引き上げる。</summary>
    [Fact]
    public void Resolve_WhenStoredOverrideBelowMinimum_RaisesToMinimum()
    {
        // Arrange
        var deployment = Create();

        // Act
        var memory = deployment.Resolve(TenantLimitCatalog.SandboxMemoryMiB, 32m);

        // Assert
        Assert.Equal((64m, TenantLimitValueSource.Override), (memory.Value, memory.Source));
    }

    /// <summary>一覧用に、実効値と一緒にコード下限と実際の天井（コード絶対天井とデプロイ天井の小さいほう）を返す。</summary>
    [Fact]
    public void Resolve_ReturnsMinimumAndEffectiveCeiling()
    {
        // Arrange
        var deployment = Create(cpu: 2m);

        // Act
        var cpu = deployment.Resolve(TenantLimitCatalog.SandboxCpu, null);

        // Assert
        Assert.Equal((0.25m, 2m), (cpu.Minimum, cpu.Ceiling));
    }

    /// <summary>窓と天井の内側で型の合う値は、上書きとして保存してよい。</summary>
    [Fact]
    public void ValidateOverride_WhenWithinWindowAndCeiling_ReturnsValid()
    {
        // Arrange
        var deployment = Create(cpu: 2m);

        // Act
        var result = deployment.ValidateOverride(TenantLimitCatalog.SandboxCpu, 1.25m);

        // Assert
        Assert.Equal(TenantLimitOverrideValidation.Valid, result);
    }

    /// <summary>整数キーへの小数は、型の不一致として拒否する。</summary>
    [Fact]
    public void ValidateOverride_WhenFractionForIntegerKey_ReturnsKindMismatch()
    {
        // Arrange
        var deployment = Create();

        // Act
        var result = deployment.ValidateOverride(TenantLimitCatalog.SandboxTimeoutSeconds, 30.5m);

        // Assert
        Assert.Equal(TenantLimitOverrideValidation.KindMismatch, result);
    }

    /// <summary>コード窓の外の値は、天井より先に窓の外として拒否する（許可件数は 32 を超えられない）。</summary>
    [Fact]
    public void ValidateOverride_WhenAboveCodeMaximum_ReturnsOutsideCodeWindow()
    {
        // Arrange
        var deployment = Create();

        // Act
        var result = deployment.ValidateOverride(TenantLimitCatalog.PrincipalGrantProjects, 33m);

        // Assert
        Assert.Equal(TenantLimitOverrideValidation.OutsideCodeWindow, result);
    }

    /// <summary>コード下限より小さい値は、窓の外として拒否する。</summary>
    [Fact]
    public void ValidateOverride_WhenBelowCodeMinimum_ReturnsOutsideCodeWindow()
    {
        // Arrange
        var deployment = Create();

        // Act
        var result = deployment.ValidateOverride(TenantLimitCatalog.SandboxMemoryMiB, 32m);

        // Assert
        Assert.Equal(TenantLimitOverrideValidation.OutsideCodeWindow, result);
    }

    /// <summary>コード窓の内側でもデプロイ天井を超える値は、天井の外として拒否する。</summary>
    [Fact]
    public void ValidateOverride_WhenAboveDeploymentCeiling_ReturnsAboveDeploymentCeiling()
    {
        // Arrange
        var deployment = Create(memoryMiB: 512);

        // Act
        var result = deployment.ValidateOverride(TenantLimitCatalog.SandboxMemoryMiB, 1024m);

        // Assert
        Assert.Equal(TenantLimitOverrideValidation.AboveDeploymentCeiling, result);
    }

    /// <summary>デプロイ天井ちょうどの値は保存してよい。</summary>
    [Fact]
    public void ValidateOverride_WhenEqualToDeploymentCeiling_ReturnsValid()
    {
        // Arrange
        var deployment = Create(timeoutSeconds: 120);

        // Act
        var result = deployment.ValidateOverride(TenantLimitCatalog.SandboxTimeoutSeconds, 120m);

        // Assert
        Assert.Equal(TenantLimitOverrideValidation.Valid, result);
    }
}
