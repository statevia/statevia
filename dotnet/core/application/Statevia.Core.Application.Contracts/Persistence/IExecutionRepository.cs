namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>executions / execution_graph_snapshots 永続化。</summary>
public interface IExecutionRepository
{
    /// <summary>テナントと Execution ID で Execution の投影を取得する。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="tenantId">テナントの内部 ID（<c>tenants.tenant_id</c>）。</param>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>Execution の投影。無ければ <see langword="null"/>。</returns>
    Task<ExecutionRow?> GetByIdAsync(ICoreUnitOfWork uow, Guid tenantId, Guid executionId, CancellationToken ct);

    /// <summary>Execution ID だけで Execution の投影を取得する。テナントのクエリフィルタは使わない。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>Execution の投影。無ければ <see langword="null"/>。</returns>
    Task<ExecutionRow?> GetByExecutionIdAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct);

    /// <summary>呼び出し元 Principal が Reader 以上の定義 Project に属する実行だけをページングする。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="tenantId">テナントの内部 ID（<c>tenants.tenant_id</c>）。</param>
    /// <param name="principalId">Principal ID。</param>
    /// <param name="query">ページングと絞り込みの条件。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>絞り込み後の総件数と、ページ内の Execution と表示用 ID と待機中かどうか。</returns>
    /// <remarks>待機中は、自身または子孫の物理子 Execution が <c>EventWait</c> / <c>CallbackWait</c> を持つ <c>Running</c> の実行。</remarks>
    Task<(int TotalCount, List<(ExecutionRow Execution, string? DisplayId, bool Waiting)> Items)> ListWithDisplayIdsPageAsync(
        ICoreUnitOfWork uow,
        Guid tenantId,
        Guid principalId,
        ExecutionListPageQuery query,
        CancellationToken ct);

    /// <summary>Execution の投影と実行グラフのスナップショットをユニットオブワークに追加する。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="execution">追加する Execution の投影。</param>
    /// <param name="snapshot">追加する実行グラフのスナップショット。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>追加が終わると完了するタスク。</returns>
    Task AddExecutionAndSnapshotAsync(
        ICoreUnitOfWork uow,
        ExecutionRow execution,
        ExecutionGraphSnapshotRow snapshot,
        CancellationToken ct);

    /// <summary>Execution の実行グラフのスナップショットを取得する。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>スナップショット。無ければ <see langword="null"/>。</returns>
    Task<ExecutionGraphSnapshotRow?> GetSnapshotByExecutionIdAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct);

    /// <summary>
    /// 実行行の status だけを返す。行が無ければ null。
    /// </summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>投影 status。行が無ければ null。</returns>
    /// <remarks>テナントフィルタは外さない。グラフ JSON は読まない。</remarks>
    Task<string?> TryGetExecutionStatusByExecutionIdAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct);

    /// <summary>executions の status を更新し、graph JSON が変わったときだけ snapshot を書く。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="status">投影 status。</param>
    /// <param name="graphJson">実行グラフ JSON。未変化なら snapshot UPDATE しない。</param>
    /// <param name="source">グラフを作った所有のセッション。所有を持たない経路は null で、グラフの新旧を確かめずに書く。</param>
    /// <param name="ct">キャンセル。</param>
    /// <remarks>
    /// <para><c>Running</c> のグラフは、新しい世代のグラフがあるか、<paramref name="source"/> の連番より新しい保存が反映済みなら書かない。
    /// 終端のグラフは、その実行の最後の姿なので連番を見ずに書く（所有は、終端の前の確かめが見る）。</para>
    /// <para>終端 status を <c>Running</c> に戻さない。戻さなかったときは graph も書かず、<see cref="ExecutionProjectionWriteResult.AlreadyTerminal"/> を返す。
    /// 遅れた persist がキューの Completed を上書きするのを防ぐ。並行するトランザクションのあいだでも成り立つように、
    /// 判定は status の UPDATE の条件として行う（先に読んで判定しない）。</para>
    /// <para><see cref="ExecutionProjectionWriteResult.AlreadyTerminal"/> のとき、呼び出し側は待機の同期と Checkpoint の保存・削除もしない。終わった実行に待機や Checkpoint を残さないため。</para>
    /// <para><c>cancel_requested</c> は「Cancel を受け付けたか、<c>Cancelled</c> で終わった」を表し、一度 true にしたら戻さない。
    /// このメソッドは <c>Cancelled</c> を書くときだけ true にし、ほかの status では変えない。</para>
    /// </remarks>
    /// <returns>何を書いたか。</returns>
    Task<ExecutionProjectionWriteResult> UpdateExecutionAndSnapshotAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        string status,
        string graphJson,
        ExecutionGraphSource? source,
        CancellationToken ct);

    /// <summary>
    /// 終端でなく Cancel も受け付けていない実行の行を、参加中のトランザクションでロックする（値を変えない条件つき UPDATE）。
    /// </summary>
    /// <remarks>
    /// 読んでから書く判定にすると、READ COMMITTED では判定のあとにコミットした Cancel の受け付け（<c>cancel_requested=true</c>）や終端を、
    /// 後の書き込みが上書きする。条件を UPDATE に含めると、PostgreSQL は行ロックを待ったあと最新の行で条件を評価し直し、
    /// 以降はコミットまで同じ行への書き込みを待たせる。プロセスの停止で中断した実行を Failed にする前に使う。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>ロックできた（終端でなく Cancel も受け付けていない）とき <see langword="true"/>。</returns>
    Task<bool> TryLockActiveUncancelledAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct);

    /// <summary>
    /// 終端でない実行行を、参加中のトランザクションでロックする（値を変えない条件つき UPDATE）。Cancel を受け付け済みでもロックする。
    /// </summary>
    /// <remarks>
    /// 開始前の実行を Cancelled にする前に使い、判定のあとに終端になった実行を上書きしない。Cancel の受け付けは <c>cancel_requested=true</c> を
    /// 先に書くので、<see cref="TryLockActiveUncancelledAsync"/> と違って Cancel の受け付けを条件にしない。
    /// 条件を UPDATE に含める理由と、コミットまで同じ行への書き込みを待たせることは <see cref="TryLockActiveUncancelledAsync"/> と同じ。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>ロックできた（終端でない）とき <see langword="true"/>。行が無いか終端なら <see langword="false"/>。</returns>
    Task<bool> TryLockActiveAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct);

    /// <summary>
    /// 実行の行を状態にかかわらず参加中のトランザクションでロックし（値を変えない UPDATE）、ロックの後の状態を返す。
    /// </summary>
    /// <remarks>
    /// 終端を書く前の確かめの最初に使う。終端の行もロックするのは、後でグラフを書くときに、所有の行 → <c>executions</c> の逆順のロックにならないようにするため。
    /// Serializable のトランザクションで、ほかのトランザクションが先に同じ行を更新してコミットしていれば、直列化の失敗になり、確かめからやり直せる。
    /// テナント query filter は無視する（<see cref="TryLockActiveAsync"/> と同じ）。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>ロックした行の投影 status。行が無ければ <see langword="null"/>。</returns>
    Task<string?> LockAndGetStatusAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct);

    /// <summary>実行の状態だけを終端にする。グラフは書かない。</summary>
    /// <remarks>
    /// 終端の記録で使う。グラフは、同じトランザクションで保存した終端の Checkpoint から投影が書く。
    /// 終端を書いてよいかは見ないので、先に終端の前の確かめ（<see cref="LockAndGetStatusAsync"/> を使うもの）をする。
    /// テナント query filter は無視する（<see cref="TryLockActiveAsync"/> と同じ）。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="status">書く終端の投影 status。<c>Cancelled</c> なら <c>cancel_requested</c> も立てる。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>書き込みが終わると完了するタスク。</returns>
    Task WriteTerminalStatusAsync(ICoreUnitOfWork uow, Guid executionId, string status, CancellationToken ct);

    /// <summary>
    /// Cancel を受け付けたことを示すフラグ（<c>cancel_requested</c>）を実行に立てる。status と実行グラフは書かない。
    /// </summary>
    /// <remarks>
    /// <para>HTTP の Cancel の受け付けに使う。実行の状態を変えるのは、後で Cancel の work item を処理する Worker である。
    /// 受け付けが status や実行グラフを読んで書き戻すと、その間に Worker が書いた終端を <c>Running</c> に戻しうるので、ここでは触れない。</para>
    /// <para>終端の実行にもフラグを立てる。行が無ければ何もしない。</para>
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>更新が終わると完了するタスク。</returns>
    Task MarkCancelRequestedAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct);

    /// <summary>載荷済みのまま試行上限に達したことを示すフラグ <c>restart_lost</c> を立てる。status は変えない。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>更新が終わると完了するタスク。</returns>
    Task MarkRestartLostAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct) =>
        Task.CompletedTask;
}
