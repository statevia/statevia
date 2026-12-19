using Statevia.Core.Application.Contracts;
using Statevia.Core.Application.Contracts.Persistence;

namespace Statevia.Core.Application.Services;

/// <summary>終端の前の確かめの判定。</summary>
public enum ExecutionTerminalWriteDecision
{
    /// <summary>実行は終端でなく、所有を持っている。終端を書いてよい。</summary>
    WriteTerminal,

    /// <summary>実行は終端で、所有の行は控えた世代のまま残っている。同じ所有の間に自分が終端を書いた。状態は変えず、残りの後始末だけをする。</summary>
    AlreadyTerminalOwned,

    /// <summary>実行は終端で、所有の行が無い。終端の後始末まで済んでいる。状態・グラフ・待機は変えず、足りない監査イベントだけを足す。</summary>
    AlreadyTerminalReleased
}

/// <summary>終端の前の確かめの結果。</summary>
/// <param name="Decision">判定。</param>
/// <param name="Status">ロックした実行の行の投影 status。</param>
public readonly record struct ExecutionTerminalWriteCheck(ExecutionTerminalWriteDecision Decision, string Status);

/// <summary>
/// Worker が実行の終端を書く前に、実行の行と所有の行をこの順でロックし、終端を書いてよいかを決める。
/// </summary>
/// <remarks>
/// <para>Worker が終端を書くすべての経路で、書き込みのトランザクションの最初（終端を書く前）に呼ぶ。
/// Worker の Cancel、Engine の投影の更新、キュー済みの開始と待機の再開の記録（<see cref="ExecutionProjectionOrchestrator.WriteProjectionUnderOwnershipAsync"/>）、
/// 開始前の実行を <c>Cancelled</c> か <c>Failed</c> にするとき、物理 Fork の親を合流の失敗や展開の上限で終端にするとき（<see cref="TryLockForTerminalWriteAsync"/>）。
/// ロックの順序は <c>executions</c> → 所有の行（Checkpoint の行）で、ほかの経路とそろえる。終端の実行の行もロックする。</para>
/// <para>判定の表:</para>
/// <list type="bullet">
/// <item>終端でない・世代が一致: 終端を書く（<see cref="ExecutionTerminalWriteDecision.WriteTerminal"/>）。</item>
/// <item>終端でない・行が無い: 所有を失った。所有を持つ実行の行を消すのは、終端を書いたトランザクションだけなので、自分では消していない。</item>
/// <item>終端・世代が一致: 同じ所有の間に自分が終端を書いた（<see cref="ExecutionTerminalWriteDecision.AlreadyTerminalOwned"/>）。</item>
/// <item>終端・行が無い: 終端の後始末まで済んでいる。書いたのが自分か別の Worker かは見分けないが、どちらでも状態を変えないので結果は同じ（<see cref="ExecutionTerminalWriteDecision.AlreadyTerminalReleased"/>）。</item>
/// <item>どちらでも・別の世代: 所有を失った。</item>
/// </list>
/// <para>所有を失ったときは <see cref="ExecutionOwnershipLostException"/> を投げ、トランザクション全体を戻す。
/// 世代は呼び出し元が処理の入口で控えた値を渡す。途中でトラッカーが空になったり、同じプロセスが所有を取り直したりしても、自分の世代だけを確かめるため。</para>
/// </remarks>
/// <param name="executions">実行の行のロックと状態の読み取り。</param>
/// <param name="checkpointStore">所有の行のロック。</param>
public sealed class ExecutionTerminalWriteGuard(
    IExecutionRepository executions,
    IExecutionCheckpointStore checkpointStore)
{
    /// <summary>
    /// 実行の行と所有の行をロックし、判定の表に従って終端を書いてよいかを返す。所有を失っていれば例外にする。
    /// </summary>
    /// <param name="uow">参加中のユニットオブワーク。トランザクションの最初で呼ぶ。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ownerGeneration">処理の入口で控えた所有の世代。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>判定と、ロックした実行の状態。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有を失っていたとき。</exception>
    /// <exception cref="InvalidOperationException">実行の行が無いとき。</exception>
    public async Task<ExecutionTerminalWriteCheck> CheckAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long ownerGeneration,
        CancellationToken ct) =>
        await TryCheckAsync(uow, executionId, ownerGeneration, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Execution '{executionId:D}' was not found.");

    /// <summary>
    /// <see cref="CheckAsync"/> と同じく確かめる。実行の行が無ければ例外にせず <see langword="null"/> を返す。
    /// </summary>
    /// <remarks>投影の更新で使う。テナントの削除などで実行の行が消えていても、再試行と退避に回さず、これまでどおり書かずに終えるため。</remarks>
    /// <param name="uow">参加中のユニットオブワーク。トランザクションの最初で呼ぶ。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ownerGeneration">処理の入口で控えた所有の世代。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>判定と、ロックした実行の状態。実行の行が無ければ <see langword="null"/>。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有を失っていたとき。</exception>
    public async Task<ExecutionTerminalWriteCheck?> TryCheckAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long ownerGeneration,
        CancellationToken ct)
    {
        if (await executions.LockAndGetStatusAsync(uow, executionId, ct).ConfigureAwait(false) is not { } status)
            return null;

        var ownershipLock = await checkpointStore
            .TryLockOwnershipAsync(uow, executionId, ownerGeneration, ct)
            .ConfigureAwait(false);

        var decision = (ExecutionProjectionStatuses.IsTerminal(status), ownershipLock) switch
        {
            (false, ExecutionOwnershipLockResult.Held) => ExecutionTerminalWriteDecision.WriteTerminal,
            (true, ExecutionOwnershipLockResult.Held) => ExecutionTerminalWriteDecision.AlreadyTerminalOwned,
            (true, ExecutionOwnershipLockResult.Missing) => ExecutionTerminalWriteDecision.AlreadyTerminalReleased,
            _ => throw ExecutionOwnershipLostException.ForGeneration(executionId, ownerGeneration)
        };
        return new ExecutionTerminalWriteCheck(decision, status);
    }

    /// <summary>
    /// 実行を、Engine を通さずに終端にしてよいかを決める。所有を持つときは判定の表に従い、持たないときは終端でない行だけをロックする。
    /// </summary>
    /// <remarks>
    /// 物理 Fork の親を、合流の失敗や展開の上限で終端にする経路で、書き込みのトランザクションの最初に使う。
    /// 既に終端なら（所有の行の有無にかかわらず）状態を変えないので <see langword="false"/> を返す。所有を失っていれば例外にする。
    /// 所有を持たない経路（同期経路）では、<see cref="IExecutionRepository.TryLockActiveAsync"/> で終端でない行だけをロックする。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。トランザクションの最初で呼ぶ。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ownerGeneration">処理の入口で控えた所有の世代。所有を持たなければ null。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>終端を書いてよいとき <see langword="true"/>。既に終端か、行が無いとき <see langword="false"/>。</returns>
    /// <exception cref="ExecutionOwnershipLostException">所有を失っていたとき。</exception>
    public async Task<bool> TryLockForTerminalWriteAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        long? ownerGeneration,
        CancellationToken ct)
    {
        if (ownerGeneration is not { } generation)
            return await executions.TryLockActiveAsync(uow, executionId, ct).ConfigureAwait(false);

        var check = await CheckAsync(uow, executionId, generation, ct).ConfigureAwait(false);
        return check.Decision is ExecutionTerminalWriteDecision.WriteTerminal;
    }
}
