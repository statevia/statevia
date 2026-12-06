using Microsoft.Extensions.DependencyInjection;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Infrastructure.Security;

namespace Statevia.Runtime.Services;

/// <summary>テナント上限のスナップショットの再読込で、全テナントの上書きを読む。</summary>
internal interface ITenantLimitOverrideReader
{
    /// <summary>全テナントの上書きを 1 回読む。</summary>
    /// <param name="cancellationToken">キャンセル トークン。</param>
    /// <returns>全テナントの上書き。無ければ空。</returns>
    Task<IReadOnlyList<TenantLimitOverride>> ListAsync(CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IPlatformDataAccess"/> で全テナントの上書きを読む。
/// </summary>
/// <remarks>テナントのクエリフィルタを外す読み取りは Platform 専用層だけに置く決まりなので、DB は直接読まない。スナップショットはシングルトンなので、読むたびにスコープを作る。</remarks>
/// <param name="scopeFactory">スコープを作るファクトリ。</param>
internal sealed class PlatformTenantLimitOverrideReader(IServiceScopeFactory scopeFactory) : ITenantLimitOverrideReader
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<TenantLimitOverride>> ListAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var platform = scope.ServiceProvider.GetRequiredService<IPlatformDataAccess>();
        return await platform.ListTenantLimitOverridesAsync(cancellationToken).ConfigureAwait(false);
    }
}
