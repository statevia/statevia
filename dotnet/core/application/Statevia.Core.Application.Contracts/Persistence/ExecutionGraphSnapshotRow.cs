namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>execution_graph_snapshots テーブル（投影）。画面と <c>GET /v1/executions/{id}/graph</c> が返す実行グラフ。</summary>
public class ExecutionGraphSnapshotRow
{
    /// <summary>Execution ID。</summary>
    public Guid ExecutionId { get; set; }
    /// <summary>実行グラフの JSON。</summary>
    public required string GraphJson { get; set; }
    /// <summary>更新日時（UTC）。</summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// このグラフに反映済みの保存の連番（<c>execution_runtime_checkpoints.checkpoint_seq</c>）。
    /// </summary>
    /// <remarks>
    /// 保存済みの Checkpoint からグラフを作ったときだけ進み、小さくはならない。
    /// <c>checkpoint_seq</c> がこれより大きい実行は、投影が遅れているとみなす。
    /// </remarks>
    public long ProjectedSeq { get; set; }
}
