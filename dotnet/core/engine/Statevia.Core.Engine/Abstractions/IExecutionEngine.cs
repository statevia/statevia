namespace Statevia.Core.Engine.Abstractions;

/// <summary>
/// 定義駆動型実行エンジンのメインインターフェース。
/// 事実駆動型 FSM に基づき、コンパイル済みワークフロー定義を実行します。
/// </summary>
public interface IExecutionEngine
{
    /// <summary>コンパイル済み定義から実行を開始し、execution ID を返します。executionId を指定した場合はその ID を使用し、null の場合はエンジンが生成します。</summary>
    /// <param name="definition">コンパイル済みワークフロー定義。</param>
    /// <param name="executionId">使用する実行インスタンス ID。省略時はエンジンが生成する。</param>
    /// <param name="input">初期状態の <see cref="IStateExecutor.ExecuteAsync"/> に渡す入力（省略時は <c>null</c>）。</param>
    /// <param name="initialState">開始状態名。省略時は <see cref="CompiledWorkflowDefinition.InitialState"/>。</param>
    /// <param name="forkBranch">
    /// Hosted Fork の枝として開始するときの指定。指定時は <paramref name="input"/> を評価済みとして開始状態の input 写像を適用せず、
    /// <c>$.input</c> を <see cref="ForkBranchStart.WorkflowInput"/> にする。省略時は通常の開始。
    /// </param>
    /// <returns>開始した Execution の実行 ID。<paramref name="executionId"/> を省略したときは採番した ID。</returns>
    /// <exception cref="ArgumentException">開始の input が深すぎて、実行の記録に残せないとき（58 段まで）。</exception>
    string Start(
        CompiledWorkflowDefinition definition,
        string? executionId = null,
        object? input = null,
        string? initialState = null,
        ForkBranchStart? forkBranch = null);

    /// <summary>
    /// 待機中 Wait ノードを指定イベントで再開する（ランタイム正本）。
    /// </summary>
    /// <param name="executionId">実行インスタンス ID。</param>
    /// <param name="nodeId">待機中 Wait ノード ID。</param>
    /// <param name="eventName">発生させるイベント名（WaitEventRouteTable のキー）。</param>
    /// <exception cref="InvalidOperationException">実行・ノード・イベントが不正なとき。</exception>
    void ResumeWaitNode(string executionId, string nodeId, string eventName);

    /// <summary>
    /// 非推奨シム。アクティブな Wait がちょうど 1 ノードかつそのイベントが 1 件のときのみ
    /// <see cref="ResumeWaitNode"/> に委譲する。
    /// </summary>
    /// <param name="executionId">実行 ID（Engine 内のキー）。</param>
    /// <param name="eventName">発生させるイベント名。</param>
    void PublishEvent(string executionId, string eventName);

    /// <summary>
    /// <see cref="PublishEvent(string, string)"/> と同様にイベントを発行するが、同一インスタンス内で
    /// <paramref name="clientEventId"/> が既に処理済みのときは発行せず <see cref="ApplyResult.AlreadyApplied"/> を返す。
    /// </summary>
    /// <param name="executionId">実行 ID（Engine 内のキー）。</param>
    /// <param name="eventName">発生させるイベント名。</param>
    /// <param name="clientEventId">クライアントイベント ID。同じ Execution 内で同じ値の再適用は何もしない。</param>
    /// <returns>発行したら <see cref="ApplyResult.Applied"/>。<paramref name="clientEventId"/> が処理済みなら <see cref="ApplyResult.AlreadyApplied"/>。Execution が無いときも <see cref="ApplyResult.Applied"/>（何もしない）。</returns>
    ApplyResult PublishEvent(string executionId, string eventName, Guid clientEventId);

    /// <summary>実行インスタンスに協調的キャンセルをリクエストします。エンジンは強制終了しません。</summary>
    /// <param name="executionId">実行 ID（Engine 内のキー）。</param>
    /// <returns>キャンセルの要求を記録すると完了するタスク。Execution が無ければ何もしない。</returns>
    Task CancelAsync(string executionId);

    /// <summary>
    /// <see cref="CancelAsync(string)"/> と同様に協調的キャンセルを行うが、同一 <paramref name="clientEventId"/> の再呼び出しは No-Op となる。
    /// </summary>
    /// <param name="executionId">実行 ID（Engine 内のキー）。</param>
    /// <param name="clientEventId">クライアントイベント ID。同じ Execution 内で同じ値の再適用は何もしない。</param>
    /// <returns>要求を記録したら <see cref="ApplyResult.Applied"/>。<paramref name="clientEventId"/> が処理済みなら <see cref="ApplyResult.AlreadyApplied"/>。Execution が無いときも <see cref="ApplyResult.Applied"/>（何もしない）。</returns>
    Task<ApplyResult> CancelAsync(string executionId, Guid clientEventId);

    /// <summary>実行インスタンスの現在のスナップショットを取得します。</summary>
    /// <param name="executionId">実行 ID（Engine 内のキー）。</param>
    /// <returns>スナップショット。Execution が無ければ <see langword="null"/>。</returns>
    ExecutionSnapshot? GetSnapshot(string executionId);

    /// <summary>実行グラフを JSON としてエクスポートします（デバッグ・可視化用）。</summary>
    /// <param name="executionId">実行 ID（Engine 内のキー）。</param>
    /// <returns>実行グラフの JSON。Execution が無ければ <c>{}</c>。</returns>
    string ExportExecutionGraph(string executionId);

    /// <summary>
    /// ノード完了（通常ステート / Join 合成ノード）通知ハンドラを登録または解除します。
    /// 引数は実行インスタンス ID です。
    /// </summary>
    /// <remarks>
    /// 直近の登録で上書きされます。<paramref name="handler"/> に <c>null</c> を渡すと解除します。
    /// </remarks>
    /// <param name="handler">登録するハンドラ。null なら解除する。</param>
    void SetNodeCompletedHandler(Func<string, Task>? handler);

    /// <summary>
    /// Wait 登録直後の suspend 通知ハンドラを登録または解除します。
    /// 引数は (executionId, nodeId) です。ホストが checkpoint 保存と Unload に使います。
    /// </summary>
    /// <remarks>単体 DLL 利用時は未登録のままでよい（メモリ常駐）。</remarks>
    /// <param name="handler">登録するハンドラ。null なら解除する。</param>
    void SetSuspendHandler(Func<string, string, Task>? handler);

    /// <summary>
    /// Fork 到達時の物理子展開ハンドラを登録または解除します。
    /// </summary>
    /// <remarks>
    /// <para>登録時は論理 Fork（同一インスタンス上の分岐 Schedule）を行わず、ハンドラのみ呼び出す。</para>
    /// <para>未登録時は従来どおり論理 Fork する（スタンドアロン Engine）。</para>
    /// <para>
    /// 登録時、分岐子が Join 状態へ遷移しようとした場合は親が集約するため、
    /// 子インスタンスは当該 output で <c>MarkCompleted</c> する。
    /// </para>
    /// </remarks>
    /// <param name="handler">登録するハンドラ。null なら解除する。</param>
    void SetForkExpansionHandler(Func<ForkExpansionEvent, Task>? handler);

    /// <summary>
    /// Hosted 物理子の完了事実を親 JoinTracker へ反映し、充足していれば Join 状態を実行する。
    /// </summary>
    /// <param name="executionId">親実行インスタンス ID（ロード済みであること）。</param>
    /// <param name="joinStateName">充足させる Join 状態名。</param>
    /// <param name="branchOutputs">分岐先頭状態名 → 子終端 output。</param>
    /// <param name="contextMerges">
    /// 親 Context へ投影する子 Context 断片（適用順。省略可）。
    /// </param>
    /// <remarks>
    /// <para>既に同一 Join を開始済みなら no-op。</para>
    /// <para>Host が <c>execution_branches</c> で充足を確認したあとに呼び出す。</para>
    /// <para><paramref name="contextMerges"/> は Join 実行前に適用し、後続状態の <c>$.states</c> / <c>$.vars</c> 解決に使う。</para>
    /// </remarks>
    void CompletePhysicalJoin(
        string executionId,
        string joinStateName,
        IReadOnlyDictionary<string, object?> branchOutputs,
        IReadOnlyList<PhysicalJoinContextFragment>? contextMerges = null);

    /// <summary>再開可能なランタイム状態をエクスポートする。</summary>
    /// <param name="executionId">実行インスタンス ID。</param>
    /// <returns>チェックポイント。未ロードなら null。</returns>
    ExecutionRuntimeCheckpoint? ExportCheckpoint(string executionId);

    /// <summary>
    /// チェックポイントから実行を復元し、未完了 Wait の継続と完了フロンティア遷移を再開する。
    /// </summary>
    /// <param name="definition">チェックポイントの定義名と一致するコンパイル済み定義。</param>
    /// <param name="checkpoint">保存済みチェックポイント。</param>
    /// <remarks>
    /// <para>未完了 Wait は待ち直し。完了済みで出辺のないノードは <c>ProcessFact</c> 相当で次状態へ進む
    /// （ステップ完了時点の checkpoint からの recovery 用）。</para>
    /// </remarks>
    void ImportCheckpoint(CompiledWorkflowDefinition definition, ExecutionRuntimeCheckpoint checkpoint);

    /// <summary>
    /// 実行をメモリから除去する。進行中 Wait は <see cref="ExecutionUnloadException"/> で打ち切る（ノードは未完了のまま）。
    /// </summary>
    /// <param name="executionId">実行インスタンス ID。</param>
    /// <returns>除去できたとき true。</returns>
    bool Unload(string executionId);
}
