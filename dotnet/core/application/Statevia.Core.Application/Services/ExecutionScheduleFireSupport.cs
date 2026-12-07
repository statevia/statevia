using Microsoft.Extensions.Logging;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Scheduling;

namespace Statevia.Core.Application.Services;

/// <summary>スケジュール発火のログと、テナントごとの停滞判定に使う Action タイムアウトの解決。</summary>
/// <remarks>
/// <para>Dispatcher のコンストラクタ引数を増やさないための組。どれもプロセス内で共有する。</para>
/// <para>停滞判定の閾値は、テナントの <c>sandbox.timeoutSeconds</c> に上書きがあればその実効秒、無ければプロセスの <see cref="ActionTimeout"/>（Container の開始と同じ値）。</para>
/// </remarks>
/// <param name="Logger">構造化ログ。</param>
/// <param name="ActionTimeout">上書きの無いテナントの停滞判定に使う実効 Action タイムアウト。</param>
/// <param name="Limits">テナント上限の実効値。</param>
internal sealed record ExecutionScheduleFireSupport(
    ILogger<ExecutionScheduleFireSupport> Logger,
    EffectiveActionTimeoutSettings ActionTimeout,
    ITenantLimitResolver Limits)
{
    /// <summary>テナントの停滞判定に使う Action タイムアウトを解決する。</summary>
    /// <remarks>
    /// <para>上書きがあれば、その実効秒（CLI がコード窓の内側に限って保存し、実効値もコード窓に収める）。</para>
    /// <para>上書きが無ければ <see cref="EffectiveActionTimeoutSettings.TryResolve"/> のまま、窓の外の設定は補正せず失敗にする（起動時の検証で通常は起きない）。</para>
    /// </remarks>
    /// <param name="tenantId">点検するテナント。</param>
    /// <param name="timeout">解決した時間。</param>
    /// <returns>解決できたら true。</returns>
    public bool TryResolveActionTimeout(Guid tenantId, out TimeSpan timeout)
    {
        if (Limits.Resolve(tenantId, TenantLimitCatalog.SandboxTimeoutSeconds) is { Source: TenantLimitValueSource.Override, Value: { } seconds })
        {
            timeout = TimeSpan.FromSeconds(decimal.ToInt32(seconds));
            return true;
        }

        return ActionTimeout.TryResolve(out timeout);
    }
}
