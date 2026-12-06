using Statevia.Core.Application.Contracts.Limits;

namespace Statevia.Service.Api.Tests.Infrastructure;

/// <summary>テナントごとの上書きをテストから直接与える <see cref="ITenantLimitResolver"/>。</summary>
/// <remarks>
/// <para>スナップショットの再読込を待たずに、上書きの有無で実効値を切り替えるために使う。</para>
/// <para>実効値の計算はプロダクトと同じ <see cref="TenantLimitDeployment.Resolve"/>（デプロイ天井は未設定）。</para>
/// </remarks>
internal sealed class FixedTenantLimitResolver : ITenantLimitResolver
{
    private readonly TenantLimitDeployment _deployment =
        TenantLimitDeployment.Create(null, null, null, 60, new TenantLimitCeilingOptions());

    private readonly Dictionary<(Guid TenantId, TenantLimitKey Key), decimal> _overrides = [];

    /// <summary>テナントの 1 キーに上書きを置く（同じキーは置き換える）。</summary>
    /// <param name="tenantId">テナント。</param>
    /// <param name="key">カタログのキー。</param>
    /// <param name="value">上書きの値。</param>
    public void SetOverride(Guid tenantId, TenantLimitKey key, decimal value) =>
        _overrides[(tenantId, key)] = value;

    /// <inheritdoc />
    public TenantLimitResolution Resolve(Guid tenantId, TenantLimitKey key) =>
        _deployment.Resolve(key, _overrides.TryGetValue((tenantId, key), out var value) ? value : null);
}
