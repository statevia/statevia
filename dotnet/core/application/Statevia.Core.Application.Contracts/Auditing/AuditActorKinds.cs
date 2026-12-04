namespace Statevia.Core.Application.Contracts.Auditing;

/// <summary>監査イベント（<c>event_store.actor_kind</c>）と監査記録（<c>audit_records.actor_kind</c>）に残す Actor の種類。</summary>
/// <remarks>
/// 実行の監査と管理操作の監査で同じ値を使う。値は永続化される文字列なので変えない。
/// Actor は Principal と同じではない。Principal が起こした操作は <see cref="User"/> か <see cref="ServiceAccount"/>、
/// Principal の無い処理は <see cref="System"/> / <see cref="Scheduler"/> / <see cref="External"/> にする。
/// </remarks>
public static class AuditActorKinds
{
    /// <summary>人間のユーザー。Actor の ID は Principal ID。</summary>
    public const string User = "user";

    /// <summary>ServiceAccount。Actor の ID は Principal ID。</summary>
    public const string ServiceAccount = "service_account";

    /// <summary>Worker の処理など、Principal を持たない Statevia 自身の処理。Actor の ID は持たない。</summary>
    public const string System = "system";

    /// <summary>定期実行の発火。Actor の ID はスケジュール ID。</summary>
    public const string Scheduler = "scheduler";

    /// <summary>Statevia の外の仕組みが起こした操作。Actor の ID は呼び出し元が決める。</summary>
    public const string External = "external";
}
