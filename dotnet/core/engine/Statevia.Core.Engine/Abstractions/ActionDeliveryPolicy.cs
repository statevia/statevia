namespace Statevia.Core.Engine.Abstractions;

/// <summary>
/// Action の配送ポリシー。Restore の後に、結果の分からない Action（発行済みで Fact が無いもの）をもう一度呼んでよいかを表す。
/// </summary>
/// <remarks>
/// 標準は <see cref="Redeliver"/>（少なくとも 1 回届き、2 回以上届くことがある）。<see cref="NoRedeliver"/> の Action は二度届けず、
/// 結果が分からなければ失敗（<see cref="CheckpointFailureCodes.ActionOutcomeUnknown"/>）にして、人に判断を返す。
/// 宣言の置き場は Host 側（<see cref="IExecutionEngine.Run"/> に配送ポリシーを返す関数として渡す）。
/// </remarks>
public enum ActionDeliveryPolicy
{
    /// <summary>結果の分からない Action を、同じ入力と冪等キーで再発行する（標準）。</summary>
    Redeliver,

    /// <summary>結果の分からない Action を呼ばずに、失敗にする。成功にも黙った再実行にもしない。</summary>
    NoRedeliver,
}

/// <summary>Engine が Checkpoint のノードに残す失敗理由のコード。</summary>
public static class CheckpointFailureCodes
{
    /// <summary>
    /// 配送ポリシーが <see cref="ActionDeliveryPolicy.NoRedeliver"/> の Action が、結果の分からないまま止まっていた。
    /// </summary>
    public const string ActionOutcomeUnknown = "action.outcome_unknown";
}
