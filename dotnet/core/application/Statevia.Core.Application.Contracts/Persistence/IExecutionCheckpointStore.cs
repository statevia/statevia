namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>
/// 実行ランタイムチェックポイントの文書ストア（キー = executionId）。
/// </summary>
/// <remarks>
/// <para>
/// Application は本ポートのみに依存する。実装は PostgreSQL テーブルでも、
/// MongoDB / DynamoDB 等のドキュメントストアでも差し替え可能とする。
/// </para>
/// <para>
/// 現行の Postgres 実装は物理テーブル <c>execution_runtime_checkpoints</c> を用いるが、
/// 契約上は RDB 行ではなく文書（document）として扱う。
/// 所有・fencing 更新は世代一致条件付き API を用いる。
/// </para>
/// <para>
/// 所有の獲得・lease の延長・世代付きの Checkpoint の保存・所有の解除は、条件の判定と書き込みを原子的に行い、
/// 同じ実行を 2 つの Worker が同時に獲得しても成功するのは 1 つだけになる。所有を失った Worker（古い世代）の書き込みは失敗する。
/// これらは SaveChanges を待たず、参加中のトランザクションの中ですぐに書き込む。
/// </para>
/// </remarks>
public interface IExecutionCheckpointStore
{
    /// <summary>実行 ID でチェックポイント文書を取得する。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>チェックポイント文書。無ければ <see langword="null"/>。</returns>
    Task<ExecutionCheckpointDocument?> GetByExecutionIdAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        CancellationToken ct);

    /// <summary>チェックポイント文書を削除する。</summary>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>削除が終わると完了するタスク。</returns>
    Task DeleteAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        CancellationToken ct);

    /// <summary>
    /// 所有を獲得し <see cref="ExecutionCheckpointDocument.OwnerGeneration"/> を +1 する。
    /// 文書が無ければ <paramref name="seed"/> で作成し、世代 1 で獲得する。
    /// 獲得できるのは、未所有・同じ Worker の再獲得・lease 切れのときだけ。他の Worker が lease 中なら失敗する。
    /// </summary>
    /// <returns>獲得後の世代と、その時点の保存の連番。失敗時は null。</returns>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="workerId">所有する Worker の ID。</param>
    /// <param name="leaseUntilUtc">lease の期限（UTC）。</param>
    /// <param name="seed">文書が無いときに作る初期文書。null なら作らない。</param>
    /// <param name="ct">キャンセル トークン。</param>
    Task<ExecutionOwnershipAcquisition?> TryAcquireOwnershipAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        string workerId,
        DateTime leaseUntilUtc,
        ExecutionCheckpointDocument? seed,
        CancellationToken ct);

    /// <summary>
    /// 世代一致時のみ所有の行をロックし、参加中のトランザクションの間、所有を持ち続けていることを保証する。
    /// </summary>
    /// <remarks>
    /// 実行の記録を書くトランザクションの中で、コミットの前に呼ぶ。ロックを持つ間、回復（<c>FOR UPDATE SKIP LOCKED</c>）は世代を上げられず、
    /// 他の Worker の獲得はコミットまで待つ。値は変えない。ロックできなかったときは、行が無いか、世代が違うかを分けて返す。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="ownerGeneration">所有の世代。一致するときだけロックする。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>ロックできたら <see cref="ExecutionOwnershipLockResult.Held"/>。行が無ければ <see cref="ExecutionOwnershipLockResult.Missing"/>、世代が違えば <see cref="ExecutionOwnershipLockResult.OtherGeneration"/>。</returns>
    Task<ExecutionOwnershipLockResult> TryLockOwnershipAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long ownerGeneration,
        CancellationToken ct);

    /// <summary>世代一致時のみ lease を延長する。</summary>
    /// <remarks>更新日時は変えない。変えると、動いている実行の投影の遅れを、追いつきが書いたばかりとみなして拾えない。</remarks>
    /// <returns>更新できたとき true。</returns>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="ownerGeneration">所有の世代。一致するときだけ処理する。</param>
    /// <param name="leaseUntilUtc">lease の期限（UTC）。</param>
    /// <param name="ct">キャンセル トークン。</param>
    Task<bool> TryRenewOwnershipLeaseAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long ownerGeneration,
        DateTime leaseUntilUtc,
        CancellationToken ct);

    /// <summary>世代が一致し、渡した連番が保存済みの連番より大きいときだけ、Checkpoint と連番を書く。任意で lease を延長する。</summary>
    /// <returns>保存したか、書かなかった理由。</returns>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="upsert">更新内容と、一致を求める世代・Engine の連番。</param>
    /// <param name="ct">キャンセル トークン。</param>
    Task<ExecutionCheckpointSaveResult> TryUpsertRuntimeWithGenerationAsync(
        ICoreUnitOfWork uow,
        ExecutionCheckpointRuntimeUpsert upsert,
        CancellationToken ct);

    /// <summary>これから Restore することを数える。世代が一致するときだけ、Restore の連続回数を 1 増やす。</summary>
    /// <remarks>
    /// Restore の前に確定させる。載せる処理が Worker のプロセスを落としても、回数に残すため。
    /// 新しく完了したノードを保存すると 0 に戻る（<see cref="ExecutionCheckpointRuntimeUpsert.ResetsRestoreCount"/>）。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="ownerGeneration">一致を求める所有の世代。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>増やした後の連続回数。世代が一致しなければ <see langword="null"/>。</returns>
    Task<int?> TryCountRestoreAsync(ICoreUnitOfWork uow, Guid executionId, long ownerGeneration, CancellationToken ct);

    /// <summary>
    /// 1 ステップの保存を 1 文で行う。実行が終端でなく、所有の世代が一致し、渡した連番が保存済みの連番より大きいときだけ、
    /// 実行の状態（<c>Running</c>）と Checkpoint を一緒に書く。
    /// </summary>
    /// <remarks>
    /// <para>どれかの条件が欠けたら、どちらも書かない。理由は返さないので、呼び出し元が読んで分ける。</para>
    /// <para>1 文で終わるので、トランザクションを開かずに呼んでよい（往復を 1 回にするため）。待機も一緒に書くときは、トランザクションの中で呼ぶ。</para>
    /// </remarks>
    /// <param name="uow">ユニットオブワーク。トランザクションに参加していなくてもよい。</param>
    /// <param name="step">保存する内容。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>書いたら <see langword="true"/>。</returns>
    Task<bool> TrySaveStepAsync(ICoreUnitOfWork uow, ExecutionStepSave step, CancellationToken ct);

    /// <summary>世代一致時のみ所有を解放する（Unload 時）。実行が終端で、投影に使う中身が無ければ、Checkpoint の行ごと消す。</summary>
    /// <remarks>
    /// 終端の実行の work item（再開・Cancel）は、所有を取った後に終端を見て何もせずに手放すことがある。
    /// 持ち主を外すだけだと、所有を取ったときの種が空の Checkpoint として残るので、終端なら行を消す。
    /// 終端でないか、終端でも中身を保存していれば（<c>checkpoint_seq &gt; 0</c>。最後のグラフの投影がまだ）、持ち主と lease だけを外して Checkpoint を残す。
    /// 終端の Checkpoint は、投影が最後のグラフを書いてから消す（<see cref="TryDeleteProjectedTerminalAsync"/>）。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="ownerGeneration">所有の世代。一致するときだけ処理する。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>解放できた（行を消したか、持ち主を外した）ら <see langword="true"/>。世代が一致しなければ <see langword="false"/>。</returns>
    Task<bool> TryClearOwnershipAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long ownerGeneration,
        CancellationToken ct);

    /// <summary>終端の実行の、グラフを反映し終えた Checkpoint を消す。</summary>
    /// <remarks>投影が、この連番までのグラフが反映済みだと確かめたのと同じトランザクションで呼ぶ（前の投影が書いていて、今回は書かなかったときも呼ぶ）。終端でない、持ち主がいる、または読んだ後に保存し直されていれば、消さない。</remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">Execution ID。</param>
    /// <param name="projectedSeq">グラフに反映した保存の連番。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>消したら <see langword="true"/>。</returns>
    Task<bool> TryDeleteProjectedTerminalAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long projectedSeq,
        CancellationToken ct);
}
