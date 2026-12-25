namespace Statevia.Core.Engine.Abstractions;

/// <summary>
/// ステップごとに作った Checkpoint の渡し先。Engine は保存先を知らず、この口だけを通して Host に渡す。
/// </summary>
/// <remarks>
/// <para>Engine は、<see cref="AcceptAsync"/> が成功してから、そのステップで決めた Action を呼ぶ。
/// 失敗したら次の Action を呼ばず、呼ばないまま残す（保存できなければ進まない）。</para>
/// <para>渡す Checkpoint は、実行の排他を出てから渡す。受け取る側は、同じ実行の Engine の操作を呼んでもよい。</para>
/// <para>設定しない構成は、保存を待たずに進む。</para>
/// </remarks>
public interface ICheckpointSink
{
    /// <summary>ステップの結果の Checkpoint を受け取る。</summary>
    /// <param name="checkpoint">ステップの境目の Checkpoint。</param>
    /// <param name="cancellationToken">取り消しの合図。</param>
    /// <returns>受け取りの完了。例外は、受け取れなかったことを表す。</returns>
    ValueTask AcceptAsync(ExecutionRuntimeCheckpoint checkpoint, CancellationToken cancellationToken);
}
