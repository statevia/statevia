namespace Statevia.Core.Engine.Abstractions;

/// <summary>
/// 定義駆動型実行エンジンのメインインターフェース。
/// 事実駆動型 FSM に基づき、コンパイル済みワークフロー定義を実行します。
/// </summary>
public interface IExecutionEngine
{
    /// <summary>
    /// コンパイル済み定義から実行を受け付け（<see cref="Create"/>）、すぐ始め（<see cref="Run"/>）、execution ID を返します。
    /// executionId を指定した場合はその ID を使用し、null の場合はエンジンが生成します。
    /// </summary>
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
    /// 実行を受け付ける。受け付け済み（<see cref="ExecutionPhase.Created"/>）の Checkpoint を返し、Action は何も発行しない。
    /// </summary>
    /// <remarks>
    /// <para>Checkpoint は先頭の State と入力（<see cref="ExecutionRuntimeCheckpoint.Start"/>）を持つ。ノードは無く、<c>checkpointSeq</c> は 0。</para>
    /// <para><see cref="Run"/> を呼ぶまで何も始まらない。Host は、この Checkpoint を保存してから Run を呼べる。</para>
    /// </remarks>
    /// <param name="definition">コンパイル済みワークフロー定義。</param>
    /// <param name="executionId">使用する実行インスタンス ID。省略時はエンジンが生成する。</param>
    /// <param name="input">開始 input（省略時は <c>null</c>）。</param>
    /// <param name="initialState">開始状態名。省略時は <see cref="CompiledWorkflowDefinition.InitialState"/>。</param>
    /// <param name="forkBranch">Hosted Fork の枝として開始するときの指定。<see cref="Start"/> と同じ。</param>
    /// <returns>受け付け済みの Checkpoint。</returns>
    /// <exception cref="ArgumentException">開始の input が深すぎて、実行の記録に残せないとき（58 段まで）。</exception>
    ExecutionRuntimeCheckpoint Create(
        CompiledWorkflowDefinition definition,
        string? executionId = null,
        object? input = null,
        string? initialState = null,
        ForkBranchStart? forkBranch = null);

    /// <summary>
    /// 受け付け済み、または復元した実行を進め始める。実行ごとに 1 回だけ呼べる。
    /// </summary>
    /// <remarks>
    /// <para>受け付け済み（<see cref="Create"/>）なら、先頭の State のステップから始める。</para>
    /// <para>Action は呼び出し元のスタックでは呼ばず、スレッドプールに積んで呼ぶ。同期で完了する Action でも、その完了を待たずに戻りうる。Fork の枝が完了する順は決まらない。</para>
    /// <para>復元（<see cref="Restore"/>）の後なら、発行済みで Fact の無いノードを、同じ入力と冪等キーで再発行する（配送回数を 1 増やした Checkpoint を渡してから呼ぶ）。
    /// 待機のノードは Waiting のまま（イベントを受けたときに進む）。遷移と入力は評価し直さない。</para>
    /// <para>Restore の後、Run の前に <see cref="CancelAsync(string)"/> を渡すと、発行済みと待機のノードは Cancelled になり、再発行されない。</para>
    /// <para>配送ポリシーが <see cref="ActionDeliveryPolicy.NoRedeliver"/> の発行済みのノードは、呼ばずに Failed（<see cref="CheckpointFailureCodes.ActionOutcomeUnknown"/>）にして、実行を Failed で終える。</para>
    /// </remarks>
    /// <param name="executionId">実行インスタンス ID。</param>
    /// <param name="deliveryPolicy">State 名から配送ポリシーを返す関数。省略時は、すべて <see cref="ActionDeliveryPolicy.Redeliver"/>。</param>
    /// <exception cref="InvalidOperationException">実行が載っていない、またはすでに Run を始めているとき。</exception>
    void Run(string executionId, Func<string, ActionDeliveryPolicy>? deliveryPolicy = null);

    /// <summary>
    /// 休止する。新しい Action を呼ぶのを止め、呼び出し中の Action がすべて戻り、反映したステップが保存されるのを待つ。
    /// </summary>
    /// <remarks>
    /// <para>止めた後のステップは Checkpoint に記録するが、次の Action は呼ばない（発行済みのノードは、Restore の後の Run が再発行する）。</para>
    /// <para>期限は <paramref name="cancellationToken"/> で受ける。期限を過ぎて完了しなければ <see cref="OperationCanceledException"/> になり、Host が <see cref="Abort"/> する。</para>
    /// <para>休止が完了した実行は <see cref="Unload"/> できる。</para>
    /// <para>Checkpoint の渡し先（<see cref="ICheckpointSink.AcceptAsync"/>）の中で完了を待ってはならない。休止は、その受け取りが終わるのを待つ。</para>
    /// </remarks>
    /// <param name="executionId">実行インスタンス ID。</param>
    /// <param name="cancellationToken">休止を待つ期限。</param>
    /// <returns>呼び出し中の Action がすべて戻り、反映したステップの受け渡しが終わったら完了するタスク。</returns>
    /// <exception cref="InvalidOperationException">実行が載っていないとき。</exception>
    Task ParkAsync(string executionId, CancellationToken cancellationToken = default);

    /// <summary>再開を待っている Wait が 1 つでもあるか。</summary>
    /// <remarks>定期的に確かめる用途のため、Checkpoint を組み立てずに答える。Wait の中身は <see cref="ExportCheckpoint"/> で読む。</remarks>
    /// <param name="executionId">実行インスタンス ID。</param>
    /// <returns>載っている実行に未完了の Wait があれば <see langword="true"/>。載っていないか終端なら <see langword="false"/>。</returns>
    bool HasPendingWait(string executionId);

    /// <summary>呼び出し中の Action と、反映・保存の途中のステップが、すべて終わるのを待つ。新しい Action を呼ぶのは止めない。</summary>
    /// <remarks>取り消しに応じない Action があると終わらないので、期限は <paramref name="cancellationToken"/> で受ける。</remarks>
    /// <param name="executionId">実行インスタンス ID。載っていなければ待たない。</param>
    /// <param name="cancellationToken">待つ期限。</param>
    /// <returns>すべて終わったら完了するタスク。</returns>
    Task WaitForIdleAsync(string executionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 実行が、外からの働きかけ無しには進まなくなるのを待つ。Host が、載せた実行を記録して手放す時機を知るために使う。
    /// </summary>
    /// <remarks>
    /// <para>待ちが解けるのは次のどれか。待ち始めより先に起きていれば、すぐ戻る。</para>
    /// <para>1. 載っていない、打ち切った、Unload した。2. 終端に着き、反映したステップの受け渡しが終わった（取り消しに応じない Action は待たない）。
    /// 3. 呼び出し中の Action・途中のステップ・処理中の通知（Fork の展開のハンドラ）がどれも無い（待機・合流待ち）。</para>
    /// <para>戻った後に、ほかの処理が再開や Cancel を渡すと、また進みうる。状態は呼び出し側が読み直す。</para>
    /// <para>Checkpoint の渡し先と通知のハンドラの中で完了を待ってはならない。</para>
    /// </remarks>
    /// <param name="executionId">実行インスタンス ID。</param>
    /// <param name="cancellationToken">待ちの取り消し。</param>
    /// <returns>進むものが無くなったら完了するタスク。</returns>
    Task WaitForSettledAsync(string executionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Host の都合で実行を打ち切る。呼び出し中の Action へ取り消しを伝え、以後の Fact は捨てる。
    /// </summary>
    /// <remarks>
    /// 実行は終端にならず、Checkpoint は最後に渡した値のまま（Cancel や Failed ではない）。打ち切った実行は <see cref="Unload"/> できる。
    /// 利用者の取り消し（<see cref="CancelAsync(string)"/>）とは別の概念。実行が載っていなければ何もしない。
    /// </remarks>
    /// <param name="executionId">実行インスタンス ID。</param>
    void Abort(string executionId);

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
    /// ステップごとの Checkpoint の渡し先を登録または解除する。
    /// </summary>
    /// <remarks>
    /// <para>登録すると、ステップ（開始・Action の結果・イベントの受け付け・合流・Cancel）を反映するたびに Checkpoint を渡し、
    /// 受け取りが成功してから次の Action を呼ぶ。失敗したら次の Action を呼ばない。</para>
    /// <para>未登録なら、保存を待たずに進む（Engine 単体の構成）。直近の登録で上書きする。</para>
    /// </remarks>
    /// <param name="sink">渡し先。null なら解除する。</param>
    void SetCheckpointSink(ICheckpointSink? sink);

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
    /// チェックポイントを検証して、実行を復元する。Action も、待機の待ち直しも、遷移の再開も、何も発行しない。
    /// </summary>
    /// <remarks>
    /// <para>復元した実行は、<see cref="Run"/> を呼ぶまで進まない。その前に <see cref="CancelAsync(string)"/> を渡せる。</para>
    /// <para>検証は、形式の版・実行 ID・定義の名前と GraphHash・不変条件（ステップの境目であること）。満たさなければ
    /// <see cref="CheckpointInvalidException"/>（恒久）、形式の版がこの Engine より新しければ <see cref="CheckpointVersionNewerException"/>（一時）。</para>
    /// </remarks>
    /// <param name="executionId">復元しようとしている実行の ID。チェックポイントの中の ID と違えば拒否する（別の実行の取り違え）。</param>
    /// <param name="definition">チェックポイントの定義名と一致するコンパイル済み定義。</param>
    /// <param name="checkpoint">保存済みチェックポイント。</param>
    /// <exception cref="CheckpointInvalidException">再試行しても直らない理由（取り違え・古い版・不変条件の違反）で拒否したとき。</exception>
    /// <exception cref="CheckpointVersionNewerException">形式の版がこの Engine より新しいとき。</exception>
    void Restore(string executionId, CompiledWorkflowDefinition definition, ExecutionRuntimeCheckpoint checkpoint);

    /// <summary>
    /// 実行をメモリから除去する。休止（<see cref="ParkAsync"/> の完了、または発行済みが 0 で待機か Join 待ちだけが残る）・打ち切り（<see cref="Abort"/>）・終端のときだけ許す。
    /// </summary>
    /// <remarks>
    /// 呼び出し中の Action は <see cref="ExecutionUnloadException"/> で打ち切る（ノードは未完了のまま。待機のノードは Waiting のまま Checkpoint に残る）。
    /// </remarks>
    /// <param name="executionId">実行インスタンス ID。</param>
    /// <returns>除去できたとき true。実行が載っていなければ false。</returns>
    /// <exception cref="InvalidOperationException">休止でも打ち切りでも終端でもない実行のとき。</exception>
    bool Unload(string executionId);

    /// <summary>
    /// 実行が休止（発行済みが 0 で、待機か Join 待ちだけが残る）していれば、メモリから除去する。
    /// </summary>
    /// <remarks>
    /// <para>進行中のステップと発行済みのノードが無いことの確認と、手放したことの記録を、ステップの反映と同じ排他の中で行う。
    /// 呼び出しと重なった再開は、先に反映されて除去を止めるか、除去された後として <see cref="ResumeWaitNode"/> の例外になり、黙って失われない。</para>
    /// <para>待機に着いた枝の隣で、ほかの枝の Action が動いている実行は除去しない。</para>
    /// </remarks>
    /// <param name="executionId">実行インスタンス ID。</param>
    /// <returns>除去したか、除去しなかった理由。実行が載っていなければ <see cref="ParkedUnloadResult.Unloaded"/>。</returns>
    ParkedUnloadResult TryUnloadParked(string executionId);
}
