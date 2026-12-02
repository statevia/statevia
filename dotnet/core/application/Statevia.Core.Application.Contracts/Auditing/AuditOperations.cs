namespace Statevia.Core.Application.Contracts.Auditing;

/// <summary>管理操作の監査記録の操作名（<c>audit_records.operation</c>）。閉じた一覧。</summary>
/// <remarks>値は <c>対象.過去分詞</c> の形で、保存した後は変えない（読み手が値で絞り込むため）。</remarks>
public static class AuditOperations
{
    /// <summary>ユーザーを作った。</summary>
    public const string UserCreated = "user.created";

    /// <summary>ユーザーの管理者フラグか有効・無効を変えた。</summary>
    public const string UserUpdated = "user.updated";

    /// <summary>テナント管理者がユーザーのパスワードを上書きした。</summary>
    public const string UserPasswordReset = "user.password_reset";

    /// <summary>ユーザーが自分のパスワードを変えた。</summary>
    public const string UserPasswordChanged = "user.password_changed";

    /// <summary>グループを作った。</summary>
    public const string GroupCreated = "group.created";

    /// <summary>グループのメンバーを置き換えた。</summary>
    public const string GroupMembersReplaced = "group.members_replaced";

    /// <summary>グループの権限を置き換えた。</summary>
    public const string GroupPermissionsReplaced = "group.permissions_replaced";

    /// <summary>API キーを発行した。</summary>
    public const string ApiKeyIssued = "api_key.issued";

    /// <summary>API キーを失効させた。</summary>
    public const string ApiKeyRevoked = "api_key.revoked";

    /// <summary>ServiceAccount を作った。</summary>
    public const string ServiceAccountCreated = "service_account.created";

    /// <summary>ServiceAccount の表示名・有効・無効・グループを変えた。</summary>
    public const string ServiceAccountUpdated = "service_account.updated";

    /// <summary>ユーザーか ServiceAccount の実行リソース許可を置き換えた。</summary>
    public const string ResourceGrantsReplaced = "resource_grants.replaced";
}
