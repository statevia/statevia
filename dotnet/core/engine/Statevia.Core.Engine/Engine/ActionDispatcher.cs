using System.Diagnostics;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.ExecutionGraphs;
using Statevia.Core.Engine.FSM;
using Statevia.Core.Engine.Scheduler;

namespace Statevia.Core.Engine.Engine;

/// <summary>
/// ステップが決めた Action を、実行の排他の外で、並列枠を取って呼ぶ。結果は Fact として返し、グラフにも Context にも書かない。
/// </summary>
/// <remarks>
/// <para>書き込みは、返した結果を受ける <see cref="StepCommitter"/> だけが行う（排他の中で、遷移まで 1 ステップで反映する）。</para>
/// <para>Unload による取り消しは結果を返さない（<see langword="null"/>）。Fact は出さず、ノードは発行済みのまま残る。</para>
/// </remarks>
/// <param name="scheduler">並列枠を管理するスケジューラ。</param>
/// <param name="log">実行ログ。</param>
internal sealed class ActionDispatcher(IScheduler scheduler, ExecutionEngine.ExecutionEngineLogger log)
{
    /// <summary>Action を呼んで、結果（Fact）を返す。</summary>
    /// <param name="instance">実行インスタンス。</param>
    /// <param name="eventProvider">実行のイベントプロバイダ。</param>
    /// <param name="pending">呼ぶ Action。</param>
    /// <returns>Action の結果。Unload で打ち切られたときは null。</returns>
    public Task<ActionOutcome?> RunAsync(ExecutionInstance instance, EventProvider eventProvider, PendingDispatch pending)
    {
        var dispatch = pending.Dispatch;
        var context = new StateContext
        {
            Events = eventProvider,
            Store = new ExecutionStateStore(instance),
            ExecutionId = instance.ExecutionId,
            StateName = dispatch.StateName,
            NodeId = dispatch.NodeId,
            Logger = log.CreateStateContextLogger(instance.ExecutionId, dispatch.StateName)
        };

        return RunCoreAsync(
            instance,
            dispatch.NodeId,
            dispatch.StateName,
            pending.Scope,
            async ct =>
            {
                var output = await pending.Executor.ExecuteAsync(context, dispatch.Input, ct).ConfigureAwait(false);
                return output;
            });
    }

    /// <summary>復元した待機のノードで、イベントを待って結果（Fact）を返す。</summary>
    /// <param name="instance">実行インスタンス。</param>
    /// <param name="eventProvider">実行のイベントプロバイダ。</param>
    /// <param name="wait">復元した待機。</param>
    /// <param name="scope">待機のノードが属する枝の範囲。</param>
    /// <returns>待機の結果。Unload で打ち切られたときは null。</returns>
    public Task<ActionOutcome?> RunRestoredWaitAsync(
        ExecutionInstance instance,
        EventProvider eventProvider,
        CheckpointPendingWait wait,
        InProcessBranchScope? scope) =>
        RunCoreAsync(
            instance,
            wait.NodeId,
            wait.NodeName,
            scope,
            async ct =>
            {
                var eventName = await eventProvider
                    .WaitForEventAsync(wait.NodeId, wait.AllowedEvents, notifySuspend: false, ct)
                    .ConfigureAwait(false);
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["event"] = eventName };
            });

    private async Task<ActionOutcome?> RunCoreAsync(
        ExecutionInstance instance,
        string nodeId,
        string stateName,
        InProcessBranchScope? scope,
        Func<CancellationToken, Task<object?>> execute)
    {
        try
        {
            return await scheduler.RunAsync(async ct =>
            {
                var stopwatch = Stopwatch.StartNew();
                try
                {
                    var output = await execute(ct).ConfigureAwait(false);
                    return new ActionOutcome(nodeId, stateName, Fact.Completed, output, null, stopwatch.ElapsedMilliseconds, scope);
                }
                catch (OperationCanceledException exception) when (IsParkUnloadCancellation(instance, exception))
                {
                    return null;
                }
                catch (OperationCanceledException)
                {
                    return new ActionOutcome(nodeId, stateName, Fact.Cancelled, null, null, stopwatch.ElapsedMilliseconds, scope);
                }
#pragma warning disable CA1031 // 例外種別に依らず捕捉し、状態失敗は Failed の Fact としてステップに渡す
                catch (Exception exception)
                {
                    var failure = ToNodeFailure(exception);
                    log.LogStateExecuteFailed(exception, instance.ExecutionId, stateName, nodeId, failure.Code);
                    return new ActionOutcome(nodeId, stateName, Fact.Failed, null, failure, stopwatch.ElapsedMilliseconds, scope);
                }
#pragma warning restore CA1031
            }, instance.ActionCancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (IsParkUnloadCancellation(instance, exception))
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            // 並列枠を待つ間に取り消された（実行器は呼んでいない）。取り消しの Fact として扱う。
            return new ActionOutcome(nodeId, stateName, Fact.Cancelled, null, null, 0, scope);
        }
    }

    /// <summary>
    /// Unload park 由来のキャンセルか。明示 Cancel の <see cref="OperationCanceledException"/> とは区別する。
    /// </summary>
    /// <param name="instance">実行インスタンス。</param>
    /// <param name="exception">捕捉したキャンセル例外。</param>
    /// <returns>park（Unload）として完了事実を出さないとき <see langword="true"/>。</returns>
    internal static bool IsParkUnloadCancellation(ExecutionInstance instance, OperationCanceledException exception) =>
        exception is ExecutionUnloadException || instance.IsUnloaded;

    /// <summary>状態の実行で捕まえた例外から、Node に残す失敗理由を決める。</summary>
    /// <remarks>
    /// 実行器が <see cref="StateExecutionFailedException"/> で渡した理由だけを使う。それ以外は型や本文によらず
    /// <see cref="NodeFailure.Generic"/> にする。例外の本文は Node に残さない。
    /// </remarks>
    /// <param name="exception">捕まえた例外。</param>
    /// <returns>Node に残す失敗理由。</returns>
    internal static NodeFailure ToNodeFailure(Exception exception) =>
        exception switch
        {
            StateExecutionFailedException failed => failed.Failure,
            _ => NodeFailure.Generic,
        };
}
