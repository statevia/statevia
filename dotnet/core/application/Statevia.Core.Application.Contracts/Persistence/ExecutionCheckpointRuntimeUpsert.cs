namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>
/// 世代と連番の条件つきの Checkpoint の保存の入力。
/// </summary>
/// <param name="ExecutionId">実行 ID。</param>
/// <param name="OwnerGeneration">獲得済み fencing 世代。</param>
/// <param name="CheckpointSeq">Engine が採番した、この断面の連番（<c>checkpointSeq</c>）。保存済みの連番より大きいときだけ書く。</param>
/// <param name="CheckpointJson">runtime JSON。</param>
/// <param name="SchemaVersion">文書スキーマ版。</param>
/// <param name="UpdatedAtUtc">更新時刻 UTC。</param>
/// <param name="LeaseUntilUtc">任意の lease 延長期限。null なら lease を変更しない。</param>
public sealed record ExecutionCheckpointRuntimeUpsert(
    Guid ExecutionId,
    long OwnerGeneration,
    long CheckpointSeq,
    string CheckpointJson,
    int SchemaVersion,
    DateTime UpdatedAtUtc,
    DateTime? LeaseUntilUtc = null)
{
    /// <summary>Restore の連続回数を 0 に戻すか。Restore した後に、新しく完了したノードを含む断面を保存するときに <see langword="true"/>。</summary>
    public bool ResetsRestoreCount { get; init; }
}
