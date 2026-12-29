namespace Statevia.Core.Actions.Abstractions.Catalog;

/// <summary>作者が Action ごとに推奨するリソース（<c>module.yaml</c> の <c>execution.resources</c>）。</summary>
/// <remarks>
/// 推奨値であり、テナント上限とプラットフォームの設定を超えて広げることはできない。
/// 宣言の無い項目は <see langword="null"/> で、0 や既定値に置き換えない。
/// </remarks>
/// <param name="Cpu">CPU の数。0 より大きい。</param>
/// <param name="MemoryMiB">メモリ（MiB）。正の整数。</param>
/// <param name="TimeoutSeconds">1 回の実行のタイムアウト（秒）。正の整数。</param>
public sealed record ActionResourceRecommendation(
    double? Cpu = null,
    int? MemoryMiB = null,
    int? TimeoutSeconds = null);
