using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.ExecutionGraphs;
using Statevia.Core.Engine.FSM;
using Statevia.Core.Engine.Join;
using System.Collections.Concurrent;

namespace Statevia.Core.Engine.Engine;

/// <summary>受け付け済みの実行が、Run で最初に置く State と入力。</summary>
/// <param name="StartState">先頭の State 名。</param>
/// <param name="Input">先頭の State に渡す元の入力。</param>
/// <param name="InputEvaluated">入力が評価済みか（true なら <c>input</c> 写像を適用しない）。</param>
internal sealed record StartRequest(string StartState, object? Input, bool InputEvaluated);

/// <summary>
/// 1 つのワークフローインスタンスの実行状態を保持します。
/// FSM、JoinTracker、ExecutionGraph、状態出力、アクティブ状態などを管理します。
/// </summary>
/// <remarks>
/// <para>実行中 Action にはインスタンスの Action CTS を渡す。<see cref="HaltActiveActions"/> と <see cref="Dispose"/> がそのトークンをキャンセルする。</para>
/// </remarks>
public sealed class ExecutionInstance : IDisposable
{
    /// <summary>ワークフローインスタンス ID。</summary>
    public required string ExecutionId { get; init; }
    /// <summary>コンパイル済み定義。</summary>
    public required CompiledWorkflowDefinition Definition { get; init; }
    /// <summary>事実駆動 FSM。</summary>
    public required IFsm Fsm { get; init; }
    /// <summary>Join トラッカー。</summary>
    public required IJoinTracker JoinTracker
    {
        get => _joinTracker;
        init
        {
            _joinTracker = value;
            (value as JoinTracker)?.ShareLock(_sync);
        }
    }
    /// <summary>実行グラフ（観測用）。</summary>
    public required ExecutionGraph Graph
    {
        get => _graph;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            _graph = value;
            value.ShareLock(_sync);
        }
    }

    /// <summary>実行時データの Execution Context（パス評価根）。</summary>
    public WorkflowExecutionContext Context
    {
        get => _context;
        private set => _context = Bind(value);
    }

    // Engine 単体の Fork で、Join がまだ成立していない枝の範囲（ID → 範囲）。
    private readonly Dictionary<string, InProcessBranchScope> _liveBranchScopes = new(StringComparer.Ordinal);

    // ノード ID → 属する枝の範囲（_liveBranchScopes に残る範囲のノードだけ）。
    private readonly Dictionary<string, InProcessBranchScope> _nodeBranchScopes = new(StringComparer.Ordinal);

    private readonly Dictionary<string, object?> _stateOutputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _stateAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _activeStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ExecutionLock _sync = new();
    private readonly ConcurrentDictionary<Guid, byte> _appliedPublishClientEventIds = new();
    private readonly ConcurrentDictionary<Guid, byte> _appliedCancelClientEventIds = new();
    private readonly CancellationTokenSource _actionCts = new();
    private readonly CancellationTokenSource _discardCts = new();
    private IJoinTracker _joinTracker = null!;
    private ExecutionGraph _graph = null!;
    private WorkflowExecutionContext _context;
    private string? _graphHash;
    private long _checkpointSeq;

    /// <summary>実行の排他に結び付けた空の Context で、実行インスタンスを生成する。</summary>
    public ExecutionInstance()
    {
        _context = Bind(WorkflowExecutionContext.Create(null));
        DiscardedToken = _discardCts.Token;
    }

    /// <summary>この実行の記録を触る処理が入る排他（グラフ・Join・Context・枝の範囲・状態の集合で 1 つ）。</summary>
    internal ExecutionLock Sync => _sync;

    // Context を実行の排他に結び付ける。
    private WorkflowExecutionContext Bind(WorkflowExecutionContext context)
    {
        context.ShareLock(_sync);
        return context;
    }

    /// <summary>定義の GraphHash。同じ定義を何度も計算し直さないよう、最初に使うときに計算して持つ。</summary>
    internal string GraphHash => _graphHash ??= GraphHasher.Compute(Definition);

    /// <summary>Checkpoint の連番（実行ごとに単調増加）。</summary>
    internal long CheckpointSeq => Interlocked.Read(ref _checkpointSeq);

    /// <summary>
    /// Checkpoint の連番を 1 増やし、増やした後の値を返す。ステップごとに 1 回だけ、Checkpoint を作る直前に呼ぶ。
    /// </summary>
    /// <returns>増やした後の連番。</returns>
    internal long AdvanceCheckpointSeq() => Interlocked.Increment(ref _checkpointSeq);

    /// <summary>end 到達で完了したか。</summary>
    public bool IsCompleted { get; private set; }
    /// <summary>協調的キャンセルで停止したか。</summary>
    public bool IsCancelled { get; private set; }

    /// <summary>
    /// Unload により Engine から外したか（<see cref="Dispose"/> 済み）。
    /// </summary>
    internal bool IsUnloaded { get; private set; }

    /// <summary>
    /// Host の都合で打ち切ったか。以後の Fact は捨て、実行は終端にしない（Checkpoint は最後に保存した値のまま）。
    /// </summary>
    internal bool IsAborted { get; private set; }

    /// <summary>休止を要求したか。要求後は新しい Action を呼ばない（ステップは記録する）。</summary>
    internal bool IsParkRequested { get; private set; }

    /// <summary>休止を要求し、呼び出し中の Action がすべて戻った（Unload してよい）か。</summary>
    internal bool IsParkCompleted { get; private set; }

    /// <summary>Run を始めたか。Restore の後、Run の前は false（Cancel をここで反映できる）。</summary>
    internal bool IsRunStarted { get; private set; }

    /// <summary>受け付け済みで、まだ最初のステップを始めていない実行の開始情報。始めた後は null。</summary>
    internal StartRequest? PendingStart { get; private set; }

    private readonly object _idleGate = new();
    private int _inFlightWork;
    private TaskCompletionSource? _idle;

    /// <summary>受け付け済みの開始情報を設定する（Create と、受け付け済みの Checkpoint の Restore）。</summary>
    /// <param name="start">開始情報。</param>
    internal void SetPendingStart(StartRequest start) => PendingStart = start;

    /// <summary>Run を始める。すでに始めていれば false。</summary>
    /// <returns>初めて始めたとき true。</returns>
    /// <param name="pendingStart">受け付け済みの開始情報（Restore の後の Run では null）。</param>
    internal bool TryBeginRun(out StartRequest? pendingStart)
    {
        using (_sync.Enter())
        {
            pendingStart = PendingStart;
            if (IsRunStarted)
            {
                return false;
            }

            IsRunStarted = true;
            PendingStart = null;
            return true;
        }
    }

    /// <summary>休止を要求する。以後、ステップは新しい Action を呼ばずに記録だけする。</summary>
    internal void RequestPark()
    {
        lock (_idleGate)
        {
            IsParkRequested = true;
        }
    }

    /// <summary>進行中の処理（ステップの反映と保存）の数を 1 増やす。ステップを反映する前に、同期で呼ぶ。</summary>
    /// <remarks>休止の要求の後でも増やす。受け付けたステップは記録し、休止はその保存まで待つ。</remarks>
    internal void BeginStep()
    {
        lock (_idleGate)
        {
            _inFlightWork++;
        }
    }

    /// <summary>休止を要求していなければ、進行中の処理の数を 1 増やして true を返す。次の Action を呼ぶ直前に、同期で呼ぶ。</summary>
    /// <remarks>休止の要求の確認と数の加算を分けると、その間に休止が完了し、Unload の後に Action を呼びうるので、1 つにする。</remarks>
    /// <returns>Action を呼んでよければ <see langword="true"/>。休止を要求した後は <see langword="false"/>（数は増えない）。</returns>
    internal bool TryBeginAction()
    {
        lock (_idleGate)
        {
            if (IsParkRequested)
            {
                return false;
            }

            _inFlightWork++;
            return true;
        }
    }

    /// <summary>進行中の処理の数を 1 減らす。0 になれば、休止の待ちを解く。</summary>
    internal void EndWork()
    {
        lock (_idleGate)
        {
            _inFlightWork--;
            if (_inFlightWork == 0)
            {
                _idle?.TrySetResult();
                _idle = null;
            }
        }
    }

    /// <summary>呼び出し中の Action と、反映・保存の途中のステップが、すべて終わるのを待つ。</summary>
    /// <param name="cancellationToken">待つ期限。</param>
    /// <returns>すべて終わったら完了するタスク。</returns>
    internal async Task WaitForIdleAsync(CancellationToken cancellationToken)
    {
        Task idle;
        lock (_idleGate)
        {
            if (_inFlightWork == 0)
            {
                return;
            }

            _idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            idle = _idle.Task;
        }

        await idle.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>休止の要求が完了したことを記録する。</summary>
    internal void MarkParkCompleted() => IsParkCompleted = true;

    /// <summary>
    /// 打ち切ったと記録し、呼び出し中の Action へ取り消しを伝える。以後の Fact は捨てる。
    /// </summary>
    internal void MarkAborted()
    {
        IsAborted = true;
        HaltActiveActions();
        SignalDiscarded();
    }

    /// <summary>この実行インスタンスを手放した（打ち切り・Unload）ときに取り消されるトークン。</summary>
    /// <remarks>
    /// Checkpoint の渡し先へ渡す。同じ実行が載せ直された後に、前のインスタンスの保存のやり直しが、新しいインスタンスを打ち切らないため。
    /// 実行の Cancel や失敗では取り消されない（その記録は保存する）。破棄した後も読める。
    /// </remarks>
    internal CancellationToken DiscardedToken { get; }

    /// <summary>手放したことを <see cref="DiscardedToken"/> で知らせる。Engine の一覧から外す前に呼ぶ。</summary>
    internal void SignalDiscarded()
    {
        try
        {
            _discardCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 破棄済みなら、すでに知らせている
        }
    }

    /// <summary>
    /// Unload してよい状態か。終端・休止（発行済みが 0 で待機か Join 待ちだけ残る、または休止を完了した）・打ち切りのどれかのとき true。
    /// </summary>
    internal bool CanUnload
    {
        get
        {
            if (IsAborted || IsCompleted || IsCancelled || IsFailed || IsParkCompleted)
            {
                return true;
            }

            // 発行済みのノードが無く、待機か Join 待ち（開いているノードが無い）だけが残っている。
            var nodes = Graph.GetNodesSnapshot();
            return nodes.Count > 0
                && nodes.Where(node => node.CompletedAt is null)
                    .All(node => string.Equals(node.NodeType, "Wait", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>実行中 Action に渡す協調 Cancel 用トークン。Unload 後は破棄済み。</summary>
    internal CancellationToken ActionCancellationToken => _actionCts.Token;
    /// <summary>失敗で停止したか。</summary>
    public bool IsFailed { get; private set; }

    /// <summary>開始 input と実行メタデータで Context を初期化する（実行開始時に 1 回）。</summary>
    /// <param name="input"><see cref="IExecutionEngine.Start"/> に渡された開始 input。</param>
    public void InitializeContext(object? input)
    {
        Context = WorkflowExecutionContext.Create(input, ExecutionId, Definition.Name);
    }

    /// <summary>Hosted Fork の枝として Context を初期化する（実行開始時に 1 回）。</summary>
    /// <param name="branch">枝の開始指定。親から引き継ぐ vars / states と論理実行 ID を含む。</param>
    public void InitializeForkBranchContext(ForkBranchStart branch)
    {
        Context = WorkflowExecutionContext.CreateForkBranch(branch, Definition.Name);
    }

    /// <summary>
    /// 状態完了時の出力を記録し、Context の <c>states</c> を更新する。
    /// <see cref="CompiledWorkflowDefinition.StateOutputs"/> があれば <c>vars</c> にも代入する。
    /// </summary>
    /// <param name="stateName">状態名。</param>
    /// <param name="output"><see cref="IStateExecutor.ExecuteAsync"/> の戻り値。</param>
    public void SetOutput(string stateName, object? output) => SetOutput(stateName, output, scope: null);

    /// <summary>
    /// 状態完了時の出力を記録し、範囲の Context の <c>states</c> / <c>vars</c> を更新する。
    /// </summary>
    /// <remarks>状態の output の一覧（グラフと checkpoint 用）は範囲によらず実行全体で持つ。</remarks>
    /// <param name="stateName">状態名。</param>
    /// <param name="output">状態の output。</param>
    /// <param name="scope">状態が属する枝の範囲。null なら実行の Context。</param>
    /// <exception cref="StateExecutionFailedException">output が深すぎて記録に残せないとき。何も書かない。</exception>
    internal void SetOutput(string stateName, object? output, InProcessBranchScope? scope)
    {
        if (IsOutputTooDeep(stateName, output))
            throw new StateExecutionFailedException(NodeFailure.ValueTooDeep);

        var context = ContextOf(scope);
        using (_sync.Enter())
        {
            _stateOutputs[stateName] = output;
            context.SetStateOutput(stateName, output);
            if (Definition.StateOutputs.TryGetValue(stateName, out var varsPath))
            {
                context.SetVar(varsPath, output);
            }
        }
    }

    /// <summary>状態の output が、深すぎて記録に残せないか。</summary>
    /// <remarks>定義の <c>output</c> が <c>vars</c> のパスを指すときは、代入先のパスの段数を足した深さで見る。</remarks>
    /// <param name="stateName">状態名。</param>
    /// <param name="output">状態の output。</param>
    /// <returns>残せないとき <see langword="true"/>。</returns>
    internal bool IsOutputTooDeep(string stateName, object? output) =>
        RecordedValueDepth.Exceeds(
            output,
            RecordedValueDepth.GetVarsPathDepth(Definition.StateOutputs.GetValueOrDefault(stateName)));

    /// <summary>範囲の Context を返す。</summary>
    /// <param name="scope">枝の範囲。null なら実行の Context。</param>
    /// <returns>評価と書き込みに使う Context。</returns>
    internal WorkflowExecutionContext ContextOf(InProcessBranchScope? scope) => scope?.Context ?? Context;

    /// <summary>
    /// Engine 単体の Fork 到達で、枝ごとに範囲を作る（外側の範囲の Context を枝ごとに写す）。
    /// </summary>
    /// <param name="forkNodeId">Fork に到達したノードの ID。</param>
    /// <param name="joinState">対になる Join の状態名。</param>
    /// <param name="parent">外側の枝の範囲（最外は null）。</param>
    /// <param name="branchHeads">枝の先頭の状態名。</param>
    /// <returns>枝の先頭と同じ順の範囲。</returns>
    internal IReadOnlyList<InProcessBranchScope> BeginInProcessFork(
        string forkNodeId,
        string joinState,
        InProcessBranchScope? parent,
        IReadOnlyList<string> branchHeads)
    {
        var outer = ContextOf(parent);
        var episode = new InProcessForkEpisode(forkNodeId, joinState, parent, _sync);
        var scopes = branchHeads
            .Select(head => new InProcessBranchScope($"{forkNodeId}:{head}", episode, head, Bind(outer.CreateBranchCopy())))
            .ToList();
        using (_sync.Enter())
        {
            foreach (var scope in scopes)
            {
                _liveBranchScopes[scope.Id] = scope;
            }
        }

        return scopes;
    }

    /// <summary>ノードが属する枝の範囲を記録する。</summary>
    /// <param name="nodeId">ノード ID。</param>
    /// <param name="scope">枝の範囲。null なら何もしない（実行の Context）。</param>
    internal void RegisterNodeScope(string nodeId, InProcessBranchScope? scope)
    {
        if (scope is null)
            return;
        using (_sync.Enter())
        {
            _nodeBranchScopes[nodeId] = scope;
        }
    }

    /// <summary>ノードが属する枝の範囲を返す。</summary>
    /// <param name="nodeId">ノード ID。</param>
    /// <returns>枝の範囲。範囲の外のノードは null。</returns>
    internal InProcessBranchScope? GetNodeScope(string nodeId)
    {
        using (_sync.Enter())
        {
            return _nodeBranchScopes.GetValueOrDefault(nodeId);
        }
    }

    /// <summary>Join が成立したエピソードの枝の範囲を手放す（以後 checkpoint に含めない）。</summary>
    /// <param name="episode">成立したエピソード。</param>
    internal void CompleteInProcessFork(InProcessForkEpisode episode)
    {
        using (_sync.Enter())
        {
            foreach (var id in _liveBranchScopes.Where(kv => kv.Value.Episode == episode).Select(kv => kv.Key).ToList())
            {
                _liveBranchScopes.Remove(id);
            }

            foreach (var nodeId in _nodeBranchScopes.Where(kv => kv.Value.Episode == episode).Select(kv => kv.Key).ToList())
            {
                _nodeBranchScopes.Remove(nodeId);
            }
        }
    }

    /// <summary>
    /// すべての枝の範囲を手放す（以後 checkpoint に含めない）。実行が終端になったステップで呼ぶ。
    /// </summary>
    internal void ReleaseBranchScopes()
    {
        using (_sync.Enter())
        {
            _liveBranchScopes.Clear();
            _nodeBranchScopes.Clear();
        }
    }

    /// <summary>指定状態の出力を取得する。</summary>
    /// <param name="stateName">状態名。</param>
    /// <param name="output">取得した出力。存在しないときは既定値。</param>
    /// <returns>出力が存在するとき true。</returns>
    public bool TryGetOutput(string stateName, out object? output) { using (_sync.Enter()) { return _stateOutputs.TryGetValue(stateName, out output); } }

    /// <summary>状態の試行回数をインクリメントし、次の試行番号（1 始まり）を返す。</summary>
    /// <param name="stateName">状態名。</param>
    /// <returns>次の試行番号。</returns>
    public int NextAttempt(string stateName)
    {
        using (_sync.Enter())
        {
            var next = _stateAttempts.TryGetValue(stateName, out var current) ? current + 1 : 1;
            _stateAttempts[stateName] = next;
            return next;
        }
    }

    /// <summary>現在アクティブな状態集合へ追加する。</summary>
    /// <param name="stateName">状態名。</param>
    public void AddActiveState(string stateName) { using (_sync.Enter()) { _activeStates.Add(stateName); } }

    /// <summary>現在アクティブな状態集合から除去する。</summary>
    /// <param name="stateName">状態名。</param>
    public void RemoveActiveState(string stateName) { using (_sync.Enter()) { _activeStates.Remove(stateName); } }

    /// <summary>現在アクティブな状態名のスナップショットを返す。</summary>
    /// <returns>アクティブ状態名の一覧。</returns>
    public IReadOnlyList<string> GetActiveStates() { using (_sync.Enter()) { return _activeStates.ToList(); } }

    /// <summary>ワークフローを正常終了としてマークする。</summary>
    /// <param name="terminalOutput">終端 State の output（Context.output に設定）。</param>
    public void MarkCompleted(object? terminalOutput = null)
    {
        Context.SetWorkflowOutput(terminalOutput);
        IsCompleted = true;
    }

    /// <summary>協調的キャンセルにより停止したとマークする。</summary>
    /// <remarks>実行中の Action へは伝えない。呼び出し元が排他の外で <see cref="HaltActiveActions"/> を呼ぶ。</remarks>
    public void MarkCancelled() => IsCancelled = true;

    /// <summary>失敗により停止したとマークする。</summary>
    public void MarkFailed() => IsFailed = true;

    /// <summary>
    /// 実行中 Action の CT をキャンセルし、並行する状態を止める。<see cref="IsCancelled"/> は変えない。
    /// </summary>
    /// <remarks>
    /// 終端失敗では並行する状態を止めつつ、利用者による取り消しとは記録しない（Cancelled と Failed を区別する）。
    /// Unload 後に呼ばれたときは何もしない。
    /// 実行の排他の外で呼ぶ。取り消しを待っていた継続が同じスレッドで動き、排他を持ったまま次のステップの反映と Checkpoint の受け渡しに入りうる。
    /// </remarks>
    public void HaltActiveActions()
    {
        try
        {
            _actionCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Unload 後の二重停止は無視する
        }
    }

    /// <summary>
    /// Action 用 <see cref="CancellationTokenSource"/> をキャンセルして破棄する。
    /// </summary>
    /// <remarks>Unload / Engine Dispose から呼ぶ。二重呼び出しは CTS 破棄済みとして無視する。</remarks>
    public void Dispose()
    {
        IsUnloaded = true;
        SignalDiscarded();
        try
        {
            _actionCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _actionCts.Dispose();
        _discardCts.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// <paramref name="clientEventId"/> を Publish 冪等集合へ未登録なら登録し true。既登録なら false。
    /// </summary>
    /// <param name="clientEventId">クライアントイベント ID。</param>
    /// <returns>新しく登録したら <see langword="true"/>。登録済みなら <see langword="false"/>。</returns>
    internal bool TryRegisterPublishClientEventId(Guid clientEventId) =>
        _appliedPublishClientEventIds.TryAdd(clientEventId, 0);

    /// <summary>Publish 冪等集合から <paramref name="clientEventId"/> を取り除く（発行失敗時の巻き戻し用）。</summary>
    /// <param name="clientEventId">クライアントイベント ID。</param>
    internal void RemovePublishClientEventId(Guid clientEventId) =>
        _appliedPublishClientEventIds.TryRemove(clientEventId, out _);

    /// <summary>
    /// Cancel を受け付けて、取り消しを記録する。<paramref name="clientEventId"/> が処理済みなら何もせず false。
    /// </summary>
    /// <remarks>
    /// クライアントイベント ID の登録と取り消しの記録を、同じ排他の中で行う。分けると、ID だけが入った Checkpoint が保存され、
    /// 復元の後の再送が処理済みと扱われて Cancel が失われうる。実行中の Action へは伝えない（呼び出し元が排他の外で伝える）。
    /// </remarks>
    /// <param name="clientEventId">クライアントイベント ID。省略時は冪等の確認をしない。</param>
    /// <returns>受け付けたら <see langword="true"/>。処理済みなら <see langword="false"/>。</returns>
    internal bool TryAcceptCancel(Guid? clientEventId)
    {
        using (_sync.Enter())
        {
            if (clientEventId is { } id && !_appliedCancelClientEventIds.TryAdd(id, 0))
            {
                return false;
            }

            IsCancelled = true;
            return true;
        }
    }

    /// <summary>チェックポイント用にランタイム状態をエクスポートする。</summary>
    /// <returns>ランタイムのチェックポイント。</returns>
    internal ExecutionRuntimeCheckpoint ExportRuntimeCheckpoint()
    {
        using (_sync.Enter())
        {
            var pendingWaits = Graph.GetNodesSnapshot()
                .Where(n => string.Equals(n.NodeType, "Wait", StringComparison.OrdinalIgnoreCase)
                    && n.CompletedAt is null)
                .Select(n => new CheckpointPendingWait
                {
                    NodeId = n.NodeId,
                    NodeName = n.NodeName,
                    AllowedEvents = n.AllowedEvents?.ToList() ?? [],
                    Subscriptions = n.Subscriptions?
                        .Select(s => new CheckpointWaitSubscription
                        {
                            Topic = s.Topic,
                            Key = s.Key,
                            ResumeEventName = s.ResumeEventName
                        })
                        .ToList()
                })
                .ToList();

            var joinData = JoinTracker is JoinTracker concreteJoin
                ? concreteJoin.ExportCheckpoint()
                : new CheckpointJoinData
                {
                    JoinStateResults = new Dictionary<string, IReadOnlyDictionary<string, CheckpointJoinObserved>>(),
                    JoinSourceNodeIds = new Dictionary<string, IReadOnlyDictionary<string, string>>(),
                    StartedJoins = []
                };

            var graphData = Graph.ExportCheckpoint();
            return new ExecutionRuntimeCheckpoint
            {
                SchemaVersion = ExecutionRuntimeCheckpoint.CurrentSchemaVersion,
                ExecutionId = ExecutionId,
                DefinitionName = Definition.Name,
                GraphHash = GraphHash,
                CheckpointSeq = CheckpointSeq,
                Phase = CheckpointFactory.DerivePhase(IsCompleted || IsCancelled || IsFailed, graphData.Nodes),
                Start = PendingStart is { } pendingStart
                    ? new CheckpointStart
                    {
                        StartState = pendingStart.StartState,
                        Input = CheckpointJson.ToElement(pendingStart.Input),
                        InputEvaluated = pendingStart.InputEvaluated
                    }
                    : null,
                IsCompleted = IsCompleted,
                IsCancelled = IsCancelled,
                IsFailed = IsFailed,
                ActiveStates = _activeStates.Order(StringComparer.Ordinal).ToList(),
                StateAttempts = _stateAttempts
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase),
                StateOutputs = _stateOutputs
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .ToDictionary(
                        kv => kv.Key,
                        kv => CheckpointJson.ToElement(kv.Value),
                        StringComparer.OrdinalIgnoreCase),
                AppliedPublishClientEventIds = _appliedPublishClientEventIds.Keys.Order().ToList(),
                AppliedCancelClientEventIds = _appliedCancelClientEventIds.Keys.Order().ToList(),
                Context = Context.ExportCheckpoint(),
                Graph = graphData,
                Join = joinData,
                PendingWaits = pendingWaits,
                BranchScopes = ExportBranchScopesUnlocked(),
                NodeBranchScopeIds = _nodeBranchScopes
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .ToDictionary(kv => kv.Key, kv => kv.Value.Id, StringComparer.Ordinal)
            };
        }
    }

    private List<CheckpointBranchScope> ExportBranchScopesUnlocked() =>
        _liveBranchScopes.Values
            .OrderBy(scope => scope.Id, StringComparer.Ordinal)
            .Select(scope => new CheckpointBranchScope
            {
                Id = scope.Id,
                ForkNodeId = scope.Episode.ForkNodeId,
                BranchHead = scope.BranchHead,
                JoinState = scope.Episode.JoinState,
                ParentScopeId = scope.Episode.Parent?.Id,
                Context = scope.Context.ExportCheckpoint(),
                ArrivalOrder = scope.Episode.GetArrivalOrder(scope)
            })
            .ToList();

    /// <summary>
    /// checkpoint の枝の範囲を復元する。外側の範囲から順に作り、エピソードごとに Join への到着順を戻す。
    /// </summary>
    /// <exception cref="InvalidOperationException">外側の範囲が一覧に無い、またはノードが一覧に無い範囲を指すとき。</exception>
    private void ImportBranchScopesUnlocked(ExecutionRuntimeCheckpoint checkpoint)
    {
        _liveBranchScopes.Clear();
        _nodeBranchScopes.Clear();
        var pending = (checkpoint.BranchScopes ?? []).ToList();
        var episodes = new Dictionary<string, InProcessForkEpisode>(StringComparer.Ordinal);
        while (pending.Count > 0)
        {
            var ready = pending
                .Where(data => data.ParentScopeId is null || _liveBranchScopes.ContainsKey(data.ParentScopeId))
                .ToList();
            if (ready.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Checkpoint branch scope '{pending[0].Id}' refers to a missing parent scope '{pending[0].ParentScopeId}'.");
            }

            foreach (var data in ready)
            {
                if (!episodes.TryGetValue(data.ForkNodeId, out var episode))
                {
                    var parent = data.ParentScopeId is null ? null : _liveBranchScopes[data.ParentScopeId];
                    episode = new InProcessForkEpisode(data.ForkNodeId, data.JoinState, parent, _sync);
                    episodes[data.ForkNodeId] = episode;
                }

                var context = Bind(WorkflowExecutionContext.CreateFromCheckpoint(data.Context, ExecutionId, Definition.Name));
                _liveBranchScopes[data.Id] = new InProcessBranchScope(data.Id, episode, data.BranchHead, context);
                pending.Remove(data);
            }
        }

        foreach (var data in (checkpoint.BranchScopes ?? [])
                     .Where(data => data.ArrivalOrder is not null)
                     .OrderBy(data => data.ArrivalOrder))
        {
            var scope = _liveBranchScopes[data.Id];
            scope.Episode.TryArrive(scope);
        }

        foreach (var (nodeId, scopeId) in checkpoint.NodeBranchScopeIds ?? new Dictionary<string, string>())
        {
            if (!_liveBranchScopes.TryGetValue(scopeId, out var scope))
            {
                throw new InvalidOperationException(
                    $"Checkpoint node '{nodeId}' refers to a missing branch scope '{scopeId}'.");
            }

            _nodeBranchScopes[nodeId] = scope;
        }
    }

    /// <summary>チェックポイントから可変ランタイム状態を適用する（Definition / Fsm / Graph 器は既存）。</summary>
    /// <param name="checkpoint">チェックポイント。</param>
    internal void ApplyRuntimeCheckpoint(ExecutionRuntimeCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        using (_sync.Enter())
        {
            Interlocked.Exchange(ref _checkpointSeq, checkpoint.CheckpointSeq);
            IsCompleted = checkpoint.IsCompleted;
            IsCancelled = checkpoint.IsCancelled;
            IsFailed = checkpoint.IsFailed;
            _activeStates.Clear();
            foreach (var state in checkpoint.ActiveStates)
            {
                _activeStates.Add(state);
            }

            _stateAttempts.Clear();
            foreach (var (name, attempt) in checkpoint.StateAttempts)
            {
                _stateAttempts[name] = attempt;
            }

            _stateOutputs.Clear();
            foreach (var (name, output) in checkpoint.StateOutputs)
            {
                _stateOutputs[name] = CheckpointJson.FromElement(output);
            }

            _appliedPublishClientEventIds.Clear();
            foreach (var id in checkpoint.AppliedPublishClientEventIds)
            {
                _appliedPublishClientEventIds[id] = 0;
            }

            _appliedCancelClientEventIds.Clear();
            foreach (var id in checkpoint.AppliedCancelClientEventIds)
            {
                _appliedCancelClientEventIds[id] = 0;
            }

            Context = WorkflowExecutionContext.CreateFromCheckpoint(
                checkpoint.Context,
                ExecutionId,
                Definition.Name);
            Graph.ImportFromCheckpoint(checkpoint.Graph);
            if (JoinTracker is JoinTracker concreteJoin)
            {
                concreteJoin.ImportFromCheckpoint(checkpoint.Join);
            }

            ImportBranchScopesUnlocked(checkpoint);
            PendingStart = checkpoint.Start is { } start
                ? new StartRequest(start.StartState, CheckpointJson.FromElement(start.Input), start.InputEvaluated)
                : null;
            IsRunStarted = false;
        }
    }
}
