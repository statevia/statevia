namespace Statevia.Core.Application.Contracts.Auditing;

/// <summary>管理操作の監査記録（<c>audit_records</c> の 1 件）。</summary>
/// <remarks>
/// テナント単位で、業務の変更と同じトランザクションで書く。書いた後に更新・削除しない（append-only）。
/// 実行の監査イベント（<c>event_store</c>）とは別の正本。<see cref="PayloadJson"/> には変えた項目の名前と秘密でない値だけを入れ、
/// パスワード・API キー本体・SMTP のパスワード・開始 input・定義 YAML の本体を入れない。秘密を落とすのは記録を組み立てる側の責務。
/// </remarks>
/// <param name="TenantId">監査記録を置くテナント。読み取りは必ずこのテナントで絞り込む。</param>
/// <param name="Actor">操作を起こした Actor。</param>
/// <param name="CorrelationId">相関 ID（HTTP の TraceId）。HTTP の外の操作では <see langword="null"/>。最大 256 文字。</param>
/// <param name="Operation">操作の名前（例: <c>api_key.issued</c>）。閉じた一覧の値。最大 128 文字。</param>
/// <param name="TargetKind">対象の種類（例: <c>api_key</c>）。最大 64 文字。</param>
/// <param name="TargetId">対象の ID。最大 256 文字。対象が 1 つに決まらない操作では <see langword="null"/>。</param>
/// <param name="ProjectId">Project に属する操作のときの Project ID。それ以外は <see langword="null"/>。</param>
/// <param name="PayloadJson">変えた項目の名前と秘密でない前後の値の JSON。無ければ <see langword="null"/>。</param>
public sealed record AuditRecord(
    Guid TenantId,
    AuditActor Actor,
    string? CorrelationId,
    string Operation,
    string TargetKind,
    string? TargetId,
    Guid? ProjectId,
    string? PayloadJson);
