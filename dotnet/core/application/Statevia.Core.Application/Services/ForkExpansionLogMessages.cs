using Microsoft.Extensions.Logging;
using System.Diagnostics.CodeAnalysis;

namespace Statevia.Core.Application.Services;

/// <summary>
/// Fork 物理子展開（Coordinator / HostHandler）用のログ（<see cref="LoggerMessageAttribute"/>）。
/// </summary>
internal static partial class ForkExpansionLogMessages
{
    /// <summary>
    /// Fork の物理子 Execution の展開が 1 回失敗したことを記録する。
    /// </summary>
    /// <remarks>上限の回数に達するまで、間隔を空けて再試行する。上限に達すると <c>ForkExpansionExhausted</c>（30302）を出す。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">失敗の例外。</param>
    /// <param name="attempt">何回目の試行か。</param>
    /// <param name="maxAttempts">試行の上限回数。</param>
    /// <param name="parentExecutionId">親の実行 ID。</param>
    /// <param name="forkNodeId">Fork の元ノード ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30301,
        Level = LogLevel.Warning,
        Message = "Fork expansion attempt failed. Attempt={attempt} MaxAttempts={maxAttempts} ParentExecutionId={parentExecutionId} ForkNodeId={forkNodeId} TenantId={tenantId}")]
    [SuppressMessage(
        "Major Code Smell",
        "S107:Methods should not have too many parameters",
        Justification = "LoggerMessage のテンプレートはプレースホルダごとに引数が必要。")]
    public static partial void ForkExpansionAttemptFailed(
        this ILogger logger,
        Exception exception,
        int attempt,
        int maxAttempts,
        Guid parentExecutionId,
        string forkNodeId,
        Guid tenantId);

    /// <summary>
    /// Fork の物理子 Execution の展開が試行の上限に達したので、親を Failed にし、実行中の子に Cancel の work item を積むことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">最後の試行の例外。</param>
    /// <param name="parentExecutionId">親の実行 ID。</param>
    /// <param name="forkNodeId">Fork の元ノード ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30302,
        Level = LogLevel.Error,
        Message = "Fork expansion exhausted; failing parent and cancelling children. ParentExecutionId={parentExecutionId} ForkNodeId={forkNodeId} TenantId={tenantId}")]
    public static partial void ForkExpansionExhausted(
        this ILogger logger,
        Exception exception,
        Guid parentExecutionId,
        string forkNodeId,
        Guid tenantId);

    /// <summary>
    /// Fork の展開の通知に載った実行 ID が Guid でなかったので、展開を飛ばしたことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="executionId">通知に載った実行 ID（Engine の辞書キー）。</param>
    [LoggerMessage(
        EventId = 30303,
        Level = LogLevel.Warning,
        Message = "Fork expansion skipped: invalid execution id. ExecutionId={executionId}")]
    public static partial void ForkExpansionSkippedInvalidExecutionId(this ILogger logger, string executionId);

    /// <summary>
    /// Fork の展開の通知に対応する親の実行が見つからなかったので、展開を飛ばしたことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="parentExecutionId">親の実行 ID。</param>
    [LoggerMessage(
        EventId = 30304,
        Level = LogLevel.Warning,
        Message = "Fork expansion skipped: parent execution not found. ParentExecutionId={parentExecutionId}")]
    public static partial void ForkExpansionSkippedParentNotFound(this ILogger logger, Guid parentExecutionId);

    /// <summary>
    /// Fork の物理子 Execution の展開に失敗し、親が Failed になったことを記録する。
    /// </summary>
    /// <remarks>親を Failed にするのは展開の処理（<c>ForkChildExecutionCoordinator</c>）で、このログはその結果を受けた側（<c>ForkExpansionHostHandler</c>）が出す。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="parentExecutionId">親の実行 ID。</param>
    /// <param name="forkNodeId">Fork の元ノード ID。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30305,
        Level = LogLevel.Warning,
        Message = "Fork expansion failed; parent marked Failed. ParentExecutionId={parentExecutionId} ForkNodeId={forkNodeId} TenantId={tenantId}")]
    public static partial void ForkExpansionFailedParentMarkedFailed(
        this ILogger logger,
        Guid parentExecutionId,
        string forkNodeId,
        Guid tenantId);

    /// <summary>
    /// 物理子 Execution が終端になり、親の Join を再評価させる <c>Resume</c> の work item（イベント名 <c>statevia.event.child.completed</c>）を親に積んだことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="childExecutionId">終端になった子の実行 ID。</param>
    /// <param name="parentExecutionId">親の実行 ID。</param>
    /// <param name="forkNodeId">Fork の元ノード ID。</param>
    /// <param name="status">子の実行ステータス（投影の値）。</param>
    [LoggerMessage(
        EventId = 30306,
        Level = LogLevel.Information,
        Message = "Fork child terminal signaled to parent. ChildExecutionId={childExecutionId} ParentExecutionId={parentExecutionId} ForkNodeId={forkNodeId} Status={status}")]
    public static partial void ForkChildTerminalSignaled(
        this ILogger logger,
        Guid childExecutionId,
        Guid parentExecutionId,
        string forkNodeId,
        string status);

    /// <summary>
    /// Join の条件が満たされたので、親の Engine で物理 Join を完了することを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="parentExecutionId">親の実行 ID。</param>
    /// <param name="forkNodeId">Fork の元ノード ID。</param>
    /// <param name="joinState">Join の状態名。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30307,
        Level = LogLevel.Information,
        Message = "Fork join satisfied; completing physical join. ParentExecutionId={parentExecutionId} ForkNodeId={forkNodeId} JoinState={joinState} TenantId={tenantId}")]
    public static partial void ForkJoinSatisfied(
        this ILogger logger,
        Guid parentExecutionId,
        string forkNodeId,
        string joinState,
        Guid tenantId);

    /// <summary>
    /// Join が失敗またはキャンセルで終わったので、親に伝え、実行中の兄弟の子を取り消すことを記録する。
    /// </summary>
    /// <param name="logger">ロガー。</param>
    /// <param name="parentExecutionId">親の実行 ID。</param>
    /// <param name="forkNodeId">Fork の元ノード ID。</param>
    /// <param name="failureStatus">親に載せる実行ステータス（投影の値。<c>Failed</c> または <c>Cancelled</c>）。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30308,
        Level = LogLevel.Warning,
        Message = "Fork join failed; propagating to parent. ParentExecutionId={parentExecutionId} ForkNodeId={forkNodeId} FailureStatus={failureStatus} TenantId={tenantId}")]
    public static partial void ForkJoinFailedPropagated(
        this ILogger logger,
        Guid parentExecutionId,
        string forkNodeId,
        string failureStatus,
        Guid tenantId);

    /// <summary>
    /// checkpoint から実行を Engine に載せ直そうとしたが、保存された checkpoint が空か不正だったことを記録する。
    /// </summary>
    /// <remarks>メッセージは Join の場合を挙げるが、Cancel・待機イベントの配送・復旧など、checkpoint から載せ直すすべての経路で出る。このあと例外を投げる。checkpoint の本文は出さず、文字数だけ出す。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="parentExecutionId">載せ直す対象の実行 ID（引数名とログのキーは Join の場合に合わせた名前で、Fork の親とは限らない）。</param>
    /// <param name="checkpointLength">checkpoint の JSON の文字数（無いときは 0）。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30309,
        Level = LogLevel.Warning,
        Message = "Runtime checkpoint is empty or invalid for Join hydrate. ParentExecutionId={parentExecutionId} CheckpointLength={checkpointLength} TenantId={tenantId}")]
    public static partial void RuntimeCheckpointInvalidForHydrate(
        this ILogger logger,
        Guid parentExecutionId,
        int checkpointLength,
        Guid tenantId);

    /// <summary>
    /// checkpoint から実行を Engine に載せ直そうとしたが、保存された checkpoint の JSON を読めなかったことを記録する。
    /// </summary>
    /// <remarks><c>RuntimeCheckpointInvalidForHydrate</c>（30309）に続けて、読めなかった原因の例外があるときだけ出す。メッセージは Join の場合を挙げるが、checkpoint から載せ直すすべての経路で出る。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="exception">JSON を読めなかった例外。</param>
    /// <param name="parentExecutionId">載せ直す対象の実行 ID（引数名とログのキーは Join の場合に合わせた名前で、Fork の親とは限らない）。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30310,
        Level = LogLevel.Warning,
        Message = "Runtime checkpoint deserialize failed for Join hydrate. ParentExecutionId={parentExecutionId} TenantId={tenantId}")]
    public static partial void RuntimeCheckpointDeserializeFailed(
        this ILogger logger,
        Exception exception,
        Guid parentExecutionId,
        Guid tenantId);

    /// <summary>
    /// 同じ Fork の Join が投影の上で既に完了していたので、物理 Join をやり直さずに終えたことを記録する。
    /// </summary>
    /// <remarks>子の終端の通知（<c>statevia.event.child.completed</c>）が再送されたときの冪等の処理。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="parentExecutionId">親の実行 ID。</param>
    /// <param name="forkNodeId">Fork の元ノード ID。</param>
    /// <param name="joinState">Join の状態名。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30311,
        Level = LogLevel.Information,
        Message = "Fork join already completed; skipping re-entry. ParentExecutionId={parentExecutionId} ForkNodeId={forkNodeId} JoinState={joinState} TenantId={tenantId}")]
    public static partial void ForkJoinAlreadyCompleted(
        this ILogger logger,
        Guid parentExecutionId,
        string forkNodeId,
        string joinState,
        Guid tenantId);

    /// <summary>
    /// 物理 Join を完了した後、親が待機や終端へ進んで Engine から外れていたので、投影を Engine から作らずに終えたことを記録する。
    /// </summary>
    /// <remarks>外れる前に Join が進んでいた（checkpoint が終端か、待機か実行中の状態がある）ことを確かめてから出す。checkpoint に待機があるときは、実行グラフのスナップショットを checkpoint から同期してから出す。Join が進まずに外れていたときは、このログを出さずに例外で再試行する。</remarks>
    /// <param name="logger">ロガー。</param>
    /// <param name="parentExecutionId">親の実行 ID。</param>
    /// <param name="forkNodeId">Fork の元ノード ID。</param>
    /// <param name="joinState">Join の状態名。</param>
    /// <param name="tenantId">テナント ID。</param>
    [LoggerMessage(
        EventId = 30312,
        Level = LogLevel.Information,
        Message = "Fork join projection skipped after Wait unload. ParentExecutionId={parentExecutionId} ForkNodeId={forkNodeId} JoinState={joinState} TenantId={tenantId}")]
    public static partial void ForkJoinProjectionSkippedAfterUnload(
        this ILogger logger,
        Guid parentExecutionId,
        string forkNodeId,
        string joinState,
        Guid tenantId);
}
