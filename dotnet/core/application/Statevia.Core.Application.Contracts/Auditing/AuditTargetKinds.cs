namespace Statevia.Core.Application.Contracts.Auditing;

/// <summary>管理操作の監査記録の対象の種類（<c>audit_records.target_kind</c>）。</summary>
public static class AuditTargetKinds
{
    /// <summary>ユーザー（対象 ID はユーザー ID）。</summary>
    public const string User = "user";

    /// <summary>グループ（対象 ID はグループ ID）。</summary>
    public const string Group = "group";

    /// <summary>API キー（対象 ID は API キー ID）。</summary>
    public const string ApiKey = "api_key";

    /// <summary>ServiceAccount（対象 ID は ServiceAccount ID）。</summary>
    public const string ServiceAccount = "service_account";

    /// <summary>テナントの通知 SMTP（テナントに 1 つなので対象 ID は null）。</summary>
    public const string NotificationSmtp = "notification_smtp";

    /// <summary>Action の別名（対象 ID は別名の ID）。</summary>
    public const string ActionBinding = "action_binding";

    /// <summary>Project（対象 ID は Project ID）。</summary>
    public const string Project = "project";

    /// <summary>定期実行（対象 ID はスケジュール ID）。</summary>
    public const string Schedule = "schedule";

    /// <summary>定義（対象 ID は定義 ID）。</summary>
    public const string Definition = "definition";
}
