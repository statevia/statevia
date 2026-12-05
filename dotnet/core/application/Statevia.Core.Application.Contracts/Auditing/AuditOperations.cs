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

    /// <summary>通知 SMTP を置き換えた。</summary>
    public const string NotificationSmtpReplaced = "notification_smtp.replaced";

    /// <summary>通知 SMTP を消した。</summary>
    public const string NotificationSmtpDeleted = "notification_smtp.deleted";

    /// <summary>Action の別名（変数かシークレット）を作った。</summary>
    public const string ActionBindingCreated = "action_binding.created";

    /// <summary>Action の別名の値か許可する actionId を変えた。</summary>
    public const string ActionBindingUpdated = "action_binding.updated";

    /// <summary>Action の別名を消した。</summary>
    public const string ActionBindingDeleted = "action_binding.deleted";

    /// <summary>Project を作った。作成者を admin で所属させるのも含む。</summary>
    public const string ProjectCreated = "project.created";

    /// <summary>Project の表示名・説明・slug を変えた。</summary>
    public const string ProjectUpdated = "project.updated";

    /// <summary>Project の所属を足したか、ロールを変えた。</summary>
    public const string ProjectMemberSet = "project.member_set";

    /// <summary>Project の所属を外した。</summary>
    public const string ProjectMemberRemoved = "project.member_removed";

    /// <summary>定期実行を作った。</summary>
    public const string ScheduleCreated = "schedule.created";

    /// <summary>定期実行を変えた。</summary>
    public const string ScheduleUpdated = "schedule.updated";

    /// <summary>定期実行を消した（論理削除）。</summary>
    public const string ScheduleDeleted = "schedule.deleted";

    /// <summary>定期実行の手動実行を求めた。Start の成否は枠結果と実行の監査イベントに残る。</summary>
    public const string ScheduleRunRequested = "schedule.run_requested";

    /// <summary>定義を作った（版 1）。</summary>
    public const string DefinitionCreated = "definition.created";

    /// <summary>定義の新しい版を公開した。</summary>
    public const string DefinitionVersionPublished = "definition.version_published";

    /// <summary>定義を消した（論理削除）。</summary>
    public const string DefinitionDeleted = "definition.deleted";

    /// <summary>論理削除した定義を戻した。</summary>
    public const string DefinitionRestored = "definition.restored";

    /// <summary>操作名の閉じた一覧の全体。監査記録を読むときの絞り込みの検証に使う。</summary>
    /// <remarks>定数を足したときはここにも足す。定数と一致することを単体テストで確かめている。</remarks>
    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        UserCreated,
        UserUpdated,
        UserPasswordReset,
        UserPasswordChanged,
        GroupCreated,
        GroupMembersReplaced,
        GroupPermissionsReplaced,
        ApiKeyIssued,
        ApiKeyRevoked,
        ServiceAccountCreated,
        ServiceAccountUpdated,
        ResourceGrantsReplaced,
        NotificationSmtpReplaced,
        NotificationSmtpDeleted,
        ActionBindingCreated,
        ActionBindingUpdated,
        ActionBindingDeleted,
        ProjectCreated,
        ProjectUpdated,
        ProjectMemberSet,
        ProjectMemberRemoved,
        ScheduleCreated,
        ScheduleUpdated,
        ScheduleDeleted,
        ScheduleRunRequested,
        DefinitionCreated,
        DefinitionVersionPublished,
        DefinitionDeleted,
        DefinitionRestored,
    };
}
