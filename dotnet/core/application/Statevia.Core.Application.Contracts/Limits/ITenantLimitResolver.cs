namespace Statevia.Core.Application.Contracts.Limits;

/// <summary>
/// テナント上限の実効値を、プロセス内のスナップショットとデプロイ側の値から返す。
/// </summary>
/// <remarks>
/// <para>API・Worker・Scheduler が同じ解決を使う。評価は DB を待たずに同期で返る。スナップショットは各プロセスが裏で一定の間隔（30 秒）ごとに読み直し、評価は読み直しのきっかけにならない。</para>
/// <para>再読込が一度も成功していないあいだは上書き無しとしてデプロイ既定を返し、失敗したときは直前に成功したスナップショットを使い続ける。どちらでも無制限にはしない。</para>
/// <para>上書きの変更が別プロセスで書かれても、次の再読込が終わるまでは古い値でありうる。書いてから再読込の間隔（30 秒）と再読込 2 回分の時間（通常は 1 秒未満）が過ぎれば、DB が応答している限り、どの評価も新しい値を返す。</para>
/// </remarks>
public interface ITenantLimitResolver
{
    /// <summary>テナントの 1 キーの実効値を返す。</summary>
    /// <param name="tenantId">評価するテナント（<c>tenants.tenant_id</c>）。</param>
    /// <param name="key">カタログのキー。</param>
    /// <returns>実効値と出どころ。</returns>
    TenantLimitResolution Resolve(Guid tenantId, TenantLimitKey key);
}
