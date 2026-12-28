using Statevia.Core.Application.Contracts.Persistence;
using Statevia.Core.Engine.Abstractions;

namespace Statevia.Core.Application.Contracts.Services;

/// <summary>
/// 実行インスタンスのユースケース（開始・一覧・取得・イベント・投影更新など）。
/// </summary>
public interface IExecutionService
{
    /// <summary>実行を開始し、表示用 ID 付きの応答を返す。</summary>
    /// <param name="request">開始の要求。</param>
    /// <param name="idempotencyKey">冪等キー。null なら冪等にしない。</param>
    /// <param name="requestContext">HTTP / Worker の要求の文脈。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>開始した Execution を返すタスク。</returns>
    Task<ExecutionResponse> StartAsync(
        StartExecutionRequest request,
        string? idempotencyKey,
        CommandRequestContext requestContext,
        CancellationToken ct);

    /// <summary>
    /// 受理済み実行の Start work item を同一プロセスで実行する（Worker 用）。
    /// </summary>
    /// <param name="executionId">受理済み実行 ID。</param>
    /// <param name="request">開始リクエスト。</param>
    /// <param name="forkBranch">Hosted Fork の枝の開始のときの指定。通常の開始では null。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>開始した Execution を返すタスク。</returns>
    Task<ExecutionResponse> ExecuteQueuedStartAsync(
        Guid executionId,
        StartExecutionRequest request,
        ForkBranchStartPayload? forkBranch,
        CancellationToken ct);

    /// <summary>
    /// Engine 載荷前の恒久失敗として投影を Failed にする。すでに終端なら status は変えない。
    /// </summary>
    /// <remarks>Worker が所有を取った後にだけ呼ぶ。このプロセスが実行の所有を持っていないか失っていれば、何も書かずに <see cref="ExecutionOwnershipLostException"/> を投げる。
    /// 呼び出し元の Worker は work item を Complete せず、失敗に数えずに戻す。</remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>更新完了を表すタスク。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有を失っていたとき。</exception>
    Task MarkUnstartedPermanentFailureAsync(Guid executionId, CancellationToken ct) =>
        Task.CompletedTask;

    /// <summary>
    /// 未分類例外の試行上限。載荷済みなら Failed にせず checkpoint を残し <c>restartLost</c> を付ける。
    /// 未載荷なら <see cref="MarkUnstartedPermanentFailureAsync"/> と同じ。
    /// </summary>
    /// <remarks>所有の扱いは <see cref="MarkUnstartedPermanentFailureAsync"/> と同じ。</remarks>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>更新完了を表すタスク。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有を失っていたとき。</exception>
    Task MarkUnclassifiedAttemptLimitAsync(Guid executionId, CancellationToken ct) =>
        Task.CompletedTask;

    /// <summary>
    /// ページング一覧を返す。クエリの status・definitionId・name 等で絞り込む。
    /// </summary>
    /// <param name="query">ページングと絞り込みの条件。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>Execution のページを返すタスク。</returns>
    Task<PagedResult<ExecutionResponse>> ListPagedAsync(
        ExecutionListPageQuery query,
        CancellationToken ct);

    /// <summary>ルートの実行の件数を、状態ごと・待機中・要対応で返す。範囲は一覧と同じ。</summary>
    /// <param name="filter">絞り込み（状態・待機・要対応では絞らない）。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>件数を返すタスク。</returns>
    Task<ExecutionCountsResponse> CountAsync(
        ExecutionCountFilter filter,
        CancellationToken ct);

    /// <summary>単一取得（一覧 <see cref="ExecutionResponse"/> と同一形。UI の ExecutionDTO 向け）。</summary>
    /// <param name="idOrUuid">表示用 ID または UUID の文字列。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>Execution を返すタスク。</returns>
    Task<ExecutionResponse> GetExecutionResponseAsync(string idOrUuid, CancellationToken ct);

    /// <summary>指定 execution がテナントに存在することを検証する（存在しなければ例外）。</summary>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>存在を確かめ終わると完了するタスク。</returns>
    Task EnsureExecutionExistsAsync(Guid executionId, CancellationToken ct);

    /// <summary>投影済み実行グラフ JSON を返す。</summary>
    /// <param name="idOrUuid">表示用 ID または UUID の文字列。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>実行グラフの JSON を返すタスク。</returns>
    Task<string> GetGraphJsonAsync(string idOrUuid, CancellationToken ct);

    /// <summary>
    /// 未完了 Wait の再開キー一覧を返す。正本は graph スナップショット（Hosted 親は GET 時合成後）。
    /// </summary>
    /// <param name="idOrUuid">表示 ID または UUID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>Wait 一覧。0 件でも空配列。</returns>
    Task<ExecutionWaitsResponse> GetExecutionWaitsAsync(string idOrUuid, CancellationToken ct);

    /// <summary>スナップショット行からグラフ JSON を取得する。無ければ <see langword="null"/>。</summary>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>実行グラフの JSON を返すタスク。無ければ <see langword="null"/>。</returns>
    Task<string?> TryGetSnapshotGraphJsonByExecutionIdAsync(Guid executionId, CancellationToken ct);

    /// <summary>実行の状態と、グラフの更新時刻と、グラフが追いついているかを返す。グラフの JSON は読まない。</summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>投影の進み。実行かグラフの行が無ければ null。</returns>
    /// <remarks>SSE が、送るかどうかと閉じるかどうかを決めるために使う。</remarks>
    Task<ExecutionGraphProgress?> TryGetGraphProgressByExecutionIdAsync(Guid executionId, CancellationToken ct) =>
        throw new NotSupportedException();

    /// <summary>
    /// 実行行の status だけを返す。行が無ければ null。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>投影 status。行が無ければ null。</returns>
    Task<string?> TryGetExecutionStatusByExecutionIdAsync(Guid executionId, CancellationToken ct) =>
        throw new NotSupportedException();

    /// <summary>現在の実行ビュー（UI 向け DTO）を返す。</summary>
    /// <param name="idOrUuid">表示用 ID または UUID の文字列。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>実行ビューを返すタスク。</returns>
    Task<ExecutionViewDto> GetExecutionViewAsync(string idOrUuid, CancellationToken ct);

    /// <summary>指定シーケンス時点に近い実行ビューを返す（リプレイ近似）。</summary>
    /// <param name="idOrUuid">表示用 ID または UUID の文字列。</param>
    /// <param name="atSeq">再現する時点の seq。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>実行ビューを返すタスク。</returns>
    Task<ExecutionViewDto> GetExecutionViewAtSeqAsync(string idOrUuid, long atSeq, CancellationToken ct);

    /// <summary>event_store 由来のタイムラインイベントを返す。</summary>
    /// <param name="idOrUuid">表示用 ID または UUID の文字列。</param>
    /// <param name="afterSeq">この seq より後のイベントを返す。0 以上。</param>
    /// <param name="limit">返す件数の上限。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>タイムラインのイベントを返すタスク。</returns>
    Task<ExecutionEventsResponseDto> ListEventsAsync(string idOrUuid, long afterSeq, int limit, CancellationToken ct);

    /// <summary>Wait ノードを <paramref name="resumeKey"/> で再開する。</summary>
    /// <remarks>
    /// HTTP の文脈では受け付けだけを行う: 永続化した待機と照合し、<c>Resume</c>（<c>mode=event</c>）の work item を積んで戻る。照合できなければ 422。
    /// Worker の文脈では Engine に適用する。適用の直前に待機がもう無ければ、何もせずに戻る。
    /// </remarks>
    /// <param name="idOrUuid">表示用 ID または UUID の文字列。</param>
    /// <param name="nodeId">ノード ID。</param>
    /// <param name="resumeKey">再開に使うイベント名。null ならノードの待機から決める。</param>
    /// <param name="idempotencyKey">冪等キー。null なら冪等にしない。</param>
    /// <param name="requestContext">HTTP / Worker の要求の文脈。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>再開の受け付けが終わると完了するタスク。</returns>
    Task ResumeNodeAsync(
        string idOrUuid,
        string nodeId,
        string? resumeKey,
        string? idempotencyKey,
        CommandRequestContext requestContext,
        CancellationToken ct);

    /// <summary>
    /// 所有喪失後の継続再開（checkpoint hydrate）。Wait イベントは消費しない。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="requestContext">コマンド文脈（Worker 等）。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>復旧が終わると完了するタスク。</returns>
    Task RecoverExecutionAsync(
        Guid executionId,
        CommandRequestContext requestContext,
        CancellationToken ct);

    /// <summary>実行をキャンセル要求状態にし、エンジンへ伝播する。</summary>
    /// <param name="idOrUuid">表示用 ID または UUID の文字列。</param>
    /// <param name="idempotencyKey">冪等キー。null なら冪等にしない。</param>
    /// <param name="requestContext">HTTP / Worker の要求の文脈。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>キャンセルの受け付けが終わると完了するタスク。</returns>
    Task CancelAsync(
        string idOrUuid,
        string? idempotencyKey,
        CommandRequestContext requestContext,
        CancellationToken ct);

    /// <summary>イベント送信（非推奨の互換の経路）を受け付ける。</summary>
    /// <remarks>
    /// アクティブな待機がちょうど 1 つで、許可イベントがちょうど 1 つで、名前が一致するときだけ、その待機への <c>Resume</c> の work item を積む。
    /// それ以外は 422。終端済みの実行には何もしない。Engine は載せない（適用は Worker）。
    /// </remarks>
    /// <param name="idOrUuid">表示用 ID または UUID の文字列。</param>
    /// <param name="eventName">発行するイベント名。</param>
    /// <param name="idempotencyKey">冪等キー。null なら冪等にしない。</param>
    /// <param name="requestContext">HTTP / Worker の要求の文脈。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>イベントの受け付けが終わると完了するタスク。</returns>
    Task PublishEventAsync(
        string idOrUuid,
        string eventName,
        string? idempotencyKey,
        CommandRequestContext requestContext,
        CancellationToken ct);

    /// <summary>
    /// 投影（executions / execution_graph_snapshots）を更新する。
    /// </summary>
    /// <remarks>実行が Engine に載っていれば Engine の現在の状態から、載っていなければ保存済みの Checkpoint から作る。Checkpoint から作るときはグラフだけを書く。</remarks>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>投影の更新が終わると完了するタスク。</returns>
    Task UpdateProjectionAsync(Guid executionId, CancellationToken ct);

    /// <summary>
    /// Wait 登録直後の suspend 通知。チェックポイントを保存してエンジンから Unload する。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="nodeId">登録された Wait ノード ID（ログ用）。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>保存と Unload が終わると完了するタスク。</returns>
    Task PersistCheckpointAndUnloadAsync(Guid executionId, string nodeId, CancellationToken ct);

    /// <summary>
    /// Engine 実行 ID 文字列を正としてチェックポイントを保存し Unload する。
    /// </summary>
    /// <param name="engineExecutionId">Engine 辞書キー（Start 時に渡した文字列）。</param>
    /// <param name="nodeId">登録された Wait ノード ID（ログ用）。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>保存と Unload が終わると完了するタスク。</returns>
    Task PersistCheckpointAndUnloadByEngineIdAsync(
        string engineExecutionId,
        string nodeId,
        CancellationToken ct);

    /// <summary>
    /// ステップ完了時に、休止する断面なら checkpoint を保存する（Unload しない）。
    /// </summary>
    /// <param name="stepCheckpoint">Engine が渡したステップの Checkpoint。休止する断面かの判定に使う。保存するのは、書き込みの直前に取り直した断面。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>保存が終わると完了するタスク。</returns>
    Task PersistCheckpointKeepLoadedAsync(ExecutionRuntimeCheckpoint stepCheckpoint, CancellationToken ct);

    /// <summary>
    /// Worker セッションの所有を獲得しトラッカーへ登録する。
    /// </summary>
    /// <returns>獲得後の世代。失敗時は null。</returns>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="workerId">所有する Worker の ID。</param>
    /// <param name="leaseDuration">lease を延ばす長さ。</param>
    /// <param name="ct">キャンセル トークン。</param>
    Task<long?> BeginOwnedSessionAsync(
        Guid executionId,
        string workerId,
        TimeSpan leaseDuration,
        CancellationToken ct);

    /// <summary>所有 lease を延長する（世代一致）。</summary>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="leaseDuration">lease を延ばす長さ。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>延長できたら <see langword="true"/>。</returns>
    Task<bool> RenewOwnedSessionLeaseAsync(
        Guid executionId,
        TimeSpan leaseDuration,
        CancellationToken ct);

    /// <summary>所有を解放しトラッカーから削除する。</summary>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>解放が終わると完了するタスク。</returns>
    Task EndOwnedSessionAsync(Guid executionId, CancellationToken ct);

    /// <summary>
    /// lease 喪失時にローカル Engine を Unload しトラッカーを捨てる（DB 所有は触らない）。
    /// </summary>
    /// <param name="executionId">Execution ID。</param>
    /// <returns>放棄と Unload が終わると完了するタスク。</returns>
    Task AbandonLocalOwnedSessionAsync(Guid executionId);

    /// <summary>
    /// いまの所有で、ステップを保存できずに Engine を打ち切ったか。
    /// </summary>
    /// <remarks>
    /// true なら、実行は途中で止まっている。Worker は work item を終えず、所有も手放さずに、ローカルだけを捨てる
    /// （<see cref="AbandonLocalOwnedSessionAsync"/>）。lease が切れた後に、突然の停止と同じ経路で引き継がれる。
    /// </remarks>
    /// <param name="executionId">Execution ID。</param>
    /// <returns>打ち切っていれば <see langword="true"/>。</returns>
    bool HasStepSaveFailure(Guid executionId);

    /// <summary>
    /// ローカル Engine の Load が Wait Unload または終端になるまで待つ（Worker の 1 claim = 1 Load）。
    /// watchdog は付けない。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>ローカルの実行が終わると完了するタスク。</returns>
    Task AwaitLocalExecutionLoadAsync(Guid executionId, CancellationToken ct) =>
        AwaitLocalExecutionLoadAsync(executionId, Timeout.InfiniteTimeSpan, ct);

    /// <summary>
    /// AwaitLocal に無進捗 watchdog を付ける。非 Wait Running が無い状態が
    /// <paramref name="noProgressTimeout"/> を超えたら Unload して戻る（実行は Running のまま）。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="noProgressTimeout">無進捗の上限。<see cref="Timeout.InfiniteTimeSpan"/> なら watchdog しない。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>ローカルの実行が終わると完了するタスク。</returns>
    Task AwaitLocalExecutionLoadAsync(
        Guid executionId,
        TimeSpan noProgressTimeout,
        CancellationToken ct);
}
