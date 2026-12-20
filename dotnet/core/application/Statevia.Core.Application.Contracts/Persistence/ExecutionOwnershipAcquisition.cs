namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>所有の獲得の結果。</summary>
/// <param name="OwnerGeneration">獲得後の所有の世代。</param>
/// <param name="CheckpointSeq">獲得した時点の保存の連番（<c>checkpoint_seq</c>）。文書を作って獲得したときは 0。</param>
public sealed record ExecutionOwnershipAcquisition(long OwnerGeneration, long CheckpointSeq);
