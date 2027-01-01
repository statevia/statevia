namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>1 ステップの保存のうち、実行の状態と Checkpoint の入力。</summary>
/// <remarks>待機が変わるステップでは、呼び出し元が同じトランザクションで待機を別に書く。所有の lease は延ばさない（<see cref="ExecutionCheckpointRuntimeUpsert.LeaseUntilUtc"/> は使わない）。</remarks>
/// <param name="TenantId">実行のテナント ID。違うテナントの実行には書かない。</param>
/// <param name="Checkpoint">Checkpoint の中身と、一致を求める所有の世代・Engine の連番。</param>
public sealed record ExecutionStepSave(Guid TenantId, ExecutionCheckpointRuntimeUpsert Checkpoint);
