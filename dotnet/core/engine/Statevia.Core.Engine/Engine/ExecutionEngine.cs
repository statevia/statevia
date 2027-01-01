using Microsoft.Extensions.Logging;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Scheduler;
using System.Collections.Concurrent;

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
        var created = Create(definition, executionId, input, initialState, forkBranch);
        Run(created.ExecutionId);
        return created.ExecutionId;
    }

    /// <inheritdoc />
    public ExecutionRuntimeCheckpoint Create(
        CompiledWorkflowDefinition definition,
        string? executionId = null,
        object? input = null,
        string? initialState = null,
        ForkBranchStart? forkBranch = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (RecordedValueDepth.Exceeds(input))
        {
            throw new ArgumentException(
                $"input is nested too deeply (maximum depth is {RecordedValueDepth.MaxDepth}).",
                nameof(input));
        }

        executionId ??= _executionIdGenerator.NewExecutionId();
        var startState = string.IsNullOrWhiteSpace(initialState)
            ? definition.InitialState
            : initialState.Trim();
        var eventProvider = CreateEventProvider(executionId);
        var instance = _instanceFactory.Create(definition, executionId);
        if (forkBranch is { } branch)
        {
            instance.InitializeForkBranchContext(branch);
        }
        else
        {
            instance.InitializeContext(input);
        }

        // Fork の枝の input は親の Context で評価済み。子の Context で再評価すると値を失う。
        instance.SetPendingStart(new StartRequest(startState, input, InputEvaluated: forkBranch is not null));
        _instances[executionId] = instance;
        _eventProviders[executionId] = eventProvider;
        _executionLog.LogExecutionStarted(executionId, definition.Name, startState);
        return instance.ExportRuntimeCheckpoint();
    }

    /// <inheritdoc />
    public void Run(string executionId, Func<string, ActionDeliveryPolicy>? deliveryPolicy = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        if (!_instances.TryGetValue(executionId, out var instance)
            || !_eventProviders.TryGetValue(executionId, out var eventProvider))
        {
            throw new InvalidOperationException($"Execution '{executionId}' was not found.");
        }

        if (!instance.TryBeginRun(out var pendingStart))
        {
            throw new InvalidOperationException($"Execution '{executionId}' has already been run.");
        }

        var policy = deliveryPolicy ?? (_ => ActionDeliveryPolicy.Redeliver);
        instance.BeginStep();
        _ = RunStepAsync(instance, eventProvider, () => pendingStart switch
        {
            // 受け付け済みで Cancel されたまま始める実行は、何も置かずに取り消しの終端にする。
            not null when instance.IsCancelled => _committer.CommitCancelBeforeStart(instance),
            not null => _committer.CommitStart(instance, pendingStart.StartState, pendingStart.Input, mapInput: !pendingStart.InputEvaluated),
            _ => _committer.CommitRestoreRun(instance, policy),
        });
    }

    /// <inheritdoc />
    public bool HasPendingWait(string executionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        return _instances.TryGetValue(executionId, out var instance) && instance.HasPendingWait;
    }

    /// <inheritdoc />
    public async Task ParkAsync(string executionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        if (!_instances.TryGetValue(executionId, out var instance))
        {
            throw new InvalidOperationException($"Execution '{executionId}' was not found.");
        }

        instance.RequestPark();
        await instance.WaitForIdleAsync(cancellationToken).ConfigureAwait(false);
        instance.MarkParkCompleted();
        _executionLog.LogExecutionParked(executionId, instance.Definition.Name);
    }

    /// <inheritdoc />
    public void Abort(string executionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        if (!_instances.TryGetValue(executionId, out var instance))
        {
            return;
        }

        // 休止・終端の実行は打ち切る Action が無い。Host が手放すたびに打ち切りとして記録しない。
        var interruptsWork = !instance.CanUnload;
        instance.MarkAborted();
        if (interruptsWork)
        {
            _executionLog.LogExecutionAborted(executionId, instance.Definition.Name);
        }
    }

    private static EventProvider CreateEventProvider(string executionId)
    {
        return new EventProvider(executionId);
    }

    /// <inheritdoc />
    public Task WaitForIdleAsync(string executionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        return _instances.TryGetValue(executionId, out var instance)
            ? instance.WaitForIdleAsync(cancellationToken)
            : Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task WaitForSettledAsync(string executionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        return _instances.TryGetValue(executionId, out var instance)
            ? instance.WaitForSettledAsync(cancellationToken)
            : Task.CompletedTask;
    }

    private async Task NotifyForkExpansionAsync(
        Func<ForkExpansionEvent, Task> handler,
        ExecutionInstance instance,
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
        finally
        {
            instance.EndNotification();
        }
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

        StartStep(instance, eventProvider, () =>
        {
            // 待機を確かめてから反映するまでの間に降ろされると、反映は捨てられる。受け付けたことにすると再開が失われるので、例外にする。
            var step = CommitResume(instance, nodeId, eventName);
            return step.Dropped
                ? throw new InvalidOperationException(
                    $"The resume of node '{nodeId}' was not applied because execution '{executionId}' was unloaded or the wait had already ended.")
                : step;
        });
    }

    /// <summary>待機のノードとイベント名を確かめて、待機を完了にするステップを作る。</summary>
    /// <exception cref="InvalidOperationException">ノードが無い、開いている待機でない、または許可されていないイベント名のとき。</exception>
    private StepOutcome CommitResume(ExecutionInstance instance, string nodeId, string eventName)
    {
        var executionId = instance.ExecutionId;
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

        // 大文字と小文字を区別せずに探したので、以後は見つけたノードの ID を使う。
        return _committer.CommitWaitResume(instance, node.NodeId, trimmedEventName);
    }

    /// <inheritdoc />
    public void PublishEvent(string executionId, string eventName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);

        if (!_instances.TryGetValue(executionId, out var instance)
            || !_eventProviders.TryGetValue(executionId, out var eventProvider))
        {
            return;
        }

        StartStep(instance, eventProvider, () => CommitPublish(instance, eventName));
    }

    /// <inheritdoc />
    public ApplyResult PublishEvent(string executionId, string eventName, Guid clientEventId)
    {
        if (!_instances.TryGetValue(executionId, out var instance)
            || !_eventProviders.TryGetValue(executionId, out var eventProvider))
        {
            return ApplyResult.Applied;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        var result = ApplyResult.Applied;
        StartStep(instance, eventProvider, () =>
        {
            // ID の登録と再開の反映を同じ排他の中で行う。分けると、ID だけが入った Checkpoint が保存され、
            // 復元の後の再送が処理済みと扱われてイベントが失われうる。
            using (instance.Sync.Enter())
            {
                if (!instance.TryRegisterPublishClientEventId(clientEventId))
                {
                    result = ApplyResult.AlreadyApplied;
                    return new StepOutcome { Dropped = true };
                }

                try
                {
                    return CommitPublish(instance, eventName);
                }
                catch
                {
                    instance.RemovePublishClientEventId(clientEventId);
                    throw;
                }
            }
        });
        return result;
    }

    /// <summary>ただ 1 つの待機と、そのただ 1 つのイベントに名前が一致することを確かめて、再開のステップを作る。</summary>
    /// <exception cref="InvalidOperationException">待機かイベントが 1 つに決まらない、または名前が一致しないとき。</exception>
    private StepOutcome CommitPublish(ExecutionInstance instance, string eventName)
    {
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

        return CommitResume(instance, waitNode.NodeId, soleAllowedEvent);
    }

    /// <inheritdoc />
    public async Task CancelAsync(string executionId)
    {
        if (_instances.TryGetValue(executionId, out var instance))
        {
            _ = RequestCancel(instance, clientEventId: null);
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

        var result = RequestCancel(instance, clientEventId);
        await Task.CompletedTask.ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Cancel を受け付ける。実行中の Action へは取り消しを伝え、待機のノード（Run の前は発行済みのノードも）は Action が走っていないので、取り消しのステップで閉じる。
    /// </summary>
    /// <returns>受け付けたら <see cref="ApplyResult.Applied"/>。<paramref name="clientEventId"/> が処理済みなら <see cref="ApplyResult.AlreadyApplied"/>。</returns>
    private ApplyResult RequestCancel(ExecutionInstance instance, Guid? clientEventId)
    {
        // 受け付けてから待機を閉じるステップを始めるまでの間も、途中のステップとして数える。
        // 数えないと、終端になったのを見た Host が、閉じる前の断面を最後の断面として記録しうる。
        instance.BeginStep();
        try
        {
            return AcceptCancel(instance, clientEventId);
        }
        finally
        {
            instance.EndStep();
        }
    }

    private ApplyResult AcceptCancel(ExecutionInstance instance, Guid? clientEventId)
    {
        if (!instance.TryAcceptCancel(clientEventId))
        {
            return ApplyResult.AlreadyApplied;
        }

        instance.HaltActiveActions();
        _executionLog.LogExecutionCancelRequested(instance.ExecutionId);
        if (!_eventProviders.TryGetValue(instance.ExecutionId, out var eventProvider))
        {
            return ApplyResult.Applied;
        }

        // Run の前（Restore の後）は呼び出し中の Action が無いので、発行済みのノードも取り消しのステップで閉じる（再発行しない）。
        var openNodes = instance.Graph.GetNodesSnapshot()
            .Where(node => node.CompletedAt is null
                && (!instance.IsRunStarted
                    || string.Equals(node.NodeType, "Wait", StringComparison.OrdinalIgnoreCase)))
            .Select(node => node.NodeId)
            .ToList();
        foreach (var nodeId in openNodes)
        {
            StartStep(instance, eventProvider, () => _committer.CommitNodeCancel(instance, nodeId));
        }

        return ApplyResult.Applied;
    }

    /// <inheritdoc />
    public ExecutionSnapshot? GetSnapshot(string executionId) =>
        _instances.TryGetValue(executionId, out var instance) ? instance.ToSnapshot() : null;

    /// <inheritdoc />
    public string ExportExecutionGraph(string executionId) =>
        _instances.TryGetValue(executionId, out var instance) ? instance.Graph.ExportJson() : "{}";

    /// <inheritdoc />
    public void SetCheckpointSink(ICheckpointSink? sink) => _checkpointSink = sink;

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
    public void Restore(string executionId, CompiledWorkflowDefinition definition, ExecutionRuntimeCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(checkpoint);
        CheckpointFactory.ValidateForRestore(executionId, checkpoint, definition, GraphHasher.Compute(definition), requireClosedSteps: true);

        if (_instances.ContainsKey(executionId))
        {
            throw new InvalidOperationException($"Execution '{executionId}' is already loaded.");
        }

        var eventProvider = CreateEventProvider(executionId);
        var instance = _instanceFactory.Create(definition, executionId);
        instance.ApplyRuntimeCheckpoint(checkpoint);
        _instances[executionId] = instance;
        _eventProviders[executionId] = eventProvider;
    }

    /// <summary>1 つの Action をスレッドプールに積んで呼び、結果をステップとして反映する。</summary>
    /// <remarks>
    /// 呼び出し元のスタックでは Action を呼ばない。同期で完了する Action と保存が続くと、反映から次の呼び出しまでが
    /// 入れ子になり、循環する定義でスタックがあふれてプロセスごと落ちるため。
    /// </remarks>
    private async Task RunDispatchAsync(ExecutionInstance instance, EventProvider eventProvider, PendingDispatch pending)
    {
        try
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (instance.IsUnloaded || instance.IsAborted)
            {
                // 積んでから動くまでの間に手放された。Action は呼ばず、ノードは発行済みのまま残す。
                return;
            }

            var outcome = await _dispatcher.RunAsync(instance, eventProvider, pending).ConfigureAwait(false);
            await CommitOutcomeAsync(instance, eventProvider, outcome).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // 例外種別に依らず捕捉し、実行失敗は FailOutsideStep により観測する
        catch (Exception exception)
        {
            instance.FailOutsideStep();
            instance.HaltActiveActions();
            _executionLog.LogExecutionRunFailed(exception, instance.ExecutionId, instance.Definition.Name);
        }
#pragma warning restore CA1031
        finally
        {
            instance.EndWork();
        }
    }

    /// <summary>Action の結果を 1 ステップとして反映し、保存してから次の Action を呼ぶ。Unload で打ち切られた結果（null）は何もしない。</summary>
    private async Task CommitOutcomeAsync(ExecutionInstance instance, EventProvider eventProvider, ActionOutcome? outcome)
    {
        if (outcome is null)
        {
            return;
        }

        instance.BeginStep();
        try
        {
            await FinishStepAsync(instance, eventProvider, _committer.CommitFact(instance, outcome)).ConfigureAwait(false);
        }
        finally
        {
            instance.EndStep();
        }
    }

    /// <summary>
    /// ステップの結果を、排他の外で、失敗か取り消しなら並行する Action の取り消し → 保存 → Fork 展開の通知 → 次の Action の呼び出しの順に進める。
    /// </summary>
    /// <remarks>保存できなければ、次の Action を呼ばないまま残す（保存できなければ進まない）。Unload 済みなら何もしない。</remarks>
    private async Task FinishStepAsync(ExecutionInstance instance, EventProvider eventProvider, StepOutcome step)
    {
        if (step.Checkpoint is null)
        {
            return;
        }

        if (step.Checkpoint.IsFailed || step.Checkpoint.IsCancelled)
        {
            // 並行する Action へ取り消しを伝える。ステップの中（排他の中）では伝えない。
            instance.HaltActiveActions();
        }

        if (!await AcceptCheckpointAsync(instance, step.Checkpoint).ConfigureAwait(false)
            || instance.IsUnloaded
            || instance.IsAborted)
        {
            return;
        }

        if (step.Checkpoint.Phase is ExecutionPhase.Parked)
        {
            // 発行済みが 0 で待機だけが残った。自発的に休止した（Unload してよい）。
            _executionLog.LogExecutionParked(instance.ExecutionId, instance.Definition.Name);
        }

        var forkHandler = _forkExpansionHandler;
        if (forkHandler is not null)
        {
            foreach (var forkEvent in step.ForkExpansions)
            {
                instance.BeginNotification();
                _ = NotifyForkExpansionAsync(forkHandler, instance, forkEvent);
            }
        }

        foreach (var pending in step.Dispatches)
        {
            // 休止を要求した後は、新しい Action を呼ばない（ステップは記録済みで、ノードは発行済みのまま残る）。
            if (!instance.TryBeginAction())
            {
                return;
            }

            _ = RunDispatchAsync(instance, eventProvider, pending);
        }
    }

    /// <inheritdoc />
    public bool Unload(string executionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        if (!_instances.TryGetValue(executionId, out var instance))
        {
            _eventProviders.TryRemove(executionId, out _);
            return false;
        }

        if (!instance.CanUnload)
        {
            throw new InvalidOperationException(
                $"Execution '{executionId}' is neither parked, aborted nor terminal. Call Abort (or Park) before Unload.");
        }

        Discard(executionId, instance);
        return true;
    }

    /// <inheritdoc />
    public ParkedUnloadResult TryUnloadParked(string executionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        if (!_instances.TryGetValue(executionId, out var instance))
        {
            return ParkedUnloadResult.Unloaded;
        }

        var result = instance.TryMarkParkedUnloaded();
        if (result is ParkedUnloadResult.Unloaded)
        {
            Discard(executionId, instance);
        }

        return result;
    }

    /// <summary>実行を一覧から外して破棄する。</summary>
    private void Discard(string executionId, ExecutionInstance instance)
    {
        // 一覧から外す前に知らせる。外した後だと、同じ実行が載せ直されてから、前の保存のやり直しが動きうる。
        instance.SignalDiscarded();
        _instances.TryRemove(new KeyValuePair<string, ExecutionInstance>(executionId, instance));
        _eventProviders.TryRemove(executionId, out _);

        instance.Dispose();
    }

    /// <summary>
    /// 呼び出し元のスレッドでステップを反映し、続き（保存・通知・次の Action の呼び出し）は待たずに進める。Action の外から始まるステップ（再開・Cancel・合流）に使う。
    /// </summary>
    /// <remarks>
    /// 反映から次の Action の呼び出しまでを、進行中の処理として数える（<see cref="ParkAsync"/> が保存の途中で完了しないため）。
    /// 反映の例外（受け付けられない再開など）は、呼び出し元へそのまま返す。
    /// </remarks>
    private void StartStep(ExecutionInstance instance, EventProvider eventProvider, Func<StepOutcome> commit)
    {
        instance.BeginStep();
        StepOutcome step;
        try
        {
            step = commit();
        }
        catch
        {
            instance.EndStep();
            throw;
        }

        _ = RunStepAsync(instance, eventProvider, () => step);
    }

    /// <summary>ステップを作り（同期）、保存してから次の Action を呼ぶ。例外は、実行を Failed にして観測する。</summary>
    /// <remarks>呼び出し元が先に <see cref="ExecutionInstance.BeginStep"/> で数え、ここで数を戻す。</remarks>
    private async Task RunStepAsync(ExecutionInstance instance, EventProvider eventProvider, Func<StepOutcome> commit)
    {
        try
        {
            await FinishStepAsync(instance, eventProvider, commit()).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // 例外種別に依らず捕捉し、実行失敗は FailOutsideStep により観測する
        catch (Exception exception)
        {
            instance.FailOutsideStep();
            instance.HaltActiveActions();
            _executionLog.LogExecutionRunFailed(exception, instance.ExecutionId, instance.Definition.Name);
        }
#pragma warning restore CA1031
        finally
        {
            instance.EndStep();
        }
    }

    /// <summary>
    /// ステップの Checkpoint を渡し先へ渡す。渡せなければ false を返し、呼び出し元は次の Action を呼ばない。
    /// </summary>
    /// <remarks>
    /// <see cref="ICheckpointSink"/> を設定していなければ、待たずに進む。
    /// </remarks>
    private async Task<bool> AcceptCheckpointAsync(ExecutionInstance instance, ExecutionRuntimeCheckpoint checkpoint)
    {
        var sink = _checkpointSink;
        if (sink is null)
        {
            return true;
        }

        try
        {
            await sink.AcceptAsync(checkpoint, instance.DiscardedToken).ConfigureAwait(false);
            return true;
        }
#pragma warning disable CA1031 // 保存できなかったステップは次を呼ばずに残し、失敗はログに残す
        catch (Exception exception)
        {
            _executionLog.LogWarningCheckpointSinkFailed(exception, instance.ExecutionId);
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

        StartStep(instance, eventProvider, () => _committer.CommitPhysicalJoin(instance, joinStateName, branchOutputs, contextMerges));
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
