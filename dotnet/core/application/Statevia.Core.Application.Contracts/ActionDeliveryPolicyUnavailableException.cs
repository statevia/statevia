namespace Statevia.Core.Application.Contracts;

/// <summary>結果の分からない Action の配送ポリシーを確かめられず、実行を続けてよいか決められない。</summary>
/// <remarks>
/// 一時の失敗として扱う。Action を呼ばずに work item を戻し、Module が読み込まれた後か別の Worker で試し直す。
/// 恒久の失敗には分類しない。
/// </remarks>
/// <param name="stateName">確かめられなかった State 名。</param>
public sealed class ActionDeliveryPolicyUnavailableException(string stateName)
    : Exception($"The delivery policy of the action in state '{stateName}' could not be resolved.")
{
    /// <summary>確かめられなかった State 名。</summary>
    public string StateName { get; } = stateName;
}
