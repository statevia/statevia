namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>所有の獲得の結果。</summary>
/// <param name="OwnerGeneration">獲得後の所有の世代。</param>
public sealed record ExecutionOwnershipAcquisition(long OwnerGeneration);
