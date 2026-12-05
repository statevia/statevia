using System.Text.Json;

namespace Statevia.Service.Api.Contracts.Admin;

/// <summary>監査記録の一覧の 1 件（GET /v1/admin/audit-records の要素）。</summary>
/// <remarks>
/// <para><see cref="Payload"/> は保存した JSON をそのまま返す。秘密は書くときに除いているので、読むときに削ったり他のテーブルの値を足したりしない。</para>
/// <para><see cref="ActorDisplayName"/> と <see cref="TargetDisplayName"/> は記録の時点ではなく、読んだ時点の名前。名前の変更そのものは <c>user.updated</c> などの監査記録に残る。</para>
/// </remarks>
public sealed class AuditRecordResponse
{
    /// <summary>監査記録の ID。</summary>
    public Guid AuditRecordId { get; init; }

    /// <summary>全体で単調増加する連番。一覧の並び（降順）の根拠。</summary>
    public long Seq { get; init; }

    /// <summary>操作が起きた日時（UTC）。</summary>
    public DateTime OccurredAt { get; init; }

    /// <summary>Actor の種類（<c>user</c> / <c>service_account</c> / <c>system</c> / <c>scheduler</c> / <c>external</c>）。</summary>
    public string ActorKind { get; init; } = "";

    /// <summary>Actor の ID。持たない種類では null。</summary>
    public string? ActorId { get; init; }

    /// <summary>
    /// 読んだ時点の Actor の表示名。user と service_account は Principal の表示名、scheduler は定期実行の名前。
    /// 見つからないときと、それ以外の種類では null。
    /// </summary>
    public string? ActorDisplayName { get; init; }

    /// <summary>相関 ID（HTTP の TraceId）。HTTP の外の操作では null。</summary>
    public string? CorrelationId { get; init; }

    /// <summary>操作名（例: <c>api_key.issued</c>）。</summary>
    public string Operation { get; init; } = "";

    /// <summary>対象の種類（例: <c>api_key</c>）。</summary>
    public string TargetKind { get; init; } = "";

    /// <summary>対象の ID。対象が 1 つに決まらない操作では null。</summary>
    public string? TargetId { get; init; }

    /// <summary>
    /// 読んだ時点の対象の名前（ユーザー・グループ・API キー・サービスアカウント・アクションバインディング・Project・定期実行・定義）。
    /// 対象が消えたとき、名前を持たない種類（通知 SMTP）、対象の ID が無いときは null。
    /// </summary>
    public string? TargetDisplayName { get; init; }

    /// <summary>Project に属する操作のときの Project ID。それ以外は null。</summary>
    public Guid? ProjectId { get; init; }

    /// <summary>変えた項目の名前と秘密でない前後の値（保存した JSON のまま）。無ければ null。</summary>
    public JsonElement? Payload { get; init; }

    /// <summary>payload の形の版。</summary>
    public int SchemaVersion { get; init; }
}
