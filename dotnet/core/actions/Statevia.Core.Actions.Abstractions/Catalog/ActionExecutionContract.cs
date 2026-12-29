using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Actions.Abstractions.Catalog;

/// <summary>Execution Contract。作者が Action ごとに宣言する、起動口・リソースの推奨・配送ポリシー。</summary>
/// <remarks>
/// <para>
/// 作者が書いた値をそのまま持つ宣言値で、実行のときに使う実効値ではない。リソースはテナント上限とプラットフォームの設定で抑えられる。
/// Execution Mode（隔離の強さ）はここに含まれない。Policy が決める。
/// </para>
/// <para>Module の Action は <c>module.yaml</c> の <c>execution</c> から、Builtin の Action はコードから作る。</para>
/// </remarks>
/// <param name="DeliveryPolicy">停止の後に、結果の分からない Action をもう一度呼んでよいか。</param>
/// <param name="Entrypoint">起動口。Builtin の Action はホストの中のコードで動くので <see langword="null"/>。</param>
/// <param name="Resources">作者が推奨するリソース。宣言が無ければ <see langword="null"/>。</param>
public sealed record ActionExecutionContract(
    ActionDeliveryPolicy DeliveryPolicy,
    ActionEntrypoint? Entrypoint = null,
    ActionResourceRecommendation? Resources = null);
