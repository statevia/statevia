namespace Statevia.Infrastructure.Persistence;

/// <summary><c>audit_records</c> テーブル。管理操作の監査記録の正本。</summary>
/// <remarks>
/// <para>テナント単位で、業務の変更と同じトランザクションで追加する。追加した後に更新・削除しない（append-only）。保持期間と削除の手順は未定で、決まるまで消さない。</para>
/// <para><see cref="Seq"/> は DB が採番する全体の連番。コミット順とは一致しないため、読み位置として使う前に読み飛ばしの対策が要る（監査投影は段階 2）。</para>
/// <para>テナント削除は他のテナント外部キーと同じ Restrict。監査記録が残っているテナントは削除できない。</para>
/// </remarks>
internal sealed class AuditRecordRow
{
    /// <summary>監査記録の ID。主キー。</summary>
    public Guid AuditRecordId { get; set; }

    /// <summary>監査記録を置くテナント。</summary>
    public Guid TenantId { get; set; }

    /// <summary>全体で単調増加する連番。DB の identity が採番する。</summary>
    public long Seq { get; set; }

    /// <summary>操作が起きた日時（UTC）。</summary>
    public DateTime OccurredAt { get; set; }

    /// <summary>Actor の種類。<c>AuditActorKinds</c> の値。</summary>
    public string ActorKind { get; set; } = "";

    /// <summary>Actor の ID。持たない種類では null。</summary>
    public string? ActorId { get; set; }

    /// <summary>相関 ID（HTTP の TraceId）。HTTP の外の操作では null。</summary>
    public string? CorrelationId { get; set; }

    /// <summary>操作の名前（例: <c>api_key.issued</c>）。</summary>
    public string Operation { get; set; } = "";

    /// <summary>対象の種類（例: <c>api_key</c>）。</summary>
    public string TargetKind { get; set; } = "";

    /// <summary>対象の ID。対象が 1 つに決まらない操作では null。</summary>
    public string? TargetId { get; set; }

    /// <summary>Project に属する操作のときの Project ID。</summary>
    public Guid? ProjectId { get; set; }

    /// <summary>変えた項目の名前と秘密でない前後の値（jsonb）。無ければ null。</summary>
    public string? PayloadJson { get; set; }

    /// <summary>ペイロードの形の版。</summary>
    public int SchemaVersion { get; set; }
}
