using Statevia.Core.Application.Contracts.Limits;

namespace Statevia.Core.Application.Limits;

/// <summary>
/// テナント内の作成件数を、テナント上限（ソフトリミット）の実効値と比べ、達していれば作成を拒否する。
/// </summary>
/// <remarks>
/// <para>Project の作成、定義の作成と復元、定期実行の作成が、認可と入力の検証のあと、保存の前に呼ぶ。件数は呼び出し側がリポジトリで数えて渡す。ここでは DB を読まない。</para>
/// <para>実効値はプロセス内のスナップショット（<see cref="ITenantLimitResolver"/>）から読む。上書きを変えてから約 30 秒が過ぎれば、次の作成から新しい上限で判定する。</para>
/// <para>件数を数えてから保存するまでを直列にはしない。同時に届いた作成の要求の数だけ、件数が上限を超えうる。上限を下げても既にあるものは消さず、次の作成だけを拒否する。</para>
/// </remarks>
/// <param name="limits">テナント上限の実効値の解決。</param>
public sealed class TenantResourceLimitGuard(ITenantLimitResolver limits)
{
    /// <summary>件数が実効値より少ないことを要求する。</summary>
    /// <param name="tenantId">作成するテナント（<c>tenants.tenant_id</c>）。</param>
    /// <param name="key">件数のキー（<see cref="TenantLimitCatalog.TenantProjects"/> など）。</param>
    /// <param name="currentCount">そのテナントのいまの件数。</param>
    /// <exception cref="TenantLimitExceededException">件数が実効値以上のとき。</exception>
    public void EnsureBelowLimit(Guid tenantId, TenantLimitKey key, int currentCount)
    {
        ArgumentNullException.ThrowIfNull(key);
        var limit = ResolveLimit(tenantId, key);
        if (currentCount >= limit)
            throw new TenantLimitExceededException(key, limit);
    }

    /// <summary>件数のキーの、テナントの実効値を件数として返す。</summary>
    /// <remarks>件数のキーは整数の種類で、必ずデプロイ既定があるので、実効値が無いのは実装の誤り。</remarks>
    private int ResolveLimit(Guid tenantId, TenantLimitKey key) =>
        limits.Resolve(tenantId, key).Value is { } value
            ? decimal.ToInt32(value)
            : throw new InvalidOperationException($"{key.Name} has no effective value.");
}
