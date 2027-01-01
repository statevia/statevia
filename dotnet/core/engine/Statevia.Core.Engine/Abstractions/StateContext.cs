using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Statevia.Core.Engine.Abstractions;

/// <summary>
/// 状態実行に渡されるコンテキスト。
/// Wait/Resume 用のイベント、完了済み状態の出力参照、実行インスタンス ID などを提供します。
/// </summary>
public sealed class StateContext
{
    /// <summary>Wait で待機するイベントを提供します。Resume で再開できます。</summary>
    public required IEventProvider Events { get; init; }

    /// <summary>Join で参照する、完了済み状態の出力を読み取り専用で提供します。</summary>
    public required IReadOnlyStateStore Store { get; init; }

    /// <summary>実行インスタンス ID。</summary>
    public required string ExecutionId { get; init; }

    /// <summary>現在実行中の状態名。</summary>
    public required string StateName { get; init; }

    /// <summary>Action の冪等キー（<see cref="ActionIdempotencyKey"/>）。同じ論理的な呼び出しなら、停止の後に再発行されても変わらない。</summary>
    /// <remarks>
    /// Action は標準では少なくとも 1 回届き、2 回以上届くことがある。外部のサービスへこの値を渡すと、重複した呼び出しを見分けられる。
    /// 材料は実行 ID・State 名・<see cref="Occurrence"/> だけで、入力や秘密は含まない。<c>X-Idempotency-Key</c> とは別の値である。
    /// </remarks>
    public required string IdempotencyKey { get; init; }

    /// <summary>同じ実行の中で、同じ State に何回目に到達したか（1 始まり）。</summary>
    /// <remarks>循環で同じ State にもう一度着くと増え、<see cref="IdempotencyKey"/> も変わる。再発行では増えない。</remarks>
    public required int Occurrence { get; init; }

    /// <summary>この論理的な呼び出しを届けた回数（1 始まり）。再発行のたびに増える。</summary>
    /// <remarks>
    /// 届けると決めた回数である。発行を記録した後、呼ぶ前に止まった分も数えるので、2 以上でも前の呼び出しが動いたとは限らない。
    /// 重複の防止には、この値ではなく <see cref="IdempotencyKey"/> を使う。
    /// </remarks>
    public required int DeliveryCount { get; init; }

    /// <summary>
    /// 実行グラフ上のノード ID（ノードスコープ Wait / Resume の相関キー）。
    /// </summary>
    /// <remarks>未設定時、Wait 実装は <see cref="StateName"/> をフォールバックに使う。</remarks>
    public string? NodeId { get; init; }

    /// <summary>
    /// ユーザー定義 State から利用できるロガー。
    /// 出力オブジェクトや Start <c>input</c> の生値を直接記録しないこと（機微 IO 方針）。
    /// </summary>
    public ILogger Logger { get; init; } = NullLogger.Instance;
}
