namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>
/// 再開可能なランタイム状態のチェックポイント文書。
/// </summary>
/// <remarks>
/// <para>
/// キーは <see cref="ExecutionId"/>。本体は <see cref="CheckpointJson"/>（Engine の
/// <c>ExecutionRuntimeCheckpoint</c>）と <see cref="SchemaVersion"/>。
/// </para>
/// <para>
/// 実行セッション所有は <see cref="OwnerWorkerId"/> / <see cref="LeaseUntil"/> /
/// <see cref="OwnerGeneration"/>。Wait 中は所有者なし（NULL）。
/// </para>
/// </remarks>
public class ExecutionCheckpointDocument
{
    /// <summary>実行インスタンス ID（文書キー）。</summary>
    public Guid ExecutionId { get; set; }

    /// <summary>チェックポイント JSON（Engine <c>ExecutionRuntimeCheckpoint</c>）。</summary>
    public required string CheckpointJson { get; set; }

    /// <summary>文書スキーマ版（Engine checkpoint の SchemaVersion と対応）。</summary>
    public int SchemaVersion { get; set; }

    /// <summary>更新時刻 UTC。</summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>実行中の Worker ID。未所有・Wait 中は null。</summary>
    public string? OwnerWorkerId { get; set; }

    /// <summary>所有 lease の UTC 期限（検知用）。</summary>
    public DateTime? LeaseUntil { get; set; }

    /// <summary>fencing token。所有獲得のたびに増加する。</summary>
    public long OwnerGeneration { get; set; }

    /// <summary>
    /// 保存の連番。Engine がステップごとに採番する <c>checkpointSeq</c>（<see cref="CheckpointJson"/> の中の値）の写し。
    /// </summary>
    /// <remarks>
    /// 並行するステップの保存が逆の順に届いても、新しい断面を残すために、保存の条件に使う。
    /// 投影がどこまで追いついたか（<c>execution_graph_snapshots.projected_seq</c>）と比べ、グラフが遅れた実行を見つけるために使う。
    /// 所有の獲得・lease の延長・所有の解放では変わらない。所有の世代（<see cref="OwnerGeneration"/>）とは別の番号。
    /// まだ断面を保存していない、所有だけを持つ文書では 0。
    /// </remarks>
    public long CheckpointSeq { get; set; }

    /// <summary>Restore の連続回数。新しく完了したノードが無いまま、同じ実行を Restore した回数。</summary>
    /// <remarks>ノードの配送回数（DeliveryCount）、work item の試行回数、Action の再試行とは別。</remarks>
    public int RestoreCount { get; set; }
}
