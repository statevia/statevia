namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>
/// 保存済みの Checkpoint からグラフ（<c>execution_graph_snapshots</c>）を作る投影の、書き込みと遅れの検索。
/// </summary>
/// <remarks>
/// 実行の記録（状態・待機・Checkpoint・所有）は変えない。遅れは、保存の連番（<c>checkpoint_seq</c>）と反映済みの連番（<c>projected_seq</c>）の差で見つける。
/// </remarks>
public interface IExecutionGraphProjectionRepository
{
    /// <summary>Checkpoint から作ったグラフを書き、反映済みの連番と世代を進める。</summary>
    /// <remarks>
    /// 実行の行をロックしてから判定するので、状態とグラフを一緒に書く経路と直列になる。
    /// 実行が終端なら書かない。Checkpoint は待機の位置の断面で、終端のグラフより古いため。
    /// 新しい世代のグラフがあるとき、同じかより新しい保存が反映済みのときも書かない。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="graphJson">Checkpoint から作った実行グラフ JSON。</param>
    /// <param name="source">読んだ Checkpoint の世代と保存の連番。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>書いたら <see langword="true"/>。</returns>
    Task<bool> TryWriteGraphFromCheckpointAsync(
        ICoreUnitOfWork uow,
        Guid executionId,
        string graphJson,
        ExecutionGraphSource source,
        CancellationToken ct);

    /// <summary>グラフが保存済みの Checkpoint より遅れている実行を、Checkpoint の更新が古い順に返す。</summary>
    /// <remarks>
    /// <para>終端でなく、持ち主の Worker がいない実行だけを返す。lease が切れた実行は、所有の回復が持ち主を外してから対象になる。
    /// Worker が動かしている実行のグラフは Engine から作るので、保存済みの Checkpoint のほうが古い。</para>
    /// <para>グラフの世代が Checkpoint より新しい実行も返さない。<see cref="TryWriteGraphFromCheckpointAsync"/> が必ず退けるので、
    /// 返すと毎回の件数の枠をふさぎ続ける。</para>
    /// <para>全テナントが対象で、テナントのクエリフィルタを外す。返すのは実行 ID だけ。</para>
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="query">遅れの条件と件数の上限。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>実行 ID の一覧。無ければ空。</returns>
    Task<IReadOnlyList<Guid>> ListLaggingExecutionIdsAsync(
        ICoreUnitOfWork uow,
        LaggingProjectionQuery query,
        CancellationToken ct);

    /// <summary>実行の状態と、グラフの更新時刻と、グラフが実行の記録に追いついているかを、1 つの文で読む。</summary>
    /// <remarks>
    /// 1 つの文で読むので、3 つの値は同じ時点のものになる。グラフの JSON は読まない。テナントのクエリフィルタは外さない。
    /// </remarks>
    /// <param name="uow">参加中のユニットオブワーク。</param>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="ct">キャンセル。</param>
    /// <returns>投影の進み。実行かグラフの行が無ければ <see langword="null"/>。</returns>
    Task<ExecutionGraphProgress?> TryGetProgressAsync(ICoreUnitOfWork uow, Guid executionId, CancellationToken ct);
}

/// <summary>グラフが遅れている実行の検索条件。</summary>
/// <param name="UpdatedBeforeUtc">Checkpoint の更新がこれより前の実行だけを返す（UTC）。書いた直後の、投影を待っている分を除く。</param>
/// <param name="ExcludedExecutionIds">返さない実行 ID（投影に失敗して、次の試行を待っているもの）。</param>
/// <param name="Limit">件数の上限。</param>
public sealed record LaggingProjectionQuery(
    DateTime UpdatedBeforeUtc,
    IReadOnlyCollection<Guid> ExcludedExecutionIds,
    int Limit);
