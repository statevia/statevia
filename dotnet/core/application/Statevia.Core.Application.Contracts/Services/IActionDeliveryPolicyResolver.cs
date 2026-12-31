using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Application.Contracts.Services;

/// <summary>State が呼ぶ Action の配送ポリシー（<c>redeliver</c> / <c>no-redeliver</c>）を、固定した Module の版の宣言から引く。</summary>
/// <remarks>
/// <para>停止の後に実行を復元したとき、結果の分からない Action をもう一度呼んでよいかを決めるために使う。Engine は宣言の置き場所を知らない。</para>
/// <para>宣言の無い Action は標準の <see cref="ActionDeliveryPolicy.Redeliver"/> にする。Action の登録が見つからないか、
/// 実行のテナントから見えないときは、どちらにも倒さずに例外にする（分からないことを推測で埋めない）。</para>
/// </remarks>
public interface IActionDeliveryPolicyResolver
{
    /// <summary>State の Action の配送ポリシーを返す。</summary>
    /// <param name="tenantId">実行のテナント ID。別のテナントに限った Module の宣言は使わない。</param>
    /// <param name="definition">実行が開始したときの版のコンパイル済み定義。</param>
    /// <param name="stateName">State 名。</param>
    /// <returns>作者が宣言した配送ポリシー。宣言が無ければ <see cref="ActionDeliveryPolicy.Redeliver"/>。</returns>
    /// <exception cref="ActionDeliveryPolicyUnavailableException">State に Action の割り当てが無いか、Action が Catalog に無いか、テナントから見えないとき。</exception>
    ActionDeliveryPolicy Resolve(Guid tenantId, CompiledWorkflowDefinition definition, string stateName);
}
