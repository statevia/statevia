namespace Statevia.Core.Application.Contracts.Auditing;

/// <summary>監査イベントと監査記録に残す Actor（操作を起こした者）。</summary>
/// <remarks>
/// <see cref="Kind"/> は <see cref="AuditActorKinds"/> の値。<see cref="Id"/> は種類ごとに意味が違い、
/// ユーザーと ServiceAccount は Principal ID、定期実行はスケジュール ID、system は持たない。
/// </remarks>
/// <param name="Kind">Actor の種類。<see cref="AuditActorKinds"/> の値。</param>
/// <param name="Id">Actor の ID。持たない種類では <see langword="null"/>。</param>
public sealed record AuditActor(string Kind, string? Id)
{
    /// <summary>Principal を持たない Statevia 自身の処理。</summary>
    public static AuditActor System { get; } = new(AuditActorKinds.System, null);

    /// <summary>人間のユーザーを Actor にする。</summary>
    /// <param name="principalId">ユーザーの Principal ID。</param>
    /// <returns>ユーザーの Actor。</returns>
    public static AuditActor ForUser(Guid principalId) => new(AuditActorKinds.User, principalId.ToString("D"));

    /// <summary>ServiceAccount を Actor にする。</summary>
    /// <param name="principalId">ServiceAccount の Principal ID。</param>
    /// <returns>ServiceAccount の Actor。</returns>
    public static AuditActor ForServiceAccount(Guid principalId) =>
        new(AuditActorKinds.ServiceAccount, principalId.ToString("D"));

    /// <summary>定期実行の発火を Actor にする。</summary>
    /// <param name="scheduleId">発火したスケジュールの ID。</param>
    /// <returns>定期実行の Actor。</returns>
    public static AuditActor ForScheduler(Guid scheduleId) => new(AuditActorKinds.Scheduler, scheduleId.ToString("D"));
}
