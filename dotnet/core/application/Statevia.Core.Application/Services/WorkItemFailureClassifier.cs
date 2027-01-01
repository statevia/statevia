using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Application.Services;

/// <summary>work item 処理の例外を恒久 / 一時に分ける。</summary>
/// <remarks>
/// <para>Worker の <c>catch</c> から呼び、判定表を HostedService に散らさない。</para>
/// <para>恒久なのは、定義の版か Checkpoint を戻せないことと、進まない復元が上限に達したこと。所有獲得失敗と、Checkpoint の形式の版が新しいことは一時（新しい Worker なら続けられる）。</para>
/// <para>実行時の Module 欠落は初期セットに入れない（一時障害として Release してよい）。</para>
/// </remarks>
internal static class WorkItemFailureClassifier
{
    /// <summary><see cref="ExecutionValidationMessages.StoredDefinitionVersionInvalid"/> と同じ安定文。</summary>
    internal const string StoredDefinitionVersionInvalidMessage =
        ExecutionValidationMessages.StoredDefinitionVersionInvalid;

    /// <summary>Restore 不能としてログに出す短い理由。</summary>
    internal const string ReasonRestoreInvalid = "restore_invalid";

    /// <summary>定義版行欠落としてログに出す短い理由。</summary>
    internal const string ReasonDefinitionVersionMissing = "definition_version_missing";

    /// <summary>Checkpoint を読めないか、定義と合わないとしてログに出す短い理由。</summary>
    internal const string ReasonCheckpointInvalid = "checkpoint_invalid";

    /// <summary>進まない復元の連続回数の上限としてログに出す短い理由。</summary>
    internal const string ReasonRestoreLimit = "restore_limit";

    /// <summary>試行上限到達としてログに出す短い理由。</summary>
    internal const string ReasonMaxAttempts = "max_attempts";

    /// <summary>所有獲得失敗としてログに出す短い理由。</summary>
    internal const string ReasonOwnershipMiss = "ownership_miss";

    /// <summary>
    /// 定義の版か Checkpoint を戻せないか、進まない復元が上限に達したか。
    /// </summary>
    /// <param name="exception">Worker / Lifecycle が捉えた例外。</param>
    /// <returns>同じ item を Release しても直らないとき <see langword="true"/>。</returns>
    public static bool IsPermanent(Exception exception) => DescribeReason(exception) is not null;

    /// <summary>Checkpoint の形式の版が新しく、この Worker では続けられないか。</summary>
    /// <param name="exception">Worker が捉えた例外。</param>
    /// <returns>新しい Worker に任せるために戻すとき <see langword="true"/>。</returns>
    public static bool NeedsNewerWorker(Exception exception) => exception is CheckpointVersionNewerException;

    /// <summary>続けられない実行に残す失敗理由を選ぶ。</summary>
    /// <param name="exception">恒久の失敗か、試行の上限に達したときの例外。</param>
    /// <returns><see cref="NodeFailureCodes"/> の値。</returns>
    public static string GetFailureCode(Exception exception) =>
        DescribeReason(exception) is null or ReasonRestoreLimit
            ? NodeFailureCodes.ExecutionRestoreLimitExceeded
            : NodeFailureCodes.ExecutionRestoreFailed;

    /// <summary>Restore 不能だけを見る（HTTP 422 写像用）。</summary>
    /// <param name="exception">保存版 Restore が投げた例外。</param>
    /// <returns>保存版が現行コンパイラで戻せないとき <see langword="true"/>。</returns>
    public static bool IsPermanentRestoreFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (IsStoredDefinitionInvalid(current))
                return true;
        }

        return false;
    }

    /// <summary>所有獲得失敗（<c>BeginOwnedSession</c> が null）。上限の対象外。</summary>
    /// <param name="generation">獲得した世代。失敗時は <see langword="null"/>。</param>
    /// <returns>所有を取れなかったとき <see langword="true"/>。</returns>
    public static bool IsOwnershipAcquisitionMiss(long? generation) => generation is null;

    /// <summary>例外から決まる恒久理由。未分類は <see langword="null"/>（上限到達は呼び出し側の attempts）。</summary>
    /// <param name="exception">判定した例外。</param>
    /// <returns>恒久の失敗の短い理由。それ以外は <see langword="null"/>。</returns>
    public static string? DescribeReason(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        switch (exception)
        {
            case CheckpointInvalidException:
                return ReasonCheckpointInvalid;
            case ExecutionRestoreLimitExceededException:
                return ReasonRestoreLimit;
            default:
                break;
        }

        if (IsPermanentRestoreFailure(exception))
            return ReasonRestoreInvalid;

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (IsDefinitionVersionMissing(current))
                return ReasonDefinitionVersionMissing;
        }

        return null;
    }

    private static bool IsDefinitionVersionMissing(Exception exception) =>
        exception is NotFoundException
        && string.Equals(
            exception.Message,
            ExecutionValidationMessages.DefinitionNotFound,
            StringComparison.Ordinal);

    private static bool IsStoredDefinitionInvalid(Exception exception) =>
        string.Equals(exception.Message, StoredDefinitionVersionInvalidMessage, StringComparison.Ordinal)
        && exception is InvalidOperationException or ApiValidationException;
}
