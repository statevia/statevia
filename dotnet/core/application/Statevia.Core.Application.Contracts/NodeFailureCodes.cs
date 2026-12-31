using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Application.Contracts;

/// <summary>
/// 実行グラフのノードの失敗理由（<see cref="NodeFailure"/>）に入る公開コードの一覧。
/// </summary>
/// <remarks>
/// <para>利用者向けの正本は <c>docs/specifications/execution/execution-graph.md</c> の「failure 契約」。一覧は閉じていて、
/// クライアントは一覧に無いコードを汎用の失敗として扱う。コードを足すときはここに定数を足し、同じ PR で文書の表と Studio の辞書にも足す。</para>
/// <para>HTTP のエラー応答の <c>error.code</c>（<see cref="ApiErrorCodes"/>）とは別の一覧である。</para>
/// <para><c>action.*</c> は Action の実行結果から写すコードで、写し方は Service API の Action の実行の層が持つ。
/// <c>execution.*</c> は Action の結果によらず、実行を動かす側の事情で付けるコードである。</para>
/// </remarks>
public static class NodeFailureCodes
{
    /// <summary>アクションバインディングを参照する状態を、バインディングを解決できない経路（InProcess）で実行しようとした。</summary>
    public const string ActionBindingRejected = "action.binding.rejected";

    /// <summary>アクションバインディングの参照を解決できない（未定義・許可されていない・復元できない）。</summary>
    public const string ActionBindingUnavailable = "action.binding.unavailable";

    /// <summary>Action Host が構成されていない。</summary>
    public const string ActionHostNotConfigured = "action.host.not_configured";

    /// <summary>Action Host の空きを期限までに得られなかった。</summary>
    public const string ActionHostBusy = "action.host.busy";

    /// <summary>Action Host に接続できない。</summary>
    public const string ActionHostUnavailable = "action.host.unavailable";

    /// <summary>Action の実行が時間切れになった。</summary>
    public const string ActionTimeout = "action.timeout";

    /// <summary>Action が見つからない、または実行テナントから見えない。</summary>
    public const string ActionNotFound = "action.not_found";

    /// <summary>サンドボックスのランタイムが構成されていない。</summary>
    public const string ActionSandboxNotConfigured = "action.sandbox.not_configured";

    /// <summary>
    /// 結果不明。Action を呼んだ後、結果を保存する前に止まり、成功したか失敗したかが分からない（<see cref="CheckpointFailureCodes.ActionOutcomeUnknown"/> と同じ値）。
    /// </summary>
    /// <remarks>
    /// 配送ポリシーが <c>no-redeliver</c> の Action だけに付く。Action は再発行せず、<c>on.Failed</c> へも進まずに実行を Failed で終える。引数は無い。
    /// </remarks>
    public const string ActionOutcomeUnknown = CheckpointFailureCodes.ActionOutcomeUnknown;

    /// <summary>上記以外の Action の失敗。理由を特定できない失敗もこのコードにする（<see cref="NodeFailure.GenericCode"/> と同じ値）。</summary>
    public const string ActionFailed = NodeFailure.GenericCode;

    /// <summary>
    /// 実行を動かしていたプロセスが止まり、続きから再開できなかった。
    /// </summary>
    /// <remarks>
    /// 最初の待機（Wait）に達する前の実行は runtime checkpoint の本体を持たないので、動かしていた Worker が止まると続きが分からない。
    /// 開始の work item を取り直した Worker が、開始をやり直さずに実行を Failed にし、途中だったノードにこのコードを残す。
    /// Action の失敗ではない（Action は成功する途中だったかもしれない）。引数は無い。
    /// </remarks>
    public const string ExecutionInterrupted = "execution.interrupted";

    /// <summary>input / output / vars の値が深すぎて、実行の記録に残せない（<see cref="NodeFailure.ValueTooDeepCode"/> と同じ値）。引数は無い。</summary>
    public const string ExecutionValueTooDeep = NodeFailure.ValueTooDeepCode;
}
