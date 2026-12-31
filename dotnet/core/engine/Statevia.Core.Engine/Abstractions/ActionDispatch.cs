namespace Statevia.Core.Engine.Abstractions;

/// <summary>
/// これから Action を呼ぶ 1 回分の情報。ステップが決め、保存したあとで呼ぶ。
/// </summary>
/// <remarks>
/// <para>冪等キー（<see cref="IdempotencyKey"/>）は同じ論理的な呼び出しなら、再発行しても変わらない。Action は標準では少なくとも 1 回届き、2 回以上届くことがある。</para>
/// <para>冪等キー・Occurrence・DeliveryCount は、<see cref="StateContext"/> に載せて Action の実装へ渡す。</para>
/// </remarks>
/// <param name="ExecutionId">実行 ID。</param>
/// <param name="NodeId">発行済みのノードの ID。</param>
/// <param name="StateName">State 名。</param>
/// <param name="Occurrence">同じ State を何回目に通るか（1 始まり）。</param>
/// <param name="Input">Action に渡す入力。</param>
/// <param name="IdempotencyKey">冪等キー（<see cref="ActionIdempotencyKey.Create"/>）。</param>
/// <param name="DeliveryCount">この論理的な呼び出しを届ける回数（1 回目は 1。再発行のたびに 1 増える）。</param>
public sealed record ActionDispatch(
    string ExecutionId,
    string NodeId,
    string StateName,
    int Occurrence,
    object? Input,
    string IdempotencyKey,
    int DeliveryCount);
