namespace Statevia.Core.Application.Contracts.Auditing;

/// <summary>管理操作ごとに決まる監査記録の中身（操作・対象・ペイロード）。</summary>
/// <remarks>
/// テナント・Actor・相関 ID は <see cref="IAuditContext.CreateRecordAsync"/> が今の要求から足す。
/// <see cref="Payload"/> は camelCase の JSON にする。パスワード・API キー本体・SMTP のパスワード・開始 input・
/// 定義 YAML の本体は入れず、秘密の項目は名前だけを残す。
/// </remarks>
/// <param name="Operation">操作の名前（<see cref="AuditOperations"/>）。</param>
/// <param name="TargetKind">対象の種類（<see cref="AuditTargetKinds"/>）。</param>
/// <param name="TargetId">対象の ID。対象が 1 つに決まらない操作では <see langword="null"/>。</param>
/// <param name="Payload">変えた項目の名前と秘密でない前後の値。無ければ <see langword="null"/>。</param>
/// <param name="ProjectId">Project に属する操作のときの Project ID。</param>
public sealed record AuditEntry(
    string Operation,
    string TargetKind,
    string? TargetId,
    object? Payload = null,
    Guid? ProjectId = null);
