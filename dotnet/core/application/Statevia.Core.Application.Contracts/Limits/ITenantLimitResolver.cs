namespace Statevia.Core.Application.Contracts.Limits;

/// <summary>
/// テナント上限の実効値を、プロセス内のスナップショットとデプロイ側の値から返す。
/// </summary>
/// <remarks>
/// <para>API・Worker・Scheduler が同じ解決を使う。評価は DB を待たずに同期で返り、スナップショットが古いときは裏の再読込を 1 本だけ起こす。</para>
/// <para>再読込が一度も成功していないあいだは上書き無しとしてデプロイ既定を返し、失敗したときは直前に成功したスナップショットを使い続ける。どちらでも無制限にはしない。</para>
/// <para>上書きの変更が別プロセスで書かれても、次の再読込が終わるまで古い値でありうる（目安は約 10 秒）。</para>
/// </remarks>
public interface ITenantLimitResolver
{
    /// <summary>テナントの 1 キーの実効値を返す。</summary>
    /// <param name="tenantId">評価するテナント（<c>tenants.tenant_id</c>）。</param>
    /// <param name="key">カタログのキー。</param>
    /// <returns>実効値と出どころ。</returns>
    TenantLimitResolution Resolve(Guid tenantId, TenantLimitKey key);
}
