using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Core.Application.Contracts.Validation;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Service.Api.Application.Actions.Execution;

/// <summary>
/// Action の失敗結果（内部の <c>ErrorCode</c>）を、ノードに残す公開コードと許可引数（<see cref="NodeFailure"/>）へ写す。
/// </summary>
/// <remarks>
/// <para>公開コードは閉じたカタログ（<see cref="NodeFailureCodes"/>）で、表に無い内部コード（モジュールの任意コードを含む）は引数なしの <c>action.failed</c> にする。</para>
/// <para><c>ErrorMessage</c> は読まない。引数は解決側が <see cref="ActionExecutionResult.ErrorArguments"/> で分けて渡した識別子だけを使い、
/// 公開コードごとに許可したキーで、識別子の規則（英字始まり・64 文字以内）を満たす値だけを残す。満たさない引数は捨てる。</para>
/// <para>HTTP の <c>error.code</c> とは別の一覧である。</para>
/// </remarks>
internal static class ActionFailureMapper
{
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
            ActionBindingDispatch.RejectedCode => (NodeFailureCodes.ActionBindingRejected, NoArgumentKeys),
            ActionBindingDispatch.UnavailableCode => (NodeFailureCodes.ActionBindingUnavailable, BindingUnavailableArgumentKeys),
            ActionExecutionErrorCodes.ActionHostNotConfigured => (NodeFailureCodes.ActionHostNotConfigured, NoArgumentKeys),
            ActionExecutionErrorCodes.ActionHostBusy => (NodeFailureCodes.ActionHostBusy, NoArgumentKeys),
            ActionExecutionErrorCodes.ActionHostUnavailable => (NodeFailureCodes.ActionHostUnavailable, NoArgumentKeys),
            ActionExecutionErrorCodes.SandboxTimeout or ActionExecutionErrorCodes.DeadlineExceeded => (NodeFailureCodes.ActionTimeout, NoArgumentKeys),
            ActionExecutionErrorCodes.UnknownAction or ActionExecutionErrorCodes.ActionNotVisible => (NodeFailureCodes.ActionNotFound, NoArgumentKeys),
            ActionExecutionErrorCodes.SandboxRuntimeNotConfigured => (NodeFailureCodes.ActionSandboxNotConfigured, NoArgumentKeys),
            _ => (NodeFailureCodes.ActionFailed, NoArgumentKeys),
        };

        if (code == NodeFailureCodes.ActionFailed)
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
