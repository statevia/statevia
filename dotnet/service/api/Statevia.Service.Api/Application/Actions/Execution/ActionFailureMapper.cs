using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Core.Application.Contracts.Validation;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Service.Api.Application.Actions.Execution;

/// <summary>
/// Action の失敗結果（内部の <c>ErrorCode</c>）を、ノードに残す公開コードと許可引数（<see cref="NodeFailure"/>）へ写す。
/// </summary>
/// <remarks>
/// <para>公開コードは閉じたカタログで、表に無い内部コード（モジュールの任意コードを含む）は引数なしの <c>action.failed</c> にする。</para>
/// <para><c>ErrorMessage</c> は読まない。引数は解決側が <see cref="ActionExecutionResult.ErrorArguments"/> で分けて渡した識別子だけを使い、
/// 公開コードごとに許可したキーで、識別子の規則（英字始まり・64 文字以内）を満たす値だけを残す。満たさない引数は捨てる。</para>
/// <para>HTTP の <c>error.code</c> とは別の一覧である。</para>
/// </remarks>
internal static class ActionFailureMapper
{
    /// <summary>バインディングを InProcess で拒否した。</summary>
    public const string BindingRejectedCode = "action.binding.rejected";

    /// <summary>バインディングの参照を解決できない。</summary>
    public const string BindingUnavailableCode = "action.binding.unavailable";

    /// <summary>Action Host が構成されていない。</summary>
    public const string HostNotConfiguredCode = "action.host.not_configured";

    /// <summary>Action Host の空きが無い。</summary>
    public const string HostBusyCode = "action.host.busy";

    /// <summary>Action Host に接続できない。</summary>
    public const string HostUnavailableCode = "action.host.unavailable";

    /// <summary>Action の実行が時間切れになった。</summary>
    public const string TimeoutCode = "action.timeout";

    /// <summary>Action が見つからない、またはテナントから見えない。</summary>
    public const string NotFoundCode = "action.not_found";

    /// <summary>サンドボックスのランタイムが構成されていない。</summary>
    public const string SandboxNotConfiguredCode = "action.sandbox.not_configured";

    /// <summary>
    /// 引数の値の上限。バインディング参照名の既存規則（<see cref="IdentifierConstraints.EventNameMaxLength"/>）に合わせて 64 文字。
    /// </summary>
    private const int ArgumentMaxLength = IdentifierConstraints.EventNameMaxLength;

    private static readonly IReadOnlyList<string> NoArgumentKeys = [];

    private static readonly IReadOnlyList<string> BindingUnavailableArgumentKeys =
        [ActionBindingDispatch.SlotArgument, ActionBindingDispatch.BindingNameArgument];

    /// <summary>失敗結果を公開の失敗理由へ写す。</summary>
    /// <param name="result">失敗した Action 実行結果。</param>
    /// <returns>公開コードと許可引数。カタログに無いときは <see cref="NodeFailure.Generic"/>。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="result"/> が null。</exception>
    public static NodeFailure Map(ActionExecutionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var (code, allowedKeys) = result.ErrorCode switch
        {
            ActionBindingDispatch.RejectedCode => (BindingRejectedCode, NoArgumentKeys),
            ActionBindingDispatch.UnavailableCode => (BindingUnavailableCode, BindingUnavailableArgumentKeys),
            ActionExecutionErrorCodes.ActionHostNotConfigured => (HostNotConfiguredCode, NoArgumentKeys),
            ActionExecutionErrorCodes.ActionHostBusy => (HostBusyCode, NoArgumentKeys),
            ActionExecutionErrorCodes.ActionHostUnavailable => (HostUnavailableCode, NoArgumentKeys),
            ActionExecutionErrorCodes.SandboxTimeout or ActionExecutionErrorCodes.DeadlineExceeded => (TimeoutCode, NoArgumentKeys),
            ActionExecutionErrorCodes.UnknownAction or ActionExecutionErrorCodes.ActionNotVisible => (NotFoundCode, NoArgumentKeys),
            ActionExecutionErrorCodes.SandboxRuntimeNotConfigured => (SandboxNotConfiguredCode, NoArgumentKeys),
            _ => (NodeFailure.GenericCode, NoArgumentKeys),
        };

        if (code == NodeFailure.GenericCode)
        {
            return NodeFailure.Generic;
        }

        return new NodeFailure(code, FilterArguments(result.ErrorArguments, allowedKeys));
    }

    /// <summary>許可キーで、識別子の規則を満たす値だけを残す。</summary>
    private static Dictionary<string, string> FilterArguments(
        IReadOnlyDictionary<string, string>? arguments,
        IReadOnlyList<string> allowedKeys) =>
        allowedKeys
            .Where(key => arguments is not null
                && arguments.TryGetValue(key, out var value)
                && value is not null
                && IdentifierConstraints.IsValid(value, ArgumentMaxLength))
            .ToDictionary(key => key, key => arguments![key], StringComparer.Ordinal);
}
