using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.ExecutionGraphs;
using Statevia.Core.Engine.FSM;

namespace Statevia.Core.Engine.Engine;

/// <summary>これから呼ぶ Action 1 回分。ステップが決めた <see cref="ActionDispatch"/> と、呼ぶ実行器・属する枝の範囲を持つ。</summary>
/// <param name="Dispatch">発行の情報。</param>
/// <param name="Executor">呼ぶ実行器。</param>
/// <param name="Scope">状態が属する枝の範囲（Engine 単体の Fork の中だけ。外は null）。</param>
internal sealed record PendingDispatch(ActionDispatch Dispatch, IStateExecutor Executor, InProcessBranchScope? Scope);

/// <summary>Action が返した結果（Fact）。ステップの入力になる。</summary>
/// <param name="NodeId">ノード ID。</param>
/// <param name="StateName">State 名。</param>
/// <param name="Fact">事実（<see cref="FSM.Fact"/>）。</param>
/// <param name="Output">Action の出力（Completed 以外は null）。</param>
/// <param name="Failure">Failed のときの失敗理由。</param>
/// <param name="ElapsedMilliseconds">Action の実行時間（ミリ秒）。</param>
/// <param name="Scope">状態が属する枝の範囲。</param>
internal sealed record ActionOutcome(
    string NodeId,
    string StateName,
    string Fact,
    object? Output,
    NodeFailure? Failure,
    long ElapsedMilliseconds,
    InProcessBranchScope? Scope);

/// <summary>input が深すぎて実行しなかった State か Join。同じステップの中で、Failed の遷移へ進める。</summary>
/// <param name="StateName">State 名。</param>
/// <param name="NodeId">失敗で閉じたノードの ID。</param>
/// <param name="Scope">属する枝の範囲（Engine 単体の Fork の中だけ。外は null）。</param>
internal sealed record TooDeepFailure(string StateName, string NodeId, InProcessBranchScope? Scope);

/// <summary>1 ステップの結果。排他の外で、保存・通知・Action の呼び出しに使う。</summary>
internal sealed class StepOutcome
{
    /// <summary>まだ遷移へ進めていない、深すぎる input の失敗。ステップの反映の中で空になる。</summary>
    public Queue<TooDeepFailure> TooDeepFailures { get; } = new();

    /// <summary>ステップの境目の Checkpoint。Fact を捨てたステップは null。</summary>
    public ExecutionRuntimeCheckpoint? Checkpoint { get; set; }

    /// <summary>保存したあとで呼ぶ Action。</summary>
    public List<PendingDispatch> Dispatches { get; } = [];

    /// <summary>保存したあとで Host へ渡す Fork 展開の通知。</summary>
    public List<ForkExpansionEvent> ForkExpansions { get; } = [];

    /// <summary>このステップで待機（Waiting）にしたノードの ID。保存したあとで Host へ休止の候補として知らせる。</summary>
    public List<string> Waits { get; } = [];

    /// <summary>入口で Fact を捨てた（ノードが無い、または完了済み）。</summary>
    public bool Dropped { get; set; }

    /// <summary>排他の外で行うこと（Action の呼び出しと Host への通知）を、すべて取りやめる。</summary>
    /// <remarks>実行を終端にしたステップで使う。終端の後に、閉じたノードの Action を呼んだり、待機や Fork 展開を知らせたりしない。</remarks>
    public void ClearFollowUps()
    {
        Dispatches.Clear();
        ForkExpansions.Clear();
        Waits.Clear();
    }
}

/// <summary>
/// 1 ステップを反映する。Fact と出力の記録、遷移、次の入力の評価、次のノードの作成、Join の到着と成立、連番の加算、Checkpoint の作成を、
/// 実行の排他の中で同期のコードだけで行う。
/// </summary>
/// <remarks>
/// <para>排他の中では Action の呼び出し・取り消し・保存・通知をしない（取り消しは、待っている継続を同じスレッドで動かしうる）。それらは、結果（<see cref="StepOutcome"/>）を受け取った呼び出し元が、排他の外で行う。</para>
/// <para>Checkpoint は、必ずステップの境目（遷移まで反映したあと）で作る。ステップの途中の状態を取り出す経路は無い。</para>
/// <para>遷移・入力の評価が例外になったときは、そのステップで実行を Failed にする。</para>
/// </remarks>
/// <param name="log">実行ログ。</param>
/// <param name="workerId">グラフのノードに残す Worker の ID。</param>
/// <param name="isHostedFork">Fork 展開ハンドラが登録されているか（登録されていれば、分岐を同一インスタンスで走らせない）。</param>
internal sealed class StepCommitter(ExecutionEngine.ExecutionEngineLogger log, string workerId, Func<bool> isHostedFork)
{
    private readonly ExecutionEngine.ExecutionEngineLogger _log = log;

    /// <summary>開始のステップ。先頭の State を発行済み（Wait なら待機）にする。</summary>
    /// <param name="instance">実行インスタンス。</param>
    /// <param name="startState">先頭の State 名。</param>
    /// <param name="input">実行の開始 input（または Fork の枝の input）。</param>
    /// <param name="mapInput">先頭の State の <c>input</c> 写像を評価するか。Fork の枝の input は親の Context で評価済みなので false。</param>
    /// <returns>ステップの結果。</returns>
    public StepOutcome CommitStart(ExecutionInstance instance, string startState, object? input, bool mapInput) =>
        Commit(instance, step =>
        {
            var initialInput = mapInput ? ApplyStateInput(instance, startState, input, scope: null) : input;
            PlaceState(instance, step, startState, null, null, initialInput, null);
        });

    /// <summary>Action の結果（Fact）を受けたステップ。</summary>
    /// <remarks>ノードが無い、または完了済みの Fact（同じ論理的な呼び出しの 2 回目、終端で閉じたあとに届いた Fact）は捨てる。</remarks>
    /// <param name="instance">実行インスタンス。</param>
    /// <param name="outcome">Action の結果。</param>
    /// <returns>ステップの結果。</returns>
    public StepOutcome CommitFact(ExecutionInstance instance, ActionOutcome outcome) =>
        Commit(instance, step => ApplyFact(instance, step, outcome));

    /// <summary>待機のノードがイベントを受けたステップ（待機 → 完了）。</summary>
    /// <remarks>
    /// <para>再開で受けたイベント名は、完了のノードの出力（<c>{ "event": イベント名 }</c>）に入り、Checkpoint に残る。遷移先はこの出力から route table を引いて決める。</para>
    /// <para>ノードが無い、または完了済みなら捨てる（同じ待機の 2 回目の再開）。</para>
    /// </remarks>
    /// <param name="instance">実行インスタンス。</param>
    /// <param name="nodeId">待機のノード ID。</param>
    /// <param name="eventName">受け付けたイベント名（前後の空白は除いたもの）。</param>
    /// <returns>ステップの結果。</returns>
    public StepOutcome CommitWaitResume(ExecutionInstance instance, string nodeId, string eventName) =>
        Commit(instance, step => ApplyOpenNodeFact(
            instance,
            step,
            nodeId,
            Fact.Completed,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["event"] = eventName }));

    /// <summary>
    /// 開いているノードを、Cancel で取り消すステップ（待機または発行済み → Cancelled）。
    /// 待機は Action を呼ばないので、取り消しの Fact を Engine が出す。Restore の後、Run の前の Cancel は、発行済みのノードもここで閉じる（再発行しない）。
    /// </summary>
    /// <param name="instance">実行インスタンス。</param>
    /// <param name="nodeId">開いているノードの ID。</param>
    /// <returns>ステップの結果。</returns>
    public StepOutcome CommitNodeCancel(ExecutionInstance instance, string nodeId) =>
        Commit(instance, step => ApplyOpenNodeFact(instance, step, nodeId, Fact.Cancelled, output: null));

    private void ApplyOpenNodeFact(ExecutionInstance instance, StepOutcome step, string nodeId, string fact, object? output)
    {
        var node = instance.Graph.GetNodesSnapshot()
            .FirstOrDefault(candidate => candidate.NodeId == nodeId && candidate.CompletedAt is null);
        if (node is null)
        {
            step.Dropped = true;
            return;
        }

        ApplyFact(instance, step, new ActionOutcome(nodeId, node.NodeName, fact, output, null, 0, instance.GetNodeScope(nodeId)));
    }

    private void ApplyFact(ExecutionInstance instance, StepOutcome step, ActionOutcome outcome)
    {
        if (!instance.Graph.IsOpen(outcome.NodeId))
        {
            step.Dropped = true;
            return;
        }

        if (string.Equals(outcome.Fact, Fact.Completed, StringComparison.Ordinal))
        {
            try
            {
                instance.SetOutput(outcome.StateName, outcome.Output, outcome.Scope, outcome.NodeId);
            }
            catch (StateExecutionFailedException exception)
            {
                // 深すぎて記録に残せない output。Action は動いた後なので、その状態の失敗として on.Failed を辿る。
                _log.LogStateExecuteFailed(exception, instance.ExecutionId, outcome.StateName, outcome.NodeId, exception.Failure.Code);
                outcome = outcome with { Fact = Fact.Failed, Output = null, Failure = exception.Failure };
            }
        }

        instance.Graph.CompleteNode(outcome.NodeId, outcome.Fact, outcome.Output, outcome.Failure);
        instance.RemoveActiveState(outcome.StateName);
        _log.LogStateCompleted(instance.ExecutionId, outcome.StateName, outcome.NodeId, outcome.Fact, outcome.ElapsedMilliseconds);
        ProcessFact(instance, step, outcome.StateName, outcome.Fact, outcome.Output, outcome.NodeId, outcome.Scope);
    }

    /// <summary>Host が集めた枝の結果を受けて、物理 Join を成立させるステップ。</summary>
    /// <param name="instance">実行インスタンス。</param>
    /// <param name="joinStateName">Join の State 名。</param>
    /// <param name="branchOutputs">枝の先頭の State 名 → 枝の出力。</param>
    /// <param name="contextMerges">外側の Context へ取り込む枝の書き込み。</param>
    /// <returns>ステップの結果。</returns>
    public StepOutcome CommitPhysicalJoin(
        ExecutionInstance instance,
        string joinStateName,
        IReadOnlyDictionary<string, object?> branchOutputs,
        IReadOnlyList<PhysicalJoinContextFragment>? contextMerges) =>
        Commit(instance, step =>
        {
            instance.CompleteHostedFork();
            foreach (var fragment in contextMerges ?? [])
            {
                instance.Context.ApplyJoinFragment(fragment);
            }

            // 循環再入場: 前回訪問の startedJoins / 観測事実を捨ててから物理 Join を再実行する。
            instance.JoinTracker.ResetForPhysicalJoinReentry(joinStateName);
            foreach (var (branchState, branchOutput) in branchOutputs)
            {
                instance.JoinTracker.RecordFact(branchState, Fact.Completed, branchOutput);
            }

            RunJoinState(instance, step, joinStateName, fromNodeId: null, edgeType: null, scope: null);
        });

    /// <summary>
    /// Restore の後の Run のステップ。発行済みで Fact の無いノードを再発行する（配送回数を 1 増やし、その Checkpoint を保存してから呼ぶ）。
    /// </summary>
    /// <remarks>
    /// <para>配送ポリシーが <see cref="ActionDeliveryPolicy.NoRedeliver"/> のノードは呼ばずに <c>Failed</c>（<see cref="CheckpointFailureCodes.ActionOutcomeUnknown"/>）にし、
    /// 実行を <c>Failed</c> で終える。遷移は評価しない（<c>on.Failed</c> も辿らない）。成功にも黙った再実行にもしない。</para>
    /// <para>合流していない Hosted の Fork があれば、展開をもう一度通知する（<see cref="ExecutionRuntimeCheckpoint.PendingForks"/>）。</para>
    /// <para>再発行するノードも通知する Fork も無ければ、ステップを作らない（待機だけが残る実行など）。遷移と入力は評価し直さない。</para>
    /// </remarks>
    /// <param name="instance">実行インスタンス。</param>
    /// <param name="deliveryPolicy">State 名から配送ポリシーを返す関数。</param>
    /// <returns>ステップの結果。</returns>
    public StepOutcome CommitRestoreRun(ExecutionInstance instance, Func<string, ActionDeliveryPolicy> deliveryPolicy) =>
        Commit(instance, step =>
        {
            var dispatched = instance.Graph.GetNodesSnapshot()
                .Where(node => node.CompletedAt is null
                    && !string.Equals(node.NodeType, "Wait", StringComparison.OrdinalIgnoreCase))
                .ToList();
            step.ForkExpansions.AddRange(instance.RecreatePendingForkExpansions());
            if ((dispatched.Count == 0 && step.ForkExpansions.Count == 0) || instance.IsCompleted || instance.IsCancelled || instance.IsFailed)
            {
                step.Dropped = true;
                return;
            }

            var unknown = dispatched.Where(node => deliveryPolicy(node.NodeName) is ActionDeliveryPolicy.NoRedeliver).ToList();
            if (unknown.Count > 0)
            {
                foreach (var node in unknown)
                {
                    instance.Graph.CompleteNode(
                        node.NodeId,
                        Fact.Failed,
                        null,
                        new NodeFailure(CheckpointFailureCodes.ActionOutcomeUnknown, new Dictionary<string, string>(StringComparer.Ordinal)));
                    instance.RemoveActiveState(node.NodeName);
                    _log.LogErrorActionOutcomeUnknown(instance.ExecutionId, instance.Definition.Name, node.NodeName, node.NodeId, node.DeliveryCount);
                }

                instance.MarkFailed();
                return;
            }

            foreach (var node in dispatched)
            {
                var executor = instance.Definition.StateExecutorFactory.GetExecutor(node.NodeName);
                if (executor is null)
                {
                    instance.MarkFailed();
                    _log.LogExecutorNotFound(instance.ExecutionId, instance.Definition.Name, node.NodeName);
                    return;
                }

                var dispatch = new ActionDispatch(
                    instance.ExecutionId,
                    node.NodeId,
                    node.NodeName,
                    node.Occurrence,
                    node.Input,
                    ActionIdempotencyKey.Create(instance.ExecutionId, node.NodeName, node.Occurrence),
                    instance.Graph.IncrementDeliveryCount(node.NodeId));
                step.Dispatches.Add(new PendingDispatch(dispatch, executor, instance.GetNodeScope(node.NodeId)));
            }
        });

    /// <summary>
    /// 受け付け済みの実行を、Run の前に Cancel されたまま終わらせるステップ。ノードは無く、Cancelled の終端の Checkpoint を作る。
    /// </summary>
    /// <param name="instance">実行インスタンス。</param>
    /// <returns>ステップの結果。</returns>
    public StepOutcome CommitCancelBeforeStart(ExecutionInstance instance) => Commit(instance, _ => { });

    private StepOutcome Commit(ExecutionInstance instance, Action<StepOutcome> body)
    {
        var step = new StepOutcome();
        using (instance.Sync.Enter())
        {
            // 打ち切り・Unload の後に届いた Fact は、入口で捨てる。
            if (instance.IsAborted || instance.IsUnloaded)
            {
                step.Dropped = true;
                return step;
            }

            try
            {
                body(step);
                ProcessTooDeepFailures(instance, step);
            }
#pragma warning disable CA1031 // 遷移・入力の評価の例外は、そのステップで実行を Failed にして観測する
            catch (Exception exception)
            {
                instance.MarkFailed();
                _log.LogExecutionRunFailed(exception, instance.ExecutionId, instance.Definition.Name);
            }
#pragma warning restore CA1031

            if (step.Dropped)
            {
                return step;
            }

            CloseWhenTerminal(instance, step);
            instance.AdvanceCheckpointSeq();
            var checkpoint = instance.ExportRuntimeCheckpoint();
            CheckpointFactory.ValidateInvariants(checkpoint, requireClosedSteps: false);
            step.Checkpoint = checkpoint;
        }

        return step;
    }

    /// <summary>
    /// このステップで実行せずに失敗にしたノード（input が深すぎる State と Join）の Failed を、置いた順に遷移へ進める。
    /// </summary>
    /// <remarks>
    /// <para>失敗の遷移先もまた input が深すぎることがある。呼び出しを重ねるとスタックがあふれるので、列に積んで順に処理する。</para>
    /// <para>同じ State に戻ったら、実行を Failed にする。間で Action が 1 つも動かず Context が変わらないので、
    /// 何度たどっても同じ結果になり、排他を持ったままステップが終わらなくなるため。</para>
    /// </remarks>
    private void ProcessTooDeepFailures(ExecutionInstance instance, StepOutcome step)
    {
        var visited = new HashSet<(string StateName, InProcessBranchScope? Scope)>();
        while (step.TooDeepFailures.TryDequeue(out var failed))
        {
            if (!instance.IsFailed && !visited.Add((failed.StateName, failed.Scope)))
            {
                instance.MarkFailed();
                LogTerminalFact(instance, failed.StateName, Fact.Failed);
                return;
            }

            ProcessFact(instance, step, failed.StateName, Fact.Failed, output: null, failed.NodeId, failed.Scope);
        }
    }

    /// <summary>実行しなかったノードを、値が深すぎる失敗（<see cref="NodeFailure.ValueTooDeep"/>）で閉じてログに残す。</summary>
    private void RecordValueTooDeep(ExecutionInstance instance, string stateName, string nodeId)
    {
        instance.Graph.CompleteNode(nodeId, Fact.Failed, null, NodeFailure.ValueTooDeep);
        _log.LogStateExecuteFailed(
            new StateExecutionFailedException(NodeFailure.ValueTooDeep),
            instance.ExecutionId,
            stateName,
            nodeId,
            NodeFailure.ValueTooDeepCode);
    }

    // 実行が終端になったステップの後始末。発行済みと待機のノードを Cancelled にして閉じ、枝の範囲を手放し、発行と通知を取りやめる。
    // 終端では Join が成立しないので、枝の範囲を残すと、開いたノードも到着も無い枝として Checkpoint の検証に落ちる。
    private static void CloseWhenTerminal(ExecutionInstance instance, StepOutcome step)
    {
        if (!instance.IsCompleted && !instance.IsFailed && !instance.IsCancelled)
        {
            return;
        }

        foreach (var node in instance.Graph.GetNodesSnapshot().Where(node => node.CompletedAt is null))
        {
            instance.Graph.CompleteNode(node.NodeId, Fact.Cancelled, null);
            instance.RemoveActiveState(node.NodeName);
        }

        instance.ReleaseBranchScopes();
        instance.CompleteHostedFork();
        step.ClearFollowUps();
    }

    /// <summary>
    /// 遷移先の State を、発行済み（Wait なら待機）のノードとして置く。Join 状態なら Join への到着として扱う。
    /// </summary>
    /// <remarks>input が深すぎて記録に残せないときは、Action を発行せず（Wait なら待機にせず）に失敗にする。ノードの input は空のまま残す。</remarks>
    private void PlaceState(
        ExecutionInstance instance,
        StepOutcome step,
        string stateName,
        string? fromNodeId,
        EdgeType? edgeType,
        object? input,
        InProcessBranchScope? scope)
    {
        var def = instance.Definition;
        if (def.JoinTable.ContainsKey(stateName))
        {
            if (!isHostedFork())
            {
                ArriveAtJoin(instance, step, stateName, fromNodeId, input, scope);
                return;
            }

            // Hosted 物理子: 親側 Join に到達してもローカル事実が揃わないときは
            // Join を実行せず子 execution として終端する（ネスト Fork の内側→外側 Join）。
            // 通常のアクション完了時の「next が Join なら MarkCompleted」と同契約。
            if (!instance.JoinTracker.IsJoinReadyToExecute(stateName))
            {
                instance.MarkCompleted(input);
                _log.LogExecutionCompleted(instance.ExecutionId, instance.Definition.Name);
                return;
            }

            RunJoinState(instance, step, stateName, fromNodeId, edgeType, scope: null);
            return;
        }

        if (def.WaitEventRouteTable.ContainsKey(stateName))
        {
            PlaceWait(instance, step, stateName, fromNodeId, edgeType, input, scope);
            return;
        }

        var executor = def.StateExecutorFactory.GetExecutor(stateName);
        if (executor is null)
        {
            // 実行器の無い状態は定義と登録の食い違い（業務の失敗ではない）。on.Failed / error は辿らず、
            // ノードも作らずに実行を Failed にする。黙って戻ると実行中の状態が無いまま Running で止まる。
            instance.MarkFailed();
            _log.LogExecutorNotFound(instance.ExecutionId, def.Name, stateName);
            return;
        }

        var occurrence = instance.NextOccurrence(stateName);
        var isInputTooDeep = RecordedValueDepth.Exceeds(input);
        var nodeId = instance.Graph.AddNode(
            stateName,
            nodeType: ResolveNodeType(def, stateName),
            input: isInputTooDeep ? null : input,
            occurrence: occurrence,
            workerId: workerId,
            wait: BuildWaitNodeGraphMetadata(def, stateName));
        if (fromNodeId != null && edgeType != null)
        {
            instance.Graph.AddEdge(fromNodeId, nodeId, edgeType.Value);
        }

        instance.RegisterNodeScope(nodeId, scope);
        if (isInputTooDeep)
        {
            RecordValueTooDeep(instance, stateName, nodeId);
            step.TooDeepFailures.Enqueue(new TooDeepFailure(stateName, nodeId, scope));
            return;
        }

        instance.AddActiveState(stateName);
        _log.LogStateScheduled(instance.ExecutionId, stateName, nodeId);

        var dispatch = new ActionDispatch(
            instance.ExecutionId,
            nodeId,
            stateName,
            occurrence,
            input,
            ActionIdempotencyKey.Create(instance.ExecutionId, stateName, occurrence),
            DeliveryCount: 1);
        step.Dispatches.Add(new PendingDispatch(dispatch, executor, scope));
    }

    /// <summary>
    /// 遷移先の Wait の State を、待機（Waiting）のノードとして置く。Action は呼ばず、並列枠も取らない。
    /// </summary>
    /// <remarks>待機は、イベントを受けたステップ（<see cref="CommitWaitResume"/>）か Cancel のステップ（<see cref="CommitNodeCancel"/>）で終わる。</remarks>
    private void PlaceWait(
        ExecutionInstance instance,
        StepOutcome step,
        string stateName,
        string? fromNodeId,
        EdgeType? edgeType,
        object? input,
        InProcessBranchScope? scope)
    {
        var def = instance.Definition;
        var waitMetadata = BuildWaitNodeGraphMetadata(def, stateName);
        if (waitMetadata is null)
        {
            // 受けるイベントの無い Wait は、再開できないまま止まる。黙って待たせず、実行を Failed にする。
            instance.MarkFailed();
            _log.LogWaitRouteUnresolved(instance.ExecutionId, def.Name, stateName, string.Empty, eventName: null);
            return;
        }

        var isInputTooDeep = RecordedValueDepth.Exceeds(input);
        var nodeId = instance.Graph.AddNode(
            stateName,
            nodeType: ResolveNodeType(def, stateName),
            input: isInputTooDeep ? null : input,
            occurrence: instance.NextOccurrence(stateName),
            workerId: workerId,
            wait: waitMetadata);
        if (fromNodeId != null && edgeType != null)
        {
            instance.Graph.AddEdge(fromNodeId, nodeId, edgeType.Value);
        }

        instance.RegisterNodeScope(nodeId, scope);
        if (isInputTooDeep)
        {
            RecordValueTooDeep(instance, stateName, nodeId);
            step.TooDeepFailures.Enqueue(new TooDeepFailure(stateName, nodeId, scope));
            return;
        }

        instance.AddActiveState(stateName);
        _log.LogStateScheduled(instance.ExecutionId, stateName, nodeId);
        step.Waits.Add(nodeId);
    }

    /// <summary>
    /// Engine 単体で、枝が Join に入ったことを記録する。全枝がそろえば、枝の完了順に書き込みを外側の Context へマージし、Join を成立させる（同じステップ）。
    /// </summary>
    /// <remarks>
    /// <para>記録のキーは枝の先頭の名前、値は Join に入ってきた状態の output（Hosted の子の終端と同じ）。
    /// 2 ノード以上の枝でも、枝の最後の状態が Join に入るまで Join は成立しない。</para>
    /// <para>範囲の外、または範囲と別の Join に入るのは検証を通らない定義だけ。そのときは実行を終端失敗にする。</para>
    /// <para>同じ枝の 2 回目の到着は無視する。</para>
    /// </remarks>
    private void ArriveAtJoin(
        ExecutionInstance instance,
        StepOutcome step,
        string joinStateName,
        string? fromNodeId,
        object? output,
        InProcessBranchScope? scope)
    {
        if (scope is null || !string.Equals(scope.Episode.JoinState, joinStateName, StringComparison.OrdinalIgnoreCase))
        {
            instance.MarkFailed();
            _log.LogJoinReachedOutsideBranch(instance.ExecutionId, instance.Definition.Name, joinStateName, scope?.Episode.JoinState);
            return;
        }

        if (!scope.Episode.TryArrive(scope))
        {
            return;
        }

        var readyJoin = instance.JoinTracker.RecordFact(scope.BranchHead, Fact.Completed, output, fromNodeId);
        if (readyJoin is null || !instance.JoinTracker.TryBeginJoinExecution(joinStateName))
        {
            return;
        }

        var outer = instance.ContextOf(scope.Episode.Parent);
        foreach (var arrived in scope.Episode.GetArrivals())
        {
            outer.ApplyInProcessBranch(arrived.Context);
        }

        instance.CompleteInProcessFork(scope.Episode);
        RunStartedJoinState(instance, step, joinStateName, fromNodeId, EdgeType.Join, scope.Episode.Parent);
    }

    /// <summary>Join の成立を確かめてから Join 状態を反映する（Hosted の物理 Join 用）。</summary>
    private void RunJoinState(
        ExecutionInstance instance,
        StepOutcome step,
        string joinStateName,
        string? fromNodeId,
        EdgeType? edgeType,
        InProcessBranchScope? scope)
    {
        if (!instance.JoinTracker.TryBeginJoinExecution(joinStateName))
        {
            return;
        }

        RunStartedJoinState(instance, step, joinStateName, fromNodeId, edgeType, scope);
    }

    /// <summary>開始済みの Join 状態のノードを作って完了にし、Join の後へ進む。</summary>
    /// <remarks>
    /// Join の input は枝の output を枝の名前で 1 段包むので、枝の値が上限内でも深すぎることがある。
    /// Join の input はそのまま Join の output になるので、<c>output</c> の代入先のパスの段数も足して先に検査する。
    /// そのときは Join を失敗にし、通常の失敗と同じ遷移（<see cref="ProcessFact"/>）へ進む。
    /// </remarks>
    private void RunStartedJoinState(
        ExecutionInstance instance,
        StepOutcome step,
        string joinStateName,
        string? fromNodeId,
        EdgeType? edgeType,
        InProcessBranchScope? scope)
    {
        var joinInputs = instance.JoinTracker.GetJoinInputs(joinStateName);
        var joinSourceNodeIds = instance.JoinTracker.GetJoinSourceNodeIds(joinStateName);
        var occurrence = instance.NextOccurrence(joinStateName);
        var isJoinValueTooDeep = instance.IsOutputTooDeep(joinStateName, joinInputs);
        var nodeId = instance.Graph.AddNode(joinStateName, nodeType: "Join", input: isJoinValueTooDeep ? null : joinInputs, occurrence: occurrence, workerId: workerId);
        if (edgeType == EdgeType.Join)
        {
            foreach (var sourceNodeId in joinSourceNodeIds)
            {
                instance.Graph.AddEdge(sourceNodeId, nodeId, EdgeType.Join);
            }
        }
        else if (fromNodeId != null && edgeType != null)
        {
            instance.Graph.AddEdge(fromNodeId, nodeId, edgeType.Value);
        }

        instance.RegisterNodeScope(nodeId, scope);
        _log.LogJoinStateScheduled(instance.ExecutionId, joinStateName, nodeId);
        if (isJoinValueTooDeep)
        {
            RecordValueTooDeep(instance, joinStateName, nodeId);
            step.TooDeepFailures.Enqueue(new TooDeepFailure(joinStateName, nodeId, scope));
            return;
        }

        instance.Graph.CompleteNode(nodeId, Fact.Joined, null);
        _log.LogJoinStateCompleted(instance.ExecutionId, joinStateName, nodeId, Fact.Joined);

        // Join の集約 input を当該 State の output として Context へ記録する。
        // これにより when.path の $.states.<Join>.output… 参照と output: $.vars… 代入が
        // 通常 State と同じ規則で機能する（未記録だと条件が常に path_not_found になる）。
        instance.SetOutput(joinStateName, joinInputs, scope, nodeId);

        var (transition, routingDiag) = EvaluateTransition(instance, joinStateName, Fact.Joined, scope);
        if (routingDiag is not null)
        {
            instance.Graph.SetNodeConditionRouting(nodeId, routingDiag);
        }

        if (transition.HasTransition && transition.Next != null)
        {
            var mappedJoinInput = ApplyStateInput(instance, transition.Next, joinInputs, scope);
            PlaceState(instance, step, transition.Next, nodeId, EdgeType.Next, mappedJoinInput, scope);
        }
        else if (transition.End)
        {
            instance.MarkCompleted(joinInputs);
            _log.LogExecutionCompleted(instance.ExecutionId, instance.Definition.Name);
        }
        else
        {
            FailUnresolvedTransition(instance, joinStateName, Fact.Joined);
        }
    }

    /// <summary>
    /// 状態の完了事実から次の遷移を決め、遷移先を置く。
    /// </summary>
    /// <remarks>
    /// <para>順序: 終端失敗の後なら抑止 → Cancelled は取消として終端（明示 Cancel 後も終端ログを出す） →
    /// 取消の後なら抑止 → Completed / Failed は同じ遷移評価（<c>on.Failed</c> / Nodes の <c>error</c> を含む）。</para>
    /// <para>状態の完了は Join に記録しない。Join への記録は、遷移で Join に入ったとき（<see cref="ArriveAtJoin"/>）だけ行う。
    /// <c>join.all</c> は枝の先頭なので、先頭の完了で記録すると 2 ノード以上の枝で Join が早く成立するため。</para>
    /// <para>Failed で遷移が無いときは終端失敗とし、並行する状態を止めるが <see cref="ExecutionInstance.IsCancelled"/> は立てない。</para>
    /// </remarks>
    private void ProcessFact(
        ExecutionInstance instance,
        StepOutcome step,
        string stateName,
        string fact,
        object? output,
        string nodeId,
        InProcessBranchScope? scope)
    {
        if (instance.IsFailed)
        {
            _log.LogExecutionFailureSuppressedTransition(instance.ExecutionId, instance.Definition.Name, stateName, fact);
            return;
        }

        if (fact is Fact.Cancelled)
        {
            instance.MarkCancelled();
            LogTerminalFact(instance, stateName, fact);
            return;
        }

        if (instance.IsCancelled)
        {
            _log.LogExecutionCancelSuppressedTransition(instance.ExecutionId, instance.Definition.Name, stateName, fact);
            return;
        }

        ConditionRoutingDiagnostics? routingDiag = null;
        TransitionResult transition;
        switch (ResolveWaitEventRoute(instance.Definition, stateName, fact, output, out var waitTransition, out var waitEvent))
        {
            case WaitRouteResolution.Resolved:
                transition = waitTransition;
                break;
            case WaitRouteResolution.Unresolved:
                // 遷移先の決まらない Wait は黙って止めず、実行を Failed にする。
                instance.MarkFailed();
                _log.LogWaitRouteUnresolved(instance.ExecutionId, instance.Definition.Name, stateName, nodeId, waitEvent);
                return;
            default:
                (transition, routingDiag) = EvaluateTransition(instance, stateName, fact, scope);
                break;
        }

        if (routingDiag is not null)
        {
            instance.Graph.SetNodeConditionRouting(nodeId, routingDiag);
        }

        if (!transition.HasTransition)
        {
            if (fact is Fact.Failed)
            {
                instance.MarkFailed();
                LogTerminalFact(instance, stateName, fact);
                return;
            }

            if (!transition.End)
            {
                FailUnresolvedTransition(instance, stateName, fact);
            }

            return;
        }

        if (transition.End)
        {
            instance.MarkCompleted(output);
            _log.LogExecutionCompleted(instance.ExecutionId, instance.Definition.Name);
            return;
        }

        PlaceTransitionTarget(instance, step, stateName, transition, output, nodeId, scope);
    }

    /// <summary>
    /// 遷移の決まらない Fact を、黙って止めずに実行の Failed として記録する。
    /// </summary>
    /// <remarks>
    /// 該当する遷移も <c>default</c> も無いとき（<c>on.Completed</c> の欠落、<c>cases</c> の不一致、Join の遷移の欠落）に呼ぶ。
    /// 止めると、開いたノードも待機も無いまま Running で残り、誰も進められないため（軸 10）。
    /// </remarks>
    private void FailUnresolvedTransition(ExecutionInstance instance, string stateName, string fact)
    {
        instance.MarkFailed();
        _log.LogErrorNoTransition(instance.ExecutionId, stateName, fact);
    }

    /// <summary>
    /// Fork / Next 遷移を、Hosted 展開の通知か、同一インスタンスのノードの作成に振り分ける。
    /// </summary>
    /// <remarks>
    /// Engine 単体の Fork では、枝ごとに範囲を作り（Context は外側の写し）、枝の先頭をその範囲で置く。
    /// 枝の先頭の input 写像は写す前に外側の Context で評価する（Hosted と同じ）。
    /// 枝の先頭の input が 1 つでも深すぎるときは、どの枝も置かずに実行を Failed にする（<see cref="FailForkWithTooDeepInput"/>）。
    /// </remarks>
    private void PlaceTransitionTarget(
        ExecutionInstance instance,
        StepOutcome step,
        string stateName,
        TransitionResult transition,
        object? output,
        string nodeId,
        InProcessBranchScope? scope)
    {
        if (transition.Fork != null)
        {
            // Broadcast: 同一 output を各分岐の先頭状態へ写像（workflow-input-output-spec §3.3）。
            var plans = transition.Fork
                .Select(nextState => new ForkBranchExpansionPlan(
                    nextState,
                    ApplyStateInput(instance, nextState, output, scope)))
                .ToList();

            if (plans.Find(plan => RecordedValueDepth.Exceeds(plan.MappedInput)) is { } tooDeep)
            {
                FailForkWithTooDeepInput(instance, tooDeep.BranchState, nodeId, scope);
                return;
            }

            if (isHostedFork())
            {
                // Hosted: 物理子展開。同一インスタンス上では分岐を走らせない。各枝は Fork 到達時点の親の vars / states を引き継ぐ。
                step.ForkExpansions.Add(instance.BeginHostedFork(stateName, nodeId, plans));
                return;
            }

            PlaceInProcessFork(instance, step, stateName, transition.Fork, plans, nodeId, scope);
            return;
        }

        if (transition.Next is null)
        {
            return;
        }

        // Hosted 物理子: Join は親が集約する。子は分岐終端として完了する。
        if (isHostedFork() && instance.Definition.JoinTable.ContainsKey(transition.Next))
        {
            instance.MarkCompleted(output);
            _log.LogExecutionCompleted(instance.ExecutionId, instance.Definition.Name);
            return;
        }

        var mappedInput = ApplyStateInput(instance, transition.Next, output, scope);
        PlaceState(instance, step, transition.Next, nodeId, EdgeType.Next, mappedInput, scope);
    }

    /// <summary>枝の先頭の input が深すぎる Fork で、その枝の先頭のノードに理由を残し、実行を Failed にする。</summary>
    /// <remarks>
    /// Hosted では枝が別の実行になり、書けない input を渡せない。枝の側の <c>on.Failed</c> / <c>error</c> は辿らず、
    /// Engine 単体でも同じ結果にする。
    /// </remarks>
    private void FailForkWithTooDeepInput(
        ExecutionInstance instance,
        string branchState,
        string forkNodeId,
        InProcessBranchScope? scope)
    {
        var branchNodeId = instance.Graph.AddNode(
            branchState,
            nodeType: ResolveNodeType(instance.Definition, branchState),
            input: null,
            occurrence: instance.NextOccurrence(branchState),
            workerId: workerId);
        instance.Graph.AddEdge(forkNodeId, branchNodeId, EdgeType.Fork);
        instance.RegisterNodeScope(branchNodeId, scope);
        RecordValueTooDeep(instance, branchState, branchNodeId);
        instance.MarkFailed();
        LogTerminalFact(instance, branchState, Fact.Failed);
    }

    /// <summary>
    /// Engine 単体の Fork で、対になる Join を決めて枝ごとに範囲を作り、各枝の先頭を置く。
    /// </summary>
    /// <remarks>
    /// <para>対になる Join は、<c>join.all</c> が Fork の枝の集合と一致するもの（検証の Fork 領域の対応付けと同じ）。
    /// 見つからないのは検証を通らない定義だけで、そのときは実行を終端失敗にする。</para>
    /// <para>同じ Join に再び入る（循環で Fork に戻る）ときに前回の到着が残らないよう、Join の記録を捨ててから始める。</para>
    /// </remarks>
    private void PlaceInProcessFork(
        ExecutionInstance instance,
        StepOutcome step,
        string forkStateName,
        IReadOnlyList<string> branchHeads,
        IReadOnlyList<ForkBranchExpansionPlan> plans,
        string nodeId,
        InProcessBranchScope? scope)
    {
        var joinState = FindPairedJoinState(instance.Definition, branchHeads);
        if (joinState is null)
        {
            instance.MarkFailed();
            _log.LogForkWithoutPairedJoin(instance.ExecutionId, instance.Definition.Name, forkStateName);
            return;
        }

        instance.JoinTracker.ResetForPhysicalJoinReentry(joinState);
        var branchScopes = instance.BeginInProcessFork(nodeId, joinState, scope, branchHeads);
        foreach (var (plan, branchScope) in plans.Zip(branchScopes))
        {
            PlaceState(instance, step, plan.BranchState, nodeId, EdgeType.Fork, plan.MappedInput, branchScope);
            if (instance.IsFailed)
            {
                // 置けない枝があれば実行は終わり。残りの枝は置かない（置いた枝は、このステップの終わりに閉じる）。
                return;
            }
        }
    }

    /// <summary>
    /// Failed 終端は Error、Cancelled 終端は Information。エンジンは Cancel 理由を区別しない。
    /// </summary>
    /// <param name="instance">実行インスタンス。</param>
    /// <param name="stateName">終端になった状態名。</param>
    /// <param name="fact"><see cref="Fact.Failed"/> または <see cref="Fact.Cancelled"/>。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fact"/> が Failed / Cancelled 以外。</exception>
    private void LogTerminalFact(ExecutionInstance instance, string stateName, string fact)
    {
        switch (fact)
        {
            case Fact.Failed:
                _log.LogExecutionTerminalFailure(instance.ExecutionId, instance.Definition.Name, stateName, fact);
                return;
            case Fact.Cancelled:
                _log.LogExecutionCancelled(instance.ExecutionId, instance.Definition.Name, stateName, fact);
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(fact), fact, "Expected Failed or Cancelled.");
        }
    }

    /// <summary>次の遷移を決める。条件遷移の <c>when.path</c> は範囲の Context で評価する。</summary>
    private (TransitionResult Transition, ConditionRoutingDiagnostics? RoutingDiagnostics) EvaluateTransition(
        ExecutionInstance instance,
        string stateName,
        string fact,
        InProcessBranchScope? scope)
    {
        if (instance.Definition.ConditionalTransitions.TryGetValue(stateName, out var stateTransitions)
            && stateTransitions.TryGetValue(fact, out var compiledTransition))
        {
            var (transition, diagnostics) = OutputConditionEvaluator.EvaluateDetailed(
                compiledTransition,
                fact,
                instance.ContextOf(scope),
                onPathWarning: (path, reason) =>
                    _log.LogWarningConditionPathResolution(instance.ExecutionId, stateName, fact, path, reason));
            return (transition, diagnostics);
        }

        return (instance.Fsm.Evaluate(stateName, fact), null);
    }

    /// <summary>Wait 完了時の遷移先の決まり方。</summary>
    private enum WaitRouteResolution
    {
        /// <summary>Wait ではない、または Completed 以外の事実。通常の遷移評価に進む。</summary>
        NotWaitRoute,

        /// <summary>route table の <c>Next</c> が空（旧 <c>wait.event</c> + <c>on.Completed</c>）。通常の遷移評価に進む。</summary>
        UseFsm,

        /// <summary>route table から次状態が決まった。</summary>
        Resolved,

        /// <summary>再開したイベントが分からない、または route table に無い。実行を Failed にする。</summary>
        Unresolved,
    }

    /// <summary>
    /// Wait 完了時に <see cref="CompiledWorkflowDefinition.WaitEventRouteTable"/> から次状態を解決する。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 次状態は route table が正本。引くキーは、待機のノードが完了したときの output の <c>event</c>（<see cref="CommitWaitResume"/> が入れた、再開で受けたイベント名）。
    /// メモリだけに持つ値は使わないので、Checkpoint から戻した実行でも同じ結果になる。
    /// </para>
    /// <para>ルートにイベントはあるが <c>Next</c> が空のときは <see cref="WaitRouteResolution.UseFsm"/> を返し、通常の FSM（on.Completed）に委ねる。</para>
    /// </remarks>
    /// <param name="definition">コンパイル済み定義。</param>
    /// <param name="stateName">完了した状態名。</param>
    /// <param name="fact">完了の事実。</param>
    /// <param name="output">状態の output。</param>
    /// <param name="transition"><see cref="WaitRouteResolution.Resolved"/> のときの遷移。</param>
    /// <param name="eventName">ルックアップに使ったイベント名（分からなければ null）。</param>
    private static WaitRouteResolution ResolveWaitEventRoute(
        CompiledWorkflowDefinition definition,
        string stateName,
        string fact,
        object? output,
        out TransitionResult transition,
        out string? eventName)
    {
        transition = TransitionResult.None;
        eventName = null;
        if (!string.Equals(fact, Fact.Completed, StringComparison.Ordinal)
            || !definition.WaitEventRouteTable.TryGetValue(stateName, out var routes))
        {
            return WaitRouteResolution.NotWaitRoute;
        }

        eventName = TryExtractWaitEventName(output, out var fromOutput) ? fromOutput : null;
        if (eventName is null || !routes.TryGetValue(eventName, out var route))
        {
            return WaitRouteResolution.Unresolved;
        }

        // Next 未設定（旧 wait.event + on.Completed など）は通常の FSM 評価に委ねる。
        if (string.IsNullOrWhiteSpace(route.Next))
        {
            return WaitRouteResolution.UseFsm;
        }

        transition = TransitionResult.ToNext(route.Next);
        return WaitRouteResolution.Resolved;
    }

    /// <summary>Wait 監査 output からイベント名を取り出す。</summary>
    private static bool TryExtractWaitEventName(object? output, out string eventName)
    {
        eventName = string.Empty;
        switch (output)
        {
            case IReadOnlyDictionary<string, string> stringMap
                when stringMap.TryGetValue("event", out var fromString)
                     && !string.IsNullOrWhiteSpace(fromString):
                eventName = fromString.Trim();
                return true;
            case IReadOnlyDictionary<string, object?> objectMap
                when objectMap.TryGetValue("event", out var raw)
                     && raw is string fromObject
                     && !string.IsNullOrWhiteSpace(fromObject):
                eventName = fromObject.Trim();
                return true;
            default:
                return false;
        }
    }

    /// <summary>状態の <c>input</c> 写像を範囲の Context で評価する。写像が無い状態と Join では、候補 input をそのまま返す。</summary>
    private object? ApplyStateInput(ExecutionInstance instance, string targetState, object? rawInput, InProcessBranchScope? scope)
    {
        // Join の input は、入ってきた状態の output を枝の名前で並べたもので、定義の input では変えない（Hosted の枝の終端と同じ）。
        if (instance.Definition.JoinTable.ContainsKey(targetState)
            || !instance.Definition.StateInputs.TryGetValue(targetState, out var spec))
        {
            return rawInput;
        }

        var evaluated = StateInputEvaluator.ApplyWithDiagnostics(spec, instance.ContextOf(scope), rawInput);
        foreach (var warning in evaluated.Warnings)
        {
            _log.LogWarningInputEvaluation(
                instance.ExecutionId,
                targetState,
                warning.InputKey,
                warning.Reason);
        }

        return evaluated.Value;
    }

    /// <summary><c>join.all</c> が枝の集合と一致する Join の状態名を返す。</summary>
    /// <param name="definition">コンパイル済み定義。</param>
    /// <param name="branchHeads">Fork の枝の先頭。</param>
    /// <returns>Join の状態名。一致する Join が無ければ null。</returns>
    private static string? FindPairedJoinState(CompiledWorkflowDefinition definition, IReadOnlyList<string> branchHeads)
    {
        var heads = branchHeads.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return definition.JoinTable
            .Where(join => heads.SetEquals(join.Value))
            .Select(join => join.Key)
            .FirstOrDefault();
    }

    /// <summary>コンパイル済み Wait 情報からグラフ用メタデータを構築する。</summary>
    private static WaitNodeGraphMetadata? BuildWaitNodeGraphMetadata(
        CompiledWorkflowDefinition def,
        string stateName)
    {
        List<string>? allowedEvents = null;
        string? waitKey = null;
        if (def.WaitEventRouteTable.TryGetValue(stateName, out var routes) && routes.Count > 0)
        {
            allowedEvents = routes.Keys.ToList();
            if (allowedEvents.Count == 1)
                waitKey = allowedEvents[0];
        }

        IReadOnlyList<WaitSubscriptionSnapshot>? subscriptions = null;
        if (def.WaitSubscriptions.TryGetValue(stateName, out var waitSubscriptions)
            && waitSubscriptions.Count > 0)
        {
            subscriptions = waitSubscriptions
                .Select(s => new WaitSubscriptionSnapshot
                {
                    Topic = s.Topic,
                    Key = s.Key,
                    ResumeEventName = s.ResumeEventName
                })
                .ToList();
        }

        if (allowedEvents is null && subscriptions is null)
            return null;

        return new WaitNodeGraphMetadata(waitKey, allowedEvents, subscriptions);
    }

    private static string ResolveNodeType(CompiledWorkflowDefinition def, string stateName)
    {
        // Wait は InitialState でも Resume 対象のため Start より優先する。
        if (def.WaitEventRouteTable.ContainsKey(stateName))
            return "Wait";
        if (string.Equals(def.InitialState, stateName, StringComparison.OrdinalIgnoreCase))
            return "Start";
        if (def.JoinTable.ContainsKey(stateName))
            return "Join";
        if (def.ForkTable.ContainsKey(stateName))
            return "Fork";
        if (def.Transitions.TryGetValue(stateName, out var byFact)
            && byFact.Values.Any(target => target.End))
            return "End";
        return "Task";
    }
}
