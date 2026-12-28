namespace Statevia.Core.Engine.Abstractions;

/// <summary>
/// 実行グラフの Node が <c>Failed</c> で閉じたときの失敗理由。公開コードと許可した引数だけを持つ。
/// </summary>
/// <remarks>
/// <para>例外の本文・スタック・input・output・バインディングの値は持たない。利用者が読む文は Studio の辞書がコードから作る。</para>
/// <para>Engine は公開コードの一覧（カタログ）を知らない。コードは状態の実行器が <see cref="StateExecutionFailedException"/> で渡す。
/// 渡されなかった失敗は <see cref="GenericCode"/> になる。Engine が自分で付けるコードは <see cref="ValueTooDeepCode"/> だけ。</para>
/// </remarks>
/// <param name="Code">公開コード（例: <c>action.binding.unavailable</c>）。</param>
/// <param name="Arguments">許可した引数。キーと値はどちらも識別子で、値に機微な文字列を入れない。無ければ空。</param>
public sealed record NodeFailure(string Code, IReadOnlyDictionary<string, string> Arguments)
{
    /// <summary>
    /// 理由を特定できない失敗の公開コード。
    /// </summary>
    /// <remarks>
    /// 実行器がコードを渡さずに投げた例外は、型や本文によらずこのコードにする。本文から理由を推測しない。
    /// </remarks>
    public const string GenericCode = "action.failed";

    /// <summary>
    /// input / output / vars の値が深すぎて、実行の記録に残せない失敗の公開コード。
    /// </summary>
    /// <remarks>
    /// Engine が値を受け取った時点で付ける。input と合流では Action を始めず、output では Action が 1 回動いた後に失敗にする。
    /// </remarks>
    public const string ValueTooDeepCode = "execution.value.too_deep";

    /// <summary>引数なしの <see cref="ValueTooDeepCode"/>。</summary>
    public static NodeFailure ValueTooDeep { get; } = new(ValueTooDeepCode, new Dictionary<string, string>(StringComparer.Ordinal));

    /// <summary>引数なしの <see cref="GenericCode"/>。</summary>
    public static NodeFailure Generic { get; } = new(GenericCode, new Dictionary<string, string>(StringComparer.Ordinal));
}
