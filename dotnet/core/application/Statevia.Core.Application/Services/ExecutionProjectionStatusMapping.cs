using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Application.Services;

/// <summary>Engine の断面から、<c>executions.status</c> に書く値を決める。</summary>
internal static class ExecutionProjectionStatusMapping
{
    /// <summary>断面の終わり方を実行の状態に写す。終わっていなければ <c>Running</c>。</summary>
    /// <param name="checkpoint">Engine から取った断面。</param>
    /// <returns>実行の状態（<see cref="ExecutionProjectionStatuses"/>）。</returns>
    public static string ToProjectionStatus(this ExecutionRuntimeCheckpoint checkpoint) => checkpoint switch
    {
        { IsCompleted: true } => ExecutionProjectionStatuses.Completed,
        { IsCancelled: true } => ExecutionProjectionStatuses.Cancelled,
        { IsFailed: true } => ExecutionProjectionStatuses.Failed,
        _ => ExecutionProjectionStatuses.Running
    };
}
