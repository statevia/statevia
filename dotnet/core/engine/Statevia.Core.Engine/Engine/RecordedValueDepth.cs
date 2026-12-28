using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using System.Text.Json;

namespace Statevia.Core.Engine.Engine;

/// <summary>
/// 実行の記録（実行グラフと Checkpoint）に残す input / output / vars の深さを検査する。
/// </summary>
/// <remarks>
/// <para>深すぎる値は JSON に書けず、実行の記録を保存できない。保存のときに失敗すると、Action がやり直されるか、
/// 分岐の親が進まなくなるので、Engine が値を受け取った時点で検査し、そのノードを
/// <see cref="NodeFailure.ValueTooDeepCode"/> の <c>Failed</c> にする。</para>
/// <para>深さは、値の中のオブジェクトと配列のネストの段数。スカラーは 0、空のオブジェクトと配列は 1。</para>
/// </remarks>
internal static class RecordedValueDepth
{
    /// <summary>値の深さの上限（58 段）。</summary>
    /// <remarks>
    /// <c>System.Text.Json</c> は既定で 64 段までしか読み書きしない。記録は値を包んで書き、包みがいちばん深いのは
    /// Engine 単体の枝の範囲を持つ Checkpoint の 6 段（<c>branchScopes[].context.states.名前.output</c>）なので、64 から 6 を引いた値にする。
    /// 記録の形を変えて包みを深くするときは、この値も見直す。
    /// </remarks>
    public const int MaxDepth = 58;

    // 型の決まったオブジェクトを JSON にするときの上限。System.Text.Json は上限と同じ段数のオブジェクトを拒否するので 1 段足す。
    private static readonly JsonSerializerOptions MeasureOptions = new() { MaxDepth = MaxDepth + 1 };

    /// <summary>値の深さが上限を超えるか。</summary>
    /// <remarks>
    /// 循環参照も深すぎる値として扱う。深さ以外の理由で JSON にできない値（対応しない型など）は対象外で、超えないと答える。
    /// </remarks>
    /// <param name="value">検査する値。</param>
    /// <param name="wrappingDepth">値を包む段数（<c>vars</c> の代入先のパスの段数など）。</param>
    /// <returns>包みと値の段数の合計が <see cref="MaxDepth"/> を超えるとき <see langword="true"/>。</returns>
    public static bool Exceeds(object? value, int wrappingDepth = 0) =>
        ExceedsBudget(value, MaxDepth - wrappingDepth);

    /// <summary>状態の <c>output</c> のパスが、代入する値を <c>$.vars</c> の下で何段包むか。</summary>
    /// <remarks>定義の検証と実行時の検査で数え方をそろえるため、ここだけで数える。</remarks>
    /// <param name="outputPath">状態の <c>output</c> のパス。無ければ <see langword="null"/>。</param>
    /// <returns>先頭の <c>vars</c> を除いた段数。パスが無い、または読めないときは 0。</returns>
    public static int GetVarsPathDepth(string? outputPath) =>
        outputPath is not null && SimpleJsonPath.TryGetSegments(outputPath, out var segments)
            ? segments.Count - 1
            : 0;

    /// <summary>値の深さが、残りの段数を超えるか。残りが負になった時点で止まるので、循環があっても終わる。</summary>
    private static bool ExceedsBudget(object? value, int budget) =>
        budget < 0
        || value switch
        {
            null or string => false,
            JsonElement { ValueKind: JsonValueKind.Object } element =>
                budget == 0 || element.EnumerateObject().Any(property => ExceedsBudget(property.Value, budget - 1)),
            JsonElement { ValueKind: JsonValueKind.Array } element =>
                budget == 0 || element.EnumerateArray().Any(item => ExceedsBudget(item, budget - 1)),
            JsonElement => false,
            IReadOnlyDictionary<string, object?> map =>
                budget == 0 || map.Values.Any(item => ExceedsBudget(item, budget - 1)),
            IReadOnlyList<object?> list =>
                budget == 0 || list.Any(item => ExceedsBudget(item, budget - 1)),
            _ when value.GetType().IsPrimitive => false,
            _ => SerializedExceedsBudget(value, budget)
        };

    /// <summary>辞書とリスト以外の値を、JSON にしてから測る。</summary>
    private static bool SerializedExceedsBudget(object value, int budget)
    {
        try
        {
            return ExceedsBudget(JsonSerializer.SerializeToElement(value, MeasureOptions), budget);
        }
        catch (JsonException)
        {
            // System.Text.Json は、深さの超過と循環参照をこの例外で知らせる。
            return true;
        }
        catch (Exception exception) when (exception is NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }
}
