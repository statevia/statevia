namespace Statevia.Core.Actions.Abstractions.Execution;

/// <summary>
/// Platform 実行層が <see cref="ActionExecutionResult.ErrorCode"/> に書く内部エラーコード。
/// </summary>
/// <remarks>
/// <para>Service API と Action Host が同じ値を書き、Service API はノードの失敗理由の公開コードへ写す入力にする。
/// 値は gRPC の <c>error_code</c> としても運ぶので変えない。</para>
/// <para>利用者向けの契約ではない。HTTP の <c>error.code</c> とも、ノードの公開コード（<c>action.*</c>）とも別の一覧である。
/// バインディング解決の失敗コードは Service API の <c>ActionBindingDispatch</c> が持つ。</para>
/// </remarks>
public static class ActionExecutionErrorCodes
{
    /// <summary>Action Host のエンドポイントが構成されていない。</summary>
    public const string ActionHostNotConfigured = "ActionHostNotConfigured";

    /// <summary>Action Host の空きを期限までに得られなかった。</summary>
    public const string ActionHostBusy = "ActionHostBusy";

    /// <summary>Action Host に接続できない。</summary>
    public const string ActionHostUnavailable = "ActionHostUnavailable";

    /// <summary>サンドボックスでの実行が時間切れになった。</summary>
    public const string SandboxTimeout = "SandboxTimeout";

    /// <summary>実行の期限を過ぎた（Action Host の RPC 期限を含む）。</summary>
    public const string DeadlineExceeded = "DeadlineExceeded";

    /// <summary>actionId がカタログに無い。</summary>
    public const string UnknownAction = "UnknownAction";

    /// <summary>Action が実行テナントから見えない。</summary>
    public const string ActionNotVisible = "ActionNotVisible";

    /// <summary>サンドボックスのランタイムが構成されていない、または登録されていない。</summary>
    public const string SandboxRuntimeNotConfigured = "SandboxRuntimeNotConfigured";

    /// <summary>Action の実行が例外などで失敗した（原因を分けない汎用コード）。</summary>
    public const string ActionExecutionFailed = "ActionExecutionFailed";
}
