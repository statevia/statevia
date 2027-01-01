namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>executions テーブル（projection）。</summary>
public class ExecutionRow
{
    /// <summary>Execution ID。</summary>
    public Guid ExecutionId { get; set; }
    /// <summary>テナントの内部 ID。</summary>
    public Guid TenantId { get; set; }
    /// <summary>開始元の定義 ID。</summary>
    public Guid DefinitionId { get; set; }

    /// <summary>開始時に固定した定義版（definition_versions FK）。</summary>
    public Guid DefinitionVersionId { get; set; }

    /// <summary>受け付けたときの定義の要約（GraphHash）。分岐の子は親と同じ値を持つ。</summary>
    /// <remarks>最初の開始で固定した版のコンパイル結果と、Restore ではそれに加えて Checkpoint と比べる。空なら一致しないものとして扱う。</remarks>
    public string GraphHash { get; set; } = string.Empty;

    /// <summary>投影 status（Running / Completed / Cancelled / Failed など）。</summary>
    public required string Status { get; set; }
    /// <summary>開始日時（UTC）。</summary>
    public DateTime StartedAt { get; set; }
    /// <summary>更新日時（UTC）。</summary>
    public DateTime UpdatedAt { get; set; }
    /// <summary>キャンセルを受け付けたか、<c>Cancelled</c> で終わったか。一度 true にしたら戻さない。</summary>
    public bool CancelRequested { get; set; }

    /// <summary>Start 時点の <see cref="Security.ExecutionSecuritySnapshot"/> JSON。</summary>
    public string? SecuritySnapshotJson { get; set; }
}
