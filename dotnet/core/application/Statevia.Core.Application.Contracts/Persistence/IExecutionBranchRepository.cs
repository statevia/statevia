namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary><c>execution_branches</c> 永続化。</summary>
public interface IExecutionBranchRepository
{
    /// <summary>
    /// 分岐行を冪等挿入する。
    /// </summary>
    /// <remarks>
    /// <para>
    /// キー <c>(parent_execution_id, fork_node_id, branch_state)</c> が未存在なら挿入する。
    /// 既存かつ <see cref="ExecutionBranchRow.ExecutionId"/> が一致すれば何もしない。
    /// 既存かつ <c>execution_id</c> が異なれば <see cref="InvalidOperationException"/>。
    /// </para>
    /// </remarks>
    /// <param name="uow">同一トランザクションの Unit of Work。</param>
    /// <param name="branches">挿入する分岐行。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>挿入が終わると完了するタスク。</returns>
    Task InsertBranchesIdempotentAsync(
        ICoreUnitOfWork uow,
        IReadOnlyList<ExecutionBranchRow> branches,
        CancellationToken ct);

    /// <summary>
    /// 親 execution 配下の分岐行を作成時刻順で返す。
    /// </summary>
    /// <param name="uow">同一トランザクションの Unit of Work。</param>
    /// <param name="parentExecutionId">親 execution。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>分岐行一覧。</returns>
    Task<IReadOnlyList<ExecutionBranchRow>> ListByParentExecutionIdAsync(
        ICoreUnitOfWork uow,
        Guid parentExecutionId,
        CancellationToken ct);

    /// <summary>
    /// 親・Fork 到達インスタンス単位の分岐行を返す。
    /// </summary>
    /// <param name="uow">同一トランザクションの Unit of Work。</param>
    /// <param name="parentExecutionId">親 execution。</param>
    /// <param name="forkNodeId">親実行グラフ上の Fork ノード ID。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>当該 Fork 到達の分岐行一覧。</returns>
    Task<IReadOnlyList<ExecutionBranchRow>> ListByParentAndForkNodeAsync(
        ICoreUnitOfWork uow,
        Guid parentExecutionId,
        string forkNodeId,
        CancellationToken ct);

    /// <summary>
    /// 子 execution_id で分岐行を取得する。
    /// </summary>
    /// <param name="uow">同一トランザクションの Unit of Work。</param>
    /// <param name="childExecutionId">子 execution。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>分岐行。無ければ null。</returns>
    Task<ExecutionBranchRow?> GetByChildExecutionIdAsync(
        ICoreUnitOfWork uow,
        Guid childExecutionId,
        CancellationToken ct);

    /// <summary>
    /// Running の枝だけを、渡した状態と output / states / vars に更新する。終端の枝は上書きしない。
    /// </summary>
    /// <remarks>
    /// <para>Running の条件を UPDATE の 1 文に含めるので、枝を読んでから更新するまでの間に別のトランザクションが枝を終端にしても、先に書かれた終端が残る。</para>
    /// <para>UPDATE はこの呼び出しで実行し、<c>SaveChangesAsync</c> を待たない。同じ Unit of Work で追跡している枝の行には反映しない。</para>
    /// <para>output / states / vars に null を渡すと、保存済みの値を残す。</para>
    /// </remarks>
    /// <param name="uow">同一トランザクションの Unit of Work。</param>
    /// <param name="parentExecutionId">親 execution。</param>
    /// <param name="forkNodeId">親実行グラフ上の Fork ノード ID。</param>
    /// <param name="branchState">分岐先頭状態名。</param>
    /// <param name="update">status / updatedAt / output の更新内容。</param>
    /// <param name="ct">キャンセル トークン。</param>
    /// <returns>更新できたとき true。行が無いか、枝が Running でないとき false。</returns>
    Task<bool> TryUpdateStatusAsync(
        ICoreUnitOfWork uow,
        Guid parentExecutionId,
        string forkNodeId,
        string branchState,
        ExecutionBranchStatusUpdate update,
        CancellationToken ct);
}
