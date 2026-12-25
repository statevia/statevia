using Microsoft.Extensions.Logging;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.ExecutionGraphs;
using Statevia.Core.Engine.FSM;
using Statevia.Core.Engine.Scheduler;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace Statevia.Core.Engine.Engine;

/// <summary>
/// <see cref="IExecutionEngine"/> の実装。定義駆動型実行エンジンの中核クラスです。
/// コンパイル済みワークフロー定義に基づき、事実駆動型 FSM、Fork/Join、Wait/Resume、協調的キャンセルをサポートします。
/// </summary>
/// <remarks>
/// <para>
/// ホストが <see cref="IExecutionEngine"/> を Singleton として登録する場合、コンストラクタに渡した
/// <see cref="IScheduler"/> はプロセス内の実行インスタンスで共有される（グローバル並列制御の単一窓口）。
/// </para>
/// <para>
/// 例外を広く捕捉する <c>#pragma warning disable CA1031</c> 付きの try/catch は、複数実行インスタンスへのイベントブロードキャストで
/// 失敗を集約するため、状態実行失敗をグラフへ記録するため、およびログ実装の失敗を遷移へ伝播させないためである。
/// </para>
/// </remarks>
public sealed partial class ExecutionEngine : IExecutionEngine, IDisposable
{
    private readonly IScheduler _scheduler;
    private readonly IExecutionInstanceFactory _instanceFactory;
    private readonly IExecutionIdGenerator _executionIdGenerator;
    private readonly ExecutionEngineLogger _executionLog;
    private readonly string _workerId;
    private readonly ConcurrentDictionary<string, ExecutionInstance> _instances = new();
    private readonly ConcurrentDictionary<string, EventProvider> _eventProviders = new();
    private Func<string, Task>? _nodeCompletedHandler;
    private Func<string, string, Task>? _suspendHandler;
    private Func<ForkExpansionEvent, Task>? _forkExpansionHandler;
    private ICheckpointSink? _checkpointSink;
    private readonly StepCommitter _committer;
    private readonly ActionDispatcher _dispatcher;

    /// <summary>
    /// 依存を注入してエンジンを構築する。
    /// </summary>
    /// <param name="scheduler">状態実行のスケジューリング（並列度は実装側で解釈）。</param>
    /// <param name="instanceFactory">実行インスタンスの組み立て。</param>
    /// <param name="executionIdGenerator"><see cref="IExecutionEngine.Start"/> で ID 未指定のときに使う生成器。</param>
    /// <param name="loggerFactory">実行ログ用 <see cref="ExecutionEngineLogger"/> の生成に使うファクトリ。</param>
    public ExecutionEngine(
        IScheduler scheduler,
        IExecutionInstanceFactory instanceFactory,
        IExecutionIdGenerator executionIdGenerator,
        ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(instanceFactory);
        ArgumentNullException.ThrowIfNull(executionIdGenerator);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        _scheduler = scheduler;
        _instanceFactory = instanceFactory;
        _executionIdGenerator = executionIdGenerator;
        _executionLog = new ExecutionEngineLogger(loggerFactory.CreateLogger<ExecutionEngineLogger>());
        _workerId = Guid.NewGuid().ToString("D");
        _committer = new StepCommitter(_executionLog, _workerId, () => _forkExpansionHandler is not null);
        _dispatcher = new ActionDispatcher(_scheduler, _executionLog);
    }

    /// <inheritdoc />
    public string Start(
        CompiledWorkflowDefinition definition,
        string? executionId = null,
        object? input = null,
        string? initialState = null,
        ForkBranchStart? forkBranch = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        executionId ??= _executionIdGenerator.NewExecutionId();
        var startState = string.IsNullOrWhiteSpace(initialState)
            ? definition.InitialState
            : initialState.Trim();
        var eventProvider = CreateEventProvider(executionId);
        var instance = _instanceFactory.Create(definition, executionId);
        _instances[executionId] = instance;
        _eventProviders[executionId] = eventProvider;
        _executionLog.LogExecutionStarted(executionId, definition.Name, startState);
        _ = RunExecutionAsync(instance, eventProvider, input, startState, forkBranch);
        return executionId;
    }

    private EventProvider CreateEventProvider(string executionId)
    {
        var eventProvider = new EventProvider(executionId);
        eventProvider.OnNodeWaitRegistered = nodeId => NotifySuspend(executionId, nodeId);
        return eventProvider;
    }

    private void NotifySuspend(string executionId, string nodeId)
    {
        var handler = _suspendHandler;
        if (handler is null)
        {
            return;
        }

        _ = NotifySuspendAsync(handler, executionId, nodeId);
    }

    private async Task NotifySuspendAsync(
        Func<string, string, Task> handler,
        string executionId,
        string nodeId)
    {
        try
        {
            await handler(executionId, nodeId).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // suspend 通知失敗は実行継続を妨げない
        catch (Exception ex)
        {
            _executionLog.LogExecutionRunFailed(ex, executionId, "suspend-handler");
        }
#pragma warning restore CA1031
    }

    private async Task NotifyForkExpansionAsync(
        Func<ForkExpansionEvent, Task> handler,
        ForkExpansionEvent evt)
    {
        try
        {
            await handler(evt).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Fork 展開通知失敗は呼び出し元の再試行／親 Failed に委ね、Engine ループは止めない
        catch (Exception ex)
        {
            _executionLog.LogForkExpansionHandlerFailed(ex, evt.ExecutionId);
        }
#pragma warning restore CA1031
    }

    /// <inheritdoc />
    public void ResumeWaitNode(string executionId, string nodeId, string eventName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);

        if (!_eventProviders.TryGetValue(executionId, out var eventProvider)
            || !_instances.TryGetValue(executionId, out var instance))
        {
            throw new InvalidOperationException($"Execution '{executionId}' was not found.");
        }

        var node = instance.Graph.GetNodesSnapshot()
            .FirstOrDefault(n => string.Equals(n.NodeId, nodeId, StringComparison.OrdinalIgnoreCase));
        if (node is null)
        {
            throw new InvalidOperationException($"Node '{nodeId}' was not found in execution '{executionId}'.");
        }

        if (!string.Equals(node.NodeType, "Wait", StringComparison.OrdinalIgnoreCase)
            || node.CompletedAt is not null)
        {
            throw new InvalidOperationException(
                $"Node '{nodeId}' is not an active Wait node in execution '{executionId}'.");
        }

        // EventProvider.Resume と route table キー（Load 時 Trim）に合わせて正規化する。
        var trimmedEventName = eventName.Trim();
        if (!instance.Definition.WaitEventRouteTable.TryGetValue(node.NodeName, out var routes)
            || !routes.ContainsKey(trimmedEventName))
        {
            throw new InvalidOperationException(
                $"Event '{trimmedEventName}' is not allowed for Wait state '{node.NodeName}'.");
        }

        eventProvider.Resume(nodeId, trimmedEventName);
    }

    /// <inheritdoc />
    public void PublishEvent(string executionId, string eventName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);

        if (!_instances.TryGetValue(executionId, out var instance))
        {
            return;
        }

        var activeWaits = instance.Graph.GetNodesSnapshot()
            .Where(n => string.Equals(n.NodeType, "Wait", StringComparison.OrdinalIgnoreCase)
                && n.CompletedAt is null)
            .ToList();
        if (activeWaits.Count != 1)
        {
            throw new InvalidOperationException(
                $"PublishEvent requires exactly one active Wait node (found {activeWaits.Count}).");
        }

        var waitNode = activeWaits[0];
        if (!instance.Definition.WaitEventRouteTable.TryGetValue(waitNode.NodeName, out var routes)
            || routes.Count != 1)
        {
            throw new InvalidOperationException(
                $"PublishEvent requires the active Wait state '{waitNode.NodeName}' to have exactly one event.");
        }

        // シムは「唯一の許可イベント」と呼び出し eventName が一致するときだけ委譲する。
        var soleAllowedEvent = routes.Keys.First();
        var trimmedEventName = eventName.Trim();
        if (!string.Equals(soleAllowedEvent, trimmedEventName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"PublishEvent event '{trimmedEventName}' does not match the sole allowed event '{soleAllowedEvent}' for Wait state '{waitNode.NodeName}'.");
        }

        ResumeWaitNode(executionId, waitNode.NodeId, soleAllowedEvent);
    }

    /// <inheritdoc />
    public ApplyResult PublishEvent(string executionId, string eventName, Guid clientEventId)
    {
        if (!_instances.TryGetValue(executionId, out var instance))
        {
            return ApplyResult.Applied;
        }

        if (!instance.TryRegisterPublishClientEventId(clientEventId))
        {
            return ApplyResult.AlreadyApplied;
        }

        try
        {
            PublishEvent(executionId, eventName);
            return ApplyResult.Applied;
        }
        catch
        {
            instance.RemovePublishClientEventId(clientEventId);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task CancelAsync(string executionId)
    {
        if (_instances.TryGetValue(executionId, out var instance))
        {
            instance.MarkCancelled();
            _executionLog.LogExecutionCancelRequested(executionId);
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ApplyResult> CancelAsync(string executionId, Guid clientEventId)
    {
        if (!_instances.TryGetValue(executionId, out var instance))
        {
            await Task.CompletedTask.ConfigureAwait(false);
            return ApplyResult.Applied;
        }

        if (!instance.TryRegisterCancelClientEventId(clientEventId))
        {
            await Task.CompletedTask.ConfigureAwait(false);
            return ApplyResult.AlreadyApplied;
        }

        instance.MarkCancelled();
        _executionLog.LogExecutionCancelRequested(executionId);
        await Task.CompletedTask.ConfigureAwait(false);
        return ApplyResult.Applied;
    }

    /// <inheritdoc />
    public ExecutionSnapshot? GetSnapshot(string executionId) =>
        _instances.TryGetValue(executionId, out var instance) ? instance.ToSnapshot() : null;

    /// <inheritdoc />
    public string ExportExecutionGraph(string executionId) =>
        _instances.TryGetValue(executionId, out var instance) ? instance.Graph.ExportJson() : "{}";

    /// <inheritdoc />
    public void SetNodeCompletedHandler(Func<string, Task>? handler)
    {
        _nodeCompletedHandler = handler;
    }

    /// <summary>
    /// ステップごとの Checkpoint の渡し先を設定する。null なら、保存を待たずに進む（移行の間は、ノード完了通知ハンドラがあればそれを呼ぶ）。
    /// </summary>
    /// <param name="sink">渡し先。</param>
    public void SetCheckpointSink(ICheckpointSink? sink) => _checkpointSink = sink;

    /// <inheritdoc />
    public void SetSuspendHandler(Func<string, string, Task>? handler)
    {
        _suspendHandler = handler;
    }

    /// <inheritdoc />
    public void SetForkExpansionHandler(Func<ForkExpansionEvent, Task>? handler)
    {
        _forkExpansionHandler = handler;
    }

    /// <inheritdoc />
    public ExecutionRuntimeCheckpoint? ExportCheckpoint(string executionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        return _instances.TryGetValue(executionId, out var instance)
            ? instance.ExportRuntimeCheckpoint()
            : null;
    }

    /// <inheritdoc />
    public void ImportCheckpoint(CompiledWorkflowDefinition definition, ExecutionRuntimeCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(checkpoint);
        // ステップを導入するまでは、遷移の前の断面（完了したノードに出辺が無い）も書き出すので、閉じたステップは要求しない。
        CheckpointFactory.ValidateForRestore(checkpoint, definition, GraphHasher.Compute(definition), requireClosedSteps: false);

        var executionId = checkpoint.ExecutionId;
        if (_instances.ContainsKey(executionId))
        {
            throw new InvalidOperationException($"Execution '{executionId}' is already loaded.");
        }

        var eventProvider = CreateEventProvider(executionId);
        var instance = _instanceFactory.Create(definition, executionId);
        instance.ApplyRuntimeCheckpoint(checkpoint);
        _instances[executionId] = instance;
        _eventProviders[executionId] = eventProvider;

        if (checkpoint.IsTerminal)
        {
            return;
        }

        foreach (var wait in checkpoint.PendingWaits)
        {
            _ = ContinueRestoredWaitAsync(instance, eventProvider, wait);
        }

        // ステップの境目の Checkpoint なので、遷移は評価し直さない。発行済みのノードだけを再発行する（配送回数 +1）。
        RedispatchDispatchedNodes(instance, eventProvider);
    }

    /// <summary>復元した待機のノードで、イベントを待ち直し、結果をステップとして反映する。</summary>
    private async Task ContinueRestoredWaitAsync(
        ExecutionInstance instance,
        EventProvider eventProvider,
        CheckpointPendingWait wait)
    {
        instance.AddActiveState(wait.NodeName);
        try
        {
            var outcome = await _dispatcher
                .RunRestoredWaitAsync(instance, eventProvider, wait, instance.GetNodeScope(wait.NodeId))
                .ConfigureAwait(false);
            await CommitOutcomeAsync(instance, eventProvider, outcome).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // 例外種別に依らず捕捉し、実行失敗は MarkFailed により観測する
        catch (Exception exception)
        {
            instance.MarkFailed();
            _executionLog.LogExecutionRunFailed(exception, instance.ExecutionId, instance.Definition.Name);
        }
#pragma warning restore CA1031
    }

    /// <summary>復元した、発行済みで Fact の無いノードの Action を、もう一度呼ぶ（Action は 2 回以上届くことがある）。</summary>
    private void RedispatchDispatchedNodes(ExecutionInstance instance, EventProvider eventProvider)
    {
        var dispatches = instance.Graph.GetNodesSnapshot()
            .Where(node => node.CompletedAt is null
                && !string.Equals(node.NodeType, "Wait", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var node in dispatches)
        {
            var executor = instance.Definition.StateExecutorFactory.GetExecutor(node.NodeName);
            if (executor is null)
            {
                instance.MarkFailed();
                instance.HaltActiveActions();
                _executionLog.LogExecutorNotFound(instance.ExecutionId, instance.Definition.Name, node.NodeName);
                return;
            }

            instance.AddActiveState(node.NodeName);
            var dispatch = new ActionDispatch(
                instance.ExecutionId,
                node.NodeId,
                node.NodeName,
                node.Attempt,
                node.Input,
                ActionIdempotencyKey.Create(instance.ExecutionId, node.NodeName, node.Attempt),
                instance.Graph.IncrementDeliveryCount(node.NodeId));
            _ = RunDispatchAsync(instance, eventProvider, new PendingDispatch(dispatch, executor, instance.GetNodeScope(node.NodeId)));
        }
    }

    /// <summary>1 つの Action を呼び、結果をステップとして反映する。</summary>
    private async Task RunDispatchAsync(ExecutionInstance instance, EventProvider eventProvider, PendingDispatch pending)
    {
        try
        {
            var outcome = await _dispatcher.RunAsync(instance, eventProvider, pending).ConfigureAwait(false);
            await CommitOutcomeAsync(instance, eventProvider, outcome).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // 例外種別に依らず捕捉し、実行失敗は MarkFailed により観測する
        catch (Exception exception)
        {
            instance.MarkFailed();
            instance.HaltActiveActions();
            _executionLog.LogExecutionRunFailed(exception, instance.ExecutionId, instance.Definition.Name);
        }
#pragma warning restore CA1031
    }

    /// <summary>Action の結果を 1 ステップとして反映し、保存してから次の Action を呼ぶ。Unload で打ち切られた結果（null）は何もしない。</summary>
    private async Task CommitOutcomeAsync(ExecutionInstance instance, EventProvider eventProvider, ActionOutcome? outcome)
    {
        if (outcome is null)
        {
            return;
        }

        await FinishStepAsync(instance, eventProvider, _committer.CommitFact(instance, eventProvider, outcome)).ConfigureAwait(false);
    }

    /// <summary>
    /// ステップの結果を、排他の外で、保存 → Fork 展開の通知 → 次の Action の呼び出しの順に進める。
    /// </summary>
    /// <remarks>保存できなければ、次の Action を呼ばないまま残す（保存できなければ進まない）。Unload 済みなら何もしない。</remarks>
    private async Task FinishStepAsync(ExecutionInstance instance, EventProvider eventProvider, StepOutcome step)
    {
        if (step.Checkpoint is null)
        {
            return;
        }

        if (!await AcceptCheckpointAsync(instance.ExecutionId, step.Checkpoint).ConfigureAwait(false) || instance.IsUnloaded)
        {
            return;
        }

        var forkHandler = _forkExpansionHandler;
        if (forkHandler is not null)
        {
            foreach (var forkEvent in step.ForkExpansions)
            {
                _ = NotifyForkExpansionAsync(forkHandler, forkEvent);
            }
        }

        foreach (var pending in step.Dispatches)
        {
            _ = RunDispatchAsync(instance, eventProvider, pending);
        }
    }

    /// <inheritdoc />
    public bool Unload(string executionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        if (!_instances.TryRemove(executionId, out var instance))
        {
            _eventProviders.TryRemove(executionId, out _);
            return false;
        }

        // Dispose が ActionCancellationToken をキャンセルするより先に Unload 例外で waiter を閉じる。
        // 逆順だと RegisterWaitCancellation が TaskCanceledException を先に立て、
        // Wait が Fact=Cancelled で実行終端になる。
        if (_eventProviders.TryRemove(executionId, out var eventProvider))
        {
            eventProvider.OnNodeWaitRegistered = null;
            eventProvider.AbortForUnload();
        }

        instance.Dispose();

        return true;
    }

    private async Task RunExecutionAsync(
        ExecutionInstance instance,
        EventProvider eventProvider,
        object? input,
        string startState,
        ForkBranchStart? forkBranch)
    {
        if (forkBranch is { } branch)
            instance.InitializeForkBranchContext(branch);
        else
            instance.InitializeContext(input);
        // Fork の枝の input は親の Context で評価済み。子の Context で再評価すると値を失う。
        try
        {
            await FinishStepAsync(instance, eventProvider, _committer.CommitStart(instance, startState, input, mapInput: forkBranch is null)).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // 例外種別に依らず捕捉し、実行失敗は MarkFailed により観測する
        catch (Exception ex)
        {
            instance.MarkFailed();
            _executionLog.LogExecutionRunFailed(ex, instance.ExecutionId, instance.Definition.Name);
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// ステップの Checkpoint を渡し先へ渡す。渡せなければ false を返し、呼び出し元は次の Action を呼ばない。
    /// </summary>
    /// <remarks>
    /// <see cref="ICheckpointSink"/> を設定していればそれへ渡す。設定していなければ、移行の間だけ、ノード完了通知ハンドラ
    /// （Host が <see cref="ExportCheckpoint"/> で取り出して保存する）を呼ぶ。どちらも無ければ、待たずに進む。
    /// </remarks>
    private async Task<bool> AcceptCheckpointAsync(string executionId, ExecutionRuntimeCheckpoint checkpoint)
    {
        var sink = _checkpointSink;
        var handler = _nodeCompletedHandler;
        if (sink is null && handler is null)
        {
            return true;
        }

        try
        {
            if (sink is not null)
            {
                await sink.AcceptAsync(checkpoint, CancellationToken.None).ConfigureAwait(false);
            }
            else if (handler is not null)
            {
                await handler(executionId).ConfigureAwait(false);
            }

            return true;
        }
#pragma warning disable CA1031 // 保存できなかったステップは次を呼ばずに残し、失敗はログに残す
        catch (Exception exception)
        {
            _executionLog.LogWarningNodeCompletedHandlerFailed(exception, executionId);
            return false;
        }
#pragma warning restore CA1031
    }



    /// <inheritdoc />
    public void CompletePhysicalJoin(
        string executionId,
        string joinStateName,
        IReadOnlyDictionary<string, object?> branchOutputs,
        IReadOnlyList<PhysicalJoinContextFragment>? contextMerges = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(joinStateName);
        ArgumentNullException.ThrowIfNull(branchOutputs);

        if (!_instances.TryGetValue(executionId, out var instance)
            || !_eventProviders.TryGetValue(executionId, out var eventProvider))
        {
            throw new InvalidOperationException($"Execution '{executionId}' is not loaded.");
        }

        if (!instance.Definition.JoinTable.ContainsKey(joinStateName))
        {
            throw new InvalidOperationException(
                $"Join state '{joinStateName}' is not defined for execution '{executionId}'.");
        }

        _ = FinishStepAsync(instance, eventProvider, _committer.CommitPhysicalJoin(instance, joinStateName, branchOutputs, contextMerges));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var instance in _instances.Values)
        {
            instance.Dispose();
        }

        _instances.Clear();
        (_scheduler as IDisposable)?.Dispose();
    }

}
