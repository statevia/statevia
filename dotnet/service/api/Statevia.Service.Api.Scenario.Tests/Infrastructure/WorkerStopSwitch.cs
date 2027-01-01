using System.Collections.Concurrent;
using System.Data.Common;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Statevia.Core.Application.Contracts.Services;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Service.Api.Scenario.Tests.Infrastructure;

/// <summary>Worker のプロセスを落とす位置。</summary>
public enum WorkerStopPoint
{
    /// <summary>落とさない。</summary>
    None,

    /// <summary>最初のステップの保存の直前。</summary>
    BeforeFirstSave,

    /// <summary>ステップの保存の後、<see cref="WorkerStopSwitch.State"/> の Action を呼ぶ直前。</summary>
    BeforeAction,

    /// <summary><see cref="WorkerStopSwitch.State"/> の Action を呼んだ後、その結果の保存の前。</summary>
    AfterAction,

    /// <summary>分岐を保存した後、子を作る直前。</summary>
    BeforeForkExpansion,

    /// <summary>子を作った後、親が休む前。</summary>
    AfterForkExpansion
}

/// <summary>1 つの Host を、決めた位置でプロセスが落ちたのと同じ状態にする。</summary>
/// <remarks>
/// 落ちた後は、その Host のデータベースの操作がすべて失敗する。保存・lease の延長・後始末のどれも残らないので、
/// 別の Host からは、プロセスが消えたのと同じに見える。
/// </remarks>
public sealed class WorkerStopSwitch
{
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _heldStateReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentQueue<string> _calls = new();

    /// <summary>落とす位置。</summary>
    public WorkerStopPoint Point { get; init; }

    /// <summary>Action の前後で落とすときの State 名。</summary>
    public string? State { get; init; }

    /// <summary>Action を始めた後に、終わるまで待たせるか（実行中に外から落とすため）。</summary>
    public bool HoldsActions { get; init; }

    /// <summary>この State の Action だけを、<see cref="ReleaseHeldState"/> を呼ぶまで待たせる。</summary>
    public string? HeldState { get; init; }

    /// <summary>呼ばれた Action（<c>State 名#届けた回数</c>）。</summary>
    public IReadOnlyList<string> Calls => [.. _calls];

    /// <summary>落ちたか。</summary>
    public bool IsStopped => _stopped.Task.IsCompleted;

    /// <summary>落ちるまで待つ。</summary>
    public Task WaitUntilStoppedAsync() => _stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));

    /// <summary>ここでプロセスが落ちたことにする。</summary>
    public void Stop() => _stopped.TrySetResult();

    /// <summary><see cref="HeldState"/> の Action を終わらせる。</summary>
    public void ReleaseHeldState() => _heldStateReleased.TrySetResult();

    /// <summary>指定の位置なら落とす。</summary>
    /// <param name="point">いま通っている位置。</param>
    /// <param name="state">Action の State 名。</param>
    public void StopIfAt(WorkerStopPoint point, string? state = null)
    {
        if (Point == point && string.Equals(State, state, StringComparison.Ordinal))
            Stop();
    }

    /// <summary>落ちていれば例外にする。</summary>
    public void ThrowIfStopped()
    {
        if (IsStopped)
            throw new IOException("The worker process was stopped by the scenario.");
    }

    /// <summary>Action の呼び出しを数え、決めた位置なら落とす。</summary>
    /// <param name="context">Action の実行コンテキスト。</param>
    /// <param name="ct">キャンセル トークン。</param>
    public async Task OnActionAsync(StateContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        StopIfAt(WorkerStopPoint.BeforeAction, context.StateName);
        ThrowIfStopped();
        _calls.Enqueue($"{context.StateName}#{context.DeliveryCount}");
        if (HoldsActions)
            await _stopped.Task.WaitAsync(ct);
        if (HeldState is not null && string.Equals(HeldState, context.StateName, StringComparison.Ordinal))
            await _heldStateReleased.Task.WaitAsync(ct);

        StopIfAt(WorkerStopPoint.AfterAction, context.StateName);
    }
}

/// <summary><see cref="WorkerStopSwitch"/> に呼び出しを知らせるだけの Action。</summary>
internal sealed class StopSwitchAction(WorkerStopSwitch stop) : IStateExecutor
{
    /// <inheritdoc />
    public async Task<object?> ExecuteAsync(StateContext ctx, object? input, CancellationToken ct)
    {
        await stop.OnActionAsync(ctx, ct);
        return null;
    }
}

/// <summary>落ちた Host のデータベースの操作を失敗させる。</summary>
internal sealed class StoppedDatabaseInterceptor(WorkerStopSwitch stop) : DbCommandInterceptor, IDbConnectionInterceptor, IDbTransactionInterceptor
{
    /// <inheritdoc />
    public ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default) => ThrowIfStopped(result);

    /// <inheritdoc />
    public ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default) => ThrowIfStopped(result);

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default) => ThrowIfStopped(result);

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default) => ThrowIfStopped(result);

    private ValueTask<T> ThrowIfStopped<T>(T result)
    {
        stop.ThrowIfStopped();
        return ValueTask.FromResult(result);
    }
}

/// <summary>サービスの呼び出しの前後で <see cref="WorkerStopSwitch"/> に位置を知らせる代理。</summary>
/// <typeparam name="T">代理するサービスのインターフェース。</typeparam>
public class WorkerStopProxy<T> : DispatchProxy
    where T : class
{
    private T _inner = null!;
    private WorkerStopSwitch _stop = null!;

    /// <summary>代理を作る。</summary>
    /// <param name="inner">本物のサービス。</param>
    /// <param name="stop">位置を知らせる相手。</param>
    /// <returns>代理。</returns>
#pragma warning disable CA1000 // 型引数を呼び出し側で決める生成の入口。
    public static T Wrap(T inner, WorkerStopSwitch stop)
#pragma warning restore CA1000
    {
        var proxy = Create<T, WorkerStopProxy<T>>();
        var self = (WorkerStopProxy<T>)(object)proxy;
        self._inner = inner;
        self._stop = stop;
        return proxy;
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        var isExpansion = targetMethod.Name == nameof(IForkChildExecutionCoordinator.ExpandForkAsync);
        if (isExpansion)
            _stop.StopIfAt(WorkerStopPoint.BeforeForkExpansion);
        if (targetMethod.Name == nameof(IExecutionCheckpointStore.TrySaveStepAsync))
            _stop.StopIfAt(WorkerStopPoint.BeforeFirstSave);

        var result = targetMethod.Invoke(_inner, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
        return isExpansion ? StopAfterExpansionAsync((Task<ForkExpansionResult>)result!) : result;
    }

    private async Task<ForkExpansionResult> StopAfterExpansionAsync(Task<ForkExpansionResult> expansion)
    {
        var expanded = await expansion;
        _stop.StopIfAt(WorkerStopPoint.AfterForkExpansion);
        return expanded;
    }
}
