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
}
