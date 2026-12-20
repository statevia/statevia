namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>
/// 所有の行を、控えた世代でロックしようとした結果。
/// </summary>
/// <remarks>
/// 所有を失ったかの判定は、実行の状態と組み合わせて行う。終端の実行で行が無いのは、終端の後始末まで済んだことを表し、所有を失ったとは限らない。
/// 行を消すのは、グラフごと終端を書くトランザクション、終端の実行の所有を手放すトランザクション（<see cref="IExecutionCheckpointStore.TryClearOwnershipAsync"/>）、
/// 終端のグラフを書いた投影だけで、どれも実行が終端のときに限る。
/// そのため、終端でない実行で行が無いのは、所有を失ったことを表す。
/// </remarks>
public enum ExecutionOwnershipLockResult
{
    /// <summary>世代が一致し、所有の行をロックした。所有を持っている。</summary>
    Held,

    /// <summary>所有の行（Checkpoint の行）が無い。</summary>
    Missing,

    /// <summary>所有の行はあるが、世代が違う。所有を失った。</summary>
    OtherGeneration
}
