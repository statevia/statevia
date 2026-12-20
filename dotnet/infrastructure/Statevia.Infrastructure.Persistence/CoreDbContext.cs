using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Statevia.Core.Application.Contracts.Validation;
using System.Text.Json;

namespace Statevia.Infrastructure.Persistence;

/// <summary>Core の永続化に使う EF Core の DbContext。<see cref="ICoreDatabase"/> の実装。</summary>
/// <remarks>
/// テナント境界のあるエンティティには、テナント ID のクエリフィルタを掛ける。
/// フィルタは <see cref="ITenantQueryFilterOptions.IsEnabled"/> が true のときだけ効き、テナント文脈が未解決なら何も返さない。
/// 列名とテーブル名は <c>OnModelCreating</c> で明示する（docs/reference/database-schema.md）。
/// </remarks>
internal class CoreDbContext : DbContext, ICoreDatabase
{
    private static class Columns
    {
        public const string CreatedAt = "created_at";
        public const string UpdatedAt = "updated_at";
        public const string TenantId = "tenant_id";
        public const string ExecutionId = "execution_id";
        public const string DefinitionId = "definition_id";
        public const string DefinitionVersionId = "definition_version_id";
        public const string ProjectId = "project_id";
        public const string Slug = "slug";
        public const string LatestVersion = "latest_version";
        public const string Version = "version";
        public const string DisplayId = "display_id";
        public const string ResourceId = "resource_id";
        public const string Kind = "kind";
        public const string Name = "name";
        public const string SourceYaml = "source_yaml";
        public const string CompiledJson = "compiled_json";
        public const string Status = "status";
        public const string StartedAt = "started_at";
        public const string CancelRequested = "cancel_requested";
        public const string RestartLost = "restart_lost";
        public const string EventId = "event_id";
        public const string Seq = "seq";
        public const string Type = "type";
        public const string OccurredAt = "occurred_at";
        public const string ActorKind = "actor_kind";
        public const string ActorId = "actor_id";
        public const string CorrelationId = "correlation_id";
        public const string CausationId = "causation_id";
        public const string SchemaVersion = "schema_version";
        public const string PayloadJson = "payload_json";
        public const string GraphJson = "graph_json";
        public const string DedupKey = "dedup_key";
        public const string Endpoint = "endpoint";
        public const string IdempotencyKey = "idempotency_key";
        public const string RequestHash = "request_hash";
        public const string StatusCode = "status_code";
        public const string ResponseBody = "response_body";
        public const string ExpiresAt = "expires_at";
        public const string ClientEventId = "client_event_id";
        public const string BatchId = "batch_id";
        public const string AcceptedAt = "accepted_at";
        public const string AppliedAt = "applied_at";
        public const string ErrorCode = "error_code";
        public const string TenantKey = "tenant_key";
        public const string DisplayName = "display_name";
        public const string Lifecycle = "lifecycle";
        public const string Email = "email";
        public const string Username = "username";
        public const string PasswordHash = "password_hash";
        public const string IsTenantAdmin = "is_tenant_admin";
        public const string IsPlatformAdmin = "is_platform_admin";
        public const string IsActive = "is_active";
        public const string DisabledAt = "disabled_at";
        public const string IsSystem = "is_system";
        public const string PrincipalScope = "principal_scope";
        public const string PrincipalType = "principal_type";
        public const string PrincipalId = "principal_id";
        public const string UserId = "user_id";
        public const string GroupId = "group_id";
        public const string PermissionKey = "permission_key";
        public const string DisplayLabel = "display_label";
        public const string DisplayKey = "display_key";
        public const string OwnerType = "owner_type";
        public const string OwnerKey = "owner_key";
        public const string IsDeprecated = "is_deprecated";
        public const string DeletedAt = "deleted_at";
        public const string KeyPrefix = "key_prefix";
        public const string KeyHash = "key_hash";
        public const string AllowedScopesJson = "allowed_scopes_json";
        public const string LastUsedAt = "last_used_at";
        public const string PermissionDefinitionId = "permission_definition_id";
        public const string ServiceAccountId = "service_account_id";
        public const string ApiKeyId = "api_key_id";
        public const string Description = "description";
        public const string Role = "role";
        public const string CurrentNodeId = "current_node_id";
        public const string CurrentRuntimeId = "current_runtime_id";
        public const string CurrentWorkerId = "current_worker_id";
        public const string State = "state";
        public const string NodeId = "node_id";
        public const string WaitKind = "wait_kind";
        public const string AllowedEvents = "allowed_events";
        public const string CorrelationKey = "correlation_key";
        public const string Topic = "topic";
        public const string ResumeEventName = "resume_event_name";
        public const string SubscriptionId = "subscription_id";
        public const string AvailableAt = "available_at";
        public const string LeaseOwner = "lease_owner";
        public const string LeaseUntil = "lease_until";
        public const string Attempts = "attempts";
        public const string WorkItemId = "work_item_id";
        public const string SecuritySnapshotJson = "security_snapshot_json";
        public const string Payload = "payload";
        public const string CheckpointJson = "checkpoint_json";
        public const string OwnerWorkerId = "owner_worker_id";
        public const string OwnerGeneration = "owner_generation";
        public const string CheckpointSeq = "checkpoint_seq";
        public const string ProjectedSeq = "projected_seq";
        public const string ParentExecutionId = "parent_execution_id";
        public const string ForkNodeId = "fork_node_id";
        public const string JoinState = "join_state";
        public const string BranchState = "branch_state";
        public const string OutputJson = "output_json";
        public const string StatesJson = "states_json";
        public const string VarsJson = "vars_json";
        public const string AttemptId = "attempt_id";
        public const string LockedUntil = "locked_until";
        public const string FailedAt = "failed_at";
        public const string ScheduleId = "schedule_id";
        public const string JobKey = "job_key";
        public const string SummaryJson = "summary_json";
        public const string ScheduleRunId = "schedule_run_id";
        public const string RunAsPrincipalId = "run_as_principal_id";
        public const string CreatedByPrincipalId = "created_by_principal_id";
        public const string CronExpression = "cron_expression";
        public const string TimeZone = "time_zone";
        public const string OverlapPolicy = "overlap_policy";
        public const string InputJson = "input_json";
        public const string Enabled = "enabled";
        public const string NextFireAt = "next_fire_at";
        public const string ScheduledFireAt = "scheduled_fire_at";
        public const string Manual = "manual";
        public const string Outcome = "outcome";
        public const string ResourceKind = "resource_kind";
        public const string Host = "host";
        public const string BindingId = "binding_id";
        public const string ValuePlaintext = "value_plaintext";
        public const string ValueProtected = "value_protected";
        public const string LimitKey = "limit_key";
        public const string ValueNumeric = "value_numeric";
        public const string ActionId = "action_id";
        public const string Port = "port";
        public const string SmtpUser = "smtp_user";
        public const string PasswordProtected = "password_protected";
        public const string DefaultFrom = "default_from";
        public const string AuditRecordId = "audit_record_id";
        public const string Operation = "operation";
        public const string TargetKind = "target_kind";
        public const string TargetId = "target_id";
    }

    private static class ColumnTypes
    {
        public const string Jsonb = "jsonb";
    }

    private readonly ITenantContextAccessor _tenantAccessor;
    private readonly ITenantQueryFilterOptions _queryFilterOptions;

    /// <summary>新しいインスタンスを初期化する。</summary>
    /// <param name="options">DbContext の設定。</param>
    /// <param name="tenantAccessor">クエリフィルタに使うテナント文脈。null なら常に未解決として扱う。</param>
    /// <param name="queryFilterOptions">テナントのクエリフィルタを有効にするか。null ならフィルタを無効にする。</param>
    public CoreDbContext(
        DbContextOptions<CoreDbContext> options,
        ITenantContextAccessor? tenantAccessor = null,
        ITenantQueryFilterOptions? queryFilterOptions = null) : base(options)
    {
        _tenantAccessor = tenantAccessor ?? NullTenantContextAccessor.Instance;
        _queryFilterOptions = queryFilterOptions ?? DisabledTenantQueryFilterOptions.Instance;
    }

    /// <summary><c>display_ids</c>（表示用 ID）テーブル。</summary>
    public DbSet<DisplayIdRow> DisplayIds => Set<DisplayIdRow>();
    /// <summary><c>workflow_definitions</c>（レガシーの定義）テーブル。</summary>
    public DbSet<WorkflowDefinitionRow> WorkflowDefinitions => Set<WorkflowDefinitionRow>();
    /// <summary><c>definitions</c>（定義）テーブル。</summary>
    public DbSet<DefinitionRow> Definitions => Set<DefinitionRow>();
    /// <summary><c>definition_versions</c>（定義のバージョン）テーブル。</summary>
    public DbSet<DefinitionVersionRow> DefinitionVersions => Set<DefinitionVersionRow>();
    /// <summary><c>executions</c>（Execution の投影）テーブル。</summary>
    public DbSet<ExecutionRow> Executions => Set<ExecutionRow>();
    /// <summary><c>event_store</c>（監査イベントのイベントソース）テーブル。</summary>
    public DbSet<EventStoreRow> EventStore => Set<EventStoreRow>();
    /// <summary><c>execution_graph_snapshots</c>（実行グラフのスナップショット）テーブル。</summary>
    public DbSet<ExecutionGraphSnapshotRow> ExecutionGraphSnapshots => Set<ExecutionGraphSnapshotRow>();
    /// <summary><c>execution_cursors</c> テーブル。</summary>
    public DbSet<ExecutionCursorRow> ExecutionCursors => Set<ExecutionCursorRow>();
    /// <summary><c>execution_waits</c>（待機）テーブル。</summary>
    public DbSet<ExecutionWaitRow> ExecutionWaits => Set<ExecutionWaitRow>();
    /// <summary><c>execution_wait_subscriptions</c>（待機の購読）テーブル。</summary>
    public DbSet<ExecutionWaitSubscriptionRow> ExecutionWaitSubscriptions => Set<ExecutionWaitSubscriptionRow>();
    /// <summary><c>execution_branches</c> テーブル。</summary>
    public DbSet<ExecutionBranchRow> ExecutionBranches => Set<ExecutionBranchRow>();
    /// <summary><c>execution_runtime_checkpoints</c>（ランタイムのチェックポイント）テーブル。</summary>
    public DbSet<ExecutionCheckpointDocument> ExecutionCheckpoints => Set<ExecutionCheckpointDocument>();
    /// <summary><c>execution_work_items</c> テーブル。</summary>
    public DbSet<ExecutionWorkItemRow> ExecutionWorkItems => Set<ExecutionWorkItemRow>();
    /// <summary><c>command_dedup</c>（冪等キーによる Command の重複排除）テーブル。</summary>
    public DbSet<CommandDedupRow> CommandDedup => Set<CommandDedupRow>();
    /// <summary><c>event_delivery_dedup</c>（イベント配信の重複排除）テーブル。</summary>
    public DbSet<EventDeliveryDedupRow> EventDeliveryDedup => Set<EventDeliveryDedupRow>();
    /// <summary><c>tenants</c> テーブル。</summary>
    public DbSet<TenantRow> Tenants => Set<TenantRow>();
    /// <summary><c>permission_definitions</c>（権限カタログ）テーブル。</summary>
    public DbSet<PermissionDefinitionRow> PermissionDefinitions => Set<PermissionDefinitionRow>();
    /// <summary><c>principals</c> テーブル。</summary>
    public DbSet<PrincipalRow> Principals => Set<PrincipalRow>();
    /// <summary><c>user_principals</c>（User と Principal の対応）テーブル。</summary>
    public DbSet<UserPrincipalRow> UserPrincipals => Set<UserPrincipalRow>();
    /// <summary><c>users</c> テーブル。</summary>
    public DbSet<UserRow> Users => Set<UserRow>();
    /// <summary><c>groups</c> テーブル。</summary>
    public DbSet<GroupRow> Groups => Set<GroupRow>();
    /// <summary><c>group_permissions</c>（グループの権限）テーブル。</summary>
    public DbSet<GroupPermissionRow> GroupPermissions => Set<GroupPermissionRow>();
    /// <summary><c>user_group_members</c>（ユーザーのグループ所属）テーブル。</summary>
    public DbSet<UserGroupMemberRow> UserGroupMembers => Set<UserGroupMemberRow>();
    /// <summary><c>service_accounts</c> テーブル。</summary>
    public DbSet<ServiceAccountRow> ServiceAccounts => Set<ServiceAccountRow>();
    /// <summary><c>service_account_group_members</c>（サービスアカウントのグループ所属）テーブル。</summary>
    public DbSet<ServiceAccountGroupMemberRow> ServiceAccountGroupMembers => Set<ServiceAccountGroupMemberRow>();
    /// <summary><c>api_keys</c> テーブル。</summary>
    public DbSet<ApiKeyRow> ApiKeys => Set<ApiKeyRow>();
    /// <summary><c>projects</c> テーブル。</summary>
    public DbSet<ProjectRow> Projects => Set<ProjectRow>();
    /// <summary><c>project_accesses</c> テーブル。</summary>
    public DbSet<ProjectAccessRow> ProjectAccesses => Set<ProjectAccessRow>();
    /// <summary>ログイン失敗ロック行。</summary>
    public DbSet<LoginFailureLockRow> LoginFailureLocks => Set<LoginFailureLockRow>();

    /// <summary>ログイン失敗時刻行。</summary>
    public DbSet<LoginFailureAttemptRow> LoginFailureAttempts => Set<LoginFailureAttemptRow>();

    /// <summary>定期実行ジョブ。</summary>
    public DbSet<ExecutionScheduleRow> ExecutionSchedules => Set<ExecutionScheduleRow>();

    /// <summary>定期実行の枠結果。</summary>
    public DbSet<ExecutionScheduleRunRow> ExecutionScheduleRuns => Set<ExecutionScheduleRunRow>();

    /// <summary>Principal の project / definition 許可。</summary>
    public DbSet<PrincipalResourceGrantRow> PrincipalResourceGrants => Set<PrincipalResourceGrantRow>();

    /// <summary>テナント通知 SMTP。1 テナント 1 行。</summary>
    public DbSet<TenantNotificationSmtpRow> TenantNotificationSmtps => Set<TenantNotificationSmtpRow>();

    /// <summary>テナントの Action 変数とシークレット。</summary>
    public DbSet<TenantActionBindingRow> TenantActionBindings => Set<TenantActionBindingRow>();

    /// <summary>テナント上限のテナント上書き。上書きのあるキーだけ。</summary>
    public DbSet<TenantLimitOverrideRow> TenantLimitOverrides => Set<TenantLimitOverrideRow>();

    /// <summary>管理操作の監査記録（append-only）。</summary>
    public DbSet<AuditRecordRow> AuditRecords => Set<AuditRecordRow>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // display_ids: カラムはスネークケース
        modelBuilder.Entity<DisplayIdRow>(e =>
        {
            e.ToTable("display_ids");
            e.HasKey(x => new { x.Kind, x.ResourceId });
            e.HasIndex(x => x.DisplayId).IsUnique();
            e.Property(x => x.Kind).HasMaxLength(32).HasColumnName(Columns.Kind);
            e.Property(x => x.DisplayId).HasMaxLength(10).HasColumnName(Columns.DisplayId);
            e.Property(x => x.ResourceId).HasColumnName(Columns.ResourceId);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
        });

        // workflow_definitions（レガシー。新規書き込みは definitions / definition_versions のみ）
        modelBuilder.Entity<WorkflowDefinitionRow>(e =>
        {
            e.ToTable("workflow_definitions");
            e.HasKey(x => x.DefinitionId);
            e.Property(x => x.DefinitionId).HasColumnName(Columns.DefinitionId);
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.Name).HasMaxLength(512).HasColumnName(Columns.Name);
            e.Property(x => x.SourceYaml).HasColumnName(Columns.SourceYaml);
            e.Property(x => x.CompiledJson).HasColumnName(Columns.CompiledJson);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.Property(x => x.UpdatedAt).HasColumnName(Columns.UpdatedAt);
            e.HasOne<TenantRow>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // definitions（論理定義メタ）
        modelBuilder.Entity<DefinitionRow>(e =>
        {
            e.ToTable("definitions");
            e.HasKey(x => x.DefinitionId);
            e.Property(x => x.DefinitionId).HasColumnName(Columns.DefinitionId);
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.ProjectId).HasColumnName(Columns.ProjectId);
            e.Property(x => x.Slug).HasMaxLength(128).HasColumnName(Columns.Slug);
            e.Property(x => x.Name).HasMaxLength(512).HasColumnName(Columns.Name);
            e.Property(x => x.LatestVersion).HasColumnName(Columns.LatestVersion);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.Property(x => x.UpdatedAt).HasColumnName(Columns.UpdatedAt);
            e.Property(x => x.DeletedAt).HasColumnName(Columns.DeletedAt);
            e.HasIndex(x => new { x.ProjectId, x.Slug })
                .IsUnique()
                .HasFilter("\"deleted_at\" IS NULL");
            e.HasOne<ProjectRow>()
                .WithMany()
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<TenantRow>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // definition_versions（immutable truth）
        modelBuilder.Entity<DefinitionVersionRow>(e =>
        {
            e.ToTable("definition_versions");
            e.HasKey(x => x.DefinitionVersionId);
            e.Property(x => x.DefinitionVersionId).HasColumnName(Columns.DefinitionVersionId);
            e.Property(x => x.DefinitionId).HasColumnName(Columns.DefinitionId);
            e.Property(x => x.Version).HasColumnName(Columns.Version);
            e.Property(x => x.SourceYaml).HasColumnName(Columns.SourceYaml);
            e.Property(x => x.CompiledJson).HasColumnName(Columns.CompiledJson);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.HasIndex(x => new { x.DefinitionId, x.Version }).IsUnique();
            e.HasOne<DefinitionRow>()
                .WithMany()
                .HasForeignKey(x => x.DefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // executions (projection)
        modelBuilder.Entity<ExecutionRow>(e =>
        {
            e.ToTable("executions");
            e.HasKey(x => x.ExecutionId);
            e.Property(x => x.ExecutionId).HasColumnName(Columns.ExecutionId);
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.DefinitionId).HasColumnName(Columns.DefinitionId);
            e.Property(x => x.DefinitionVersionId).HasColumnName(Columns.DefinitionVersionId);
            e.Property(x => x.Status).HasMaxLength(64).HasColumnName(Columns.Status);
            e.HasOne<DefinitionVersionRow>()
                .WithMany()
                .HasForeignKey(x => x.DefinitionVersionId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<TenantRow>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.StartedAt).HasColumnName(Columns.StartedAt);
            e.Property(x => x.UpdatedAt).HasColumnName(Columns.UpdatedAt);
            e.Property(x => x.CancelRequested).HasColumnName(Columns.CancelRequested);
            e.Property(x => x.RestartLost).HasColumnName(Columns.RestartLost);
            e.Property(x => x.SecuritySnapshotJson).HasColumnName(Columns.SecuritySnapshotJson);

            // 実行の一覧の sortBy=startedAt と開始日時の期間の絞り込み（テナント内）に使う。
            e.HasIndex(x => new { x.TenantId, x.StartedAt });

            // 定義の一覧で、定義ごとの最後の実行（開始日時が最大のルートの実行）を選ぶときに使う。
            e.HasIndex(x => new { x.DefinitionId, x.StartedAt });
        });

        // event_store: カラムはスネークケース
        modelBuilder.Entity<EventStoreRow>(e =>
        {
            e.ToTable("event_store");
            e.HasKey(x => new { x.ExecutionId, x.Seq });
            e.HasIndex(x => x.EventId).IsUnique();
            e.Property(x => x.EventId).HasColumnName(Columns.EventId);
            e.Property(x => x.ExecutionId).HasColumnName(Columns.ExecutionId);
            e.Property(x => x.Seq).HasColumnName(Columns.Seq);
            e.Property(x => x.Type).HasMaxLength(128).HasColumnName(Columns.Type);
            e.Property(x => x.OccurredAt).HasColumnName(Columns.OccurredAt);
            e.Property(x => x.ActorKind).HasMaxLength(32).HasColumnName(Columns.ActorKind);
            e.Property(x => x.ActorId).HasMaxLength(256).HasColumnName(Columns.ActorId);
            e.Property(x => x.CorrelationId).HasMaxLength(256).HasColumnName(Columns.CorrelationId);
            e.Property(x => x.CausationId).HasColumnName(Columns.CausationId);
            e.Property(x => x.SchemaVersion).HasColumnName(Columns.SchemaVersion);
            e.Property(x => x.PayloadJson).HasColumnName(Columns.PayloadJson);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
        });

        // execution_graph_snapshots
        modelBuilder.Entity<ExecutionGraphSnapshotRow>(e =>
        {
            e.ToTable("execution_graph_snapshots");
            e.HasKey(x => x.ExecutionId);
            e.Property(x => x.ExecutionId).HasColumnName(Columns.ExecutionId);
            e.Property(x => x.GraphJson).HasColumnName(Columns.GraphJson);
            e.Property(x => x.UpdatedAt).HasColumnName(Columns.UpdatedAt);
            e.Property(x => x.ProjectedSeq).HasColumnName(Columns.ProjectedSeq);
            e.Property(x => x.OwnerGeneration).HasColumnName(Columns.OwnerGeneration);
        });

        // execution_cursors（operational projection）
        modelBuilder.Entity<ExecutionCursorRow>(e =>
        {
            e.ToTable("execution_cursors");
            e.HasKey(x => x.ExecutionId);
            e.Property(x => x.ExecutionId).HasColumnName(Columns.ExecutionId);
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.CurrentNodeId).HasMaxLength(64).HasColumnName(Columns.CurrentNodeId);
            e.Property(x => x.CurrentRuntimeId).HasMaxLength(128).HasColumnName(Columns.CurrentRuntimeId);
            e.Property(x => x.CurrentWorkerId).HasMaxLength(128).HasColumnName(Columns.CurrentWorkerId);
            e.Property(x => x.State).HasMaxLength(32).HasColumnName(Columns.State);
            e.Property(x => x.UpdatedAt).HasColumnName(Columns.UpdatedAt);

            e.HasOne<ExecutionRow>()
                .WithMany()
                .HasForeignKey(x => x.ExecutionId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne<TenantRow>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // execution_waits（durable wait のみ。1 Wait = 1 行 + allowed_events jsonb）
        modelBuilder.Entity<ExecutionWaitRow>(e =>
        {
            e.ToTable("execution_waits");
            e.HasKey(x => new { x.ExecutionId, x.NodeId });
            e.Property(x => x.ExecutionId).HasColumnName(Columns.ExecutionId);
            e.Property(x => x.NodeId).HasMaxLength(64).HasColumnName(Columns.NodeId);
            e.Property(x => x.WaitKind).HasConversion<string>().HasMaxLength(32).HasColumnName(Columns.WaitKind);
            e.Property(x => x.AllowedEvents)
                .HasColumnName(Columns.AllowedEvents)
                .HasColumnType(ColumnTypes.Jsonb)
                .HasConversion(
                    v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                    v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions?)null)
                         ?? (IReadOnlyList<string>)Array.Empty<string>(),
                    new ValueComparer<IReadOnlyList<string>>(
                        (left, right) =>
                            (left ?? Array.Empty<string>()).SequenceEqual(right ?? Array.Empty<string>(), StringComparer.Ordinal),
                        list => list.Aggregate(
                            0,
                            (hash, item) => HashCode.Combine(hash, StringComparer.Ordinal.GetHashCode(item))),
                        list => list.ToList()));
            e.Property(x => x.ExpiresAt).HasColumnName(Columns.ExpiresAt);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.Ignore(x => x.Subscriptions);

            e.HasOne<ExecutionRow>()
                .WithMany()
                .HasForeignKey(x => x.ExecutionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // execution_wait_subscriptions（Wait.subscribe の購読行）
        modelBuilder.Entity<ExecutionWaitSubscriptionRow>(e =>
        {
            e.ToTable("execution_wait_subscriptions");
            e.HasKey(x => x.SubscriptionId);
            e.Property(x => x.SubscriptionId).HasColumnName(Columns.SubscriptionId);
            e.Property(x => x.ExecutionId).HasColumnName(Columns.ExecutionId);
            e.Property(x => x.NodeId).HasMaxLength(64).HasColumnName(Columns.NodeId);
            e.Property(x => x.Topic).HasMaxLength(256).IsRequired().HasColumnName(Columns.Topic);
            e.Property(x => x.CorrelationKey).HasMaxLength(256).IsRequired().HasColumnName(Columns.CorrelationKey);
            e.Property(x => x.ResumeEventName).HasMaxLength(256).IsRequired().HasColumnName(Columns.ResumeEventName);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.HasIndex(x => new { x.Topic, x.CorrelationKey });

            e.HasOne<ExecutionWaitRow>()
                .WithMany()
                .HasForeignKey(x => new { x.ExecutionId, x.NodeId })
                .OnDelete(DeleteBehavior.Cascade);
        });

        // execution_branches（Fork 物理子の親子リンク正本）
        modelBuilder.Entity<ExecutionBranchRow>(e =>
        {
            e.ToTable("execution_branches");
            e.HasKey(x => new { x.ParentExecutionId, x.ForkNodeId, x.BranchState });
            e.Property(x => x.ParentExecutionId).HasColumnName(Columns.ParentExecutionId);
            e.Property(x => x.ExecutionId).HasColumnName(Columns.ExecutionId);
            e.Property(x => x.ForkNodeId).HasMaxLength(64).HasColumnName(Columns.ForkNodeId);
            e.Property(x => x.JoinState).HasMaxLength(256).HasColumnName(Columns.JoinState);
            e.Property(x => x.BranchState).HasMaxLength(256).HasColumnName(Columns.BranchState);
            e.Property(x => x.Status).HasMaxLength(64).HasColumnName(Columns.Status);
            e.Property(x => x.OutputJson)
                .HasColumnName(Columns.OutputJson)
                .HasColumnType(ColumnTypes.Jsonb);
            e.Property(x => x.StatesJson)
                .HasColumnName(Columns.StatesJson)
                .HasColumnType(ColumnTypes.Jsonb);
            e.Property(x => x.VarsJson)
                .HasColumnName(Columns.VarsJson)
                .HasColumnType(ColumnTypes.Jsonb);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.Property(x => x.UpdatedAt).HasColumnName(Columns.UpdatedAt);
            e.HasIndex(x => x.ExecutionId).IsUnique();
            e.HasIndex(x => x.ParentExecutionId);

            e.HasOne<ExecutionRow>()
                .WithMany()
                .HasForeignKey(x => x.ParentExecutionId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne<ExecutionRow>()
                .WithMany()
                .HasForeignKey(x => x.ExecutionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // execution_runtime_checkpoints（チェックポイント文書ストアの Postgres 物理テーブル）
        modelBuilder.Entity<ExecutionCheckpointDocument>(e =>
        {
            e.ToTable("execution_runtime_checkpoints");
            e.HasKey(x => x.ExecutionId);
            e.Property(x => x.ExecutionId).HasColumnName(Columns.ExecutionId);
            e.Property(x => x.CheckpointJson).HasColumnName(Columns.CheckpointJson);
            e.Property(x => x.SchemaVersion).HasColumnName(Columns.SchemaVersion);
            e.Property(x => x.UpdatedAt).HasColumnName(Columns.UpdatedAt);
            e.Property(x => x.OwnerWorkerId).HasMaxLength(128).HasColumnName(Columns.OwnerWorkerId);
            e.Property(x => x.LeaseUntil).HasColumnName(Columns.LeaseUntil);
            e.Property(x => x.OwnerGeneration).HasColumnName(Columns.OwnerGeneration);
            e.Property(x => x.CheckpointSeq).HasColumnName(Columns.CheckpointSeq);
            e.HasIndex(x => x.LeaseUntil);

            e.HasOne<ExecutionRow>()
                .WithMany()
                .HasForeignKey(x => x.ExecutionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // execution_work_items（stateless worker 用の耐久キュー）
        modelBuilder.Entity<ExecutionWorkItemRow>(e =>
        {
            e.ToTable("execution_work_items");
            e.HasKey(x => x.WorkItemId);
            e.Property(x => x.WorkItemId).HasColumnName(Columns.WorkItemId);
            e.Property(x => x.ExecutionId).HasColumnName(Columns.ExecutionId);
            e.Property(x => x.Kind).HasMaxLength(32).HasColumnName(Columns.Kind);
            e.Property(x => x.Payload).HasColumnType(ColumnTypes.Jsonb).HasColumnName(Columns.Payload);
            e.Property(x => x.AvailableAt).HasColumnName(Columns.AvailableAt);
            e.Property(x => x.LeaseOwner).HasMaxLength(128).HasColumnName(Columns.LeaseOwner);
            e.Property(x => x.LeaseUntil).HasColumnName(Columns.LeaseUntil);
            e.Property(x => x.Attempts).HasColumnName(Columns.Attempts);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.Property(x => x.ActorKind).HasMaxLength(32).HasColumnName(Columns.ActorKind);
            e.Property(x => x.ActorId).HasMaxLength(256).HasColumnName(Columns.ActorId);
            e.Property(x => x.CorrelationId).HasMaxLength(256).HasColumnName(Columns.CorrelationId);
            e.HasIndex(x => new { x.AvailableAt, x.LeaseUntil });
            e.HasOne<ExecutionRow>()
                .WithMany()
                .HasForeignKey(x => x.ExecutionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // command_dedup（コマンド冪等制御）
        modelBuilder.Entity<CommandDedupRow>(e =>
        {
            e.ToTable("command_dedup");
            e.HasKey(x => x.DedupKey);
            e.Property(x => x.DedupKey).HasColumnName(Columns.DedupKey);
            e.Property(x => x.Endpoint).HasColumnName(Columns.Endpoint);
            e.Property(x => x.IdempotencyKey).HasColumnName(Columns.IdempotencyKey);
            e.Property(x => x.RequestHash).HasColumnName(Columns.RequestHash);
            e.Property(x => x.StatusCode).HasColumnName(Columns.StatusCode);
            e.Property(x => x.ResponseBody).HasColumnName(Columns.ResponseBody);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.Property(x => x.ExpiresAt).HasColumnName(Columns.ExpiresAt);

            // Note: ExpiresAt の DB デフォルト値（created_at + interval '24 hours'）はマイグレーションで設定する。
        });

        // event_delivery_dedup（イベント配送の冪等制御）
        modelBuilder.Entity<EventDeliveryDedupRow>(e =>
        {
            e.ToTable("event_delivery_dedup");
            e.HasKey(x => new { x.TenantId, x.ExecutionId, x.ClientEventId });
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.ExecutionId).HasColumnName(Columns.ExecutionId);
            e.Property(x => x.ClientEventId).HasColumnName(Columns.ClientEventId);
            e.Property(x => x.BatchId).HasColumnName(Columns.BatchId);
            e.Property(x => x.Status).HasMaxLength(32).HasColumnName(Columns.Status);
            e.Property(x => x.AcceptedAt).HasColumnName(Columns.AcceptedAt);
            e.Property(x => x.AppliedAt).HasColumnName(Columns.AppliedAt);
            e.Property(x => x.ErrorCode).HasMaxLength(128).HasColumnName(Columns.ErrorCode);
            e.Property(x => x.UpdatedAt).HasColumnName(Columns.UpdatedAt);

            e.HasIndex(x => new { x.TenantId, x.ExecutionId, x.BatchId });
            e.HasOne<TenantRow>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        ConfigureScheduleEntities(modelBuilder);
        ConfigurePrincipalResourceGrants(modelBuilder);
        ConfigureAuditRecords(modelBuilder);

        ConfigureTenantScopedFilters(modelBuilder);
        ConfigureSecurityEntities(modelBuilder);
    }

    /// <summary>定期実行ジョブと枠結果のテーブル。</summary>
    private static void ConfigureScheduleEntities(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ExecutionScheduleRow>(e =>
        {
            e.ToTable("schedules", table =>
            {
                table.HasCheckConstraint(
                    "ck_schedules_job_shape",
                    """
                    (job_key IS NULL AND definition_id IS NOT NULL AND run_as_principal_id IS NOT NULL)
                    OR (job_key IS NOT NULL AND definition_id IS NULL AND run_as_principal_id IS NULL AND input_json IS NULL)
                    """);
                table.HasCheckConstraint(
                    "ck_schedules_job_key",
                    "job_key IS NULL OR job_key = 'stuck-execution-report'");
            });
            e.HasKey(x => x.ScheduleId);
            e.Property(x => x.ScheduleId).HasColumnName(Columns.ScheduleId);
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.JobKey).HasMaxLength(64).HasColumnName(Columns.JobKey);
            e.Property(x => x.DefinitionId).HasColumnName(Columns.DefinitionId);
            e.Property(x => x.DefinitionVersionId).HasColumnName(Columns.DefinitionVersionId);
            e.Property(x => x.RunAsPrincipalId).HasColumnName(Columns.RunAsPrincipalId);
            e.Property(x => x.CreatedByPrincipalId).HasColumnName(Columns.CreatedByPrincipalId);
            e.Property(x => x.Name).HasMaxLength(128).HasColumnName(Columns.Name);
            e.Property(x => x.CronExpression).HasMaxLength(128).HasColumnName(Columns.CronExpression);
            e.Property(x => x.TimeZone).HasMaxLength(64).HasColumnName(Columns.TimeZone);
            e.Property(x => x.OverlapPolicy).HasMaxLength(16).HasColumnName(Columns.OverlapPolicy);
            e.Property(x => x.InputJson).HasColumnName(Columns.InputJson);
            e.Property(x => x.Enabled).HasColumnName(Columns.Enabled);
            e.Property(x => x.DeletedAt).HasColumnName(Columns.DeletedAt);
            e.Property(x => x.NextFireAt).HasColumnName(Columns.NextFireAt);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.Property(x => x.UpdatedAt).HasColumnName(Columns.UpdatedAt);
            e.HasIndex(x => new { x.TenantId, x.Name })
                .IsUnique()
                .HasFilter("\"job_key\" IS NULL AND \"deleted_at\" IS NULL");
            e.HasIndex(x => new { x.TenantId, x.JobKey })
                .IsUnique()
                .HasFilter("\"job_key\" IS NOT NULL AND \"deleted_at\" IS NULL");
            e.HasIndex(x => new { x.Enabled, x.DeletedAt, x.NextFireAt });
            e.HasIndex(x => x.TenantId);
            e.HasOne<TenantRow>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ExecutionScheduleRunRow>(e =>
        {
            e.ToTable("schedule_runs");
            e.HasKey(x => x.ScheduleRunId);
            e.Property(x => x.ScheduleRunId).HasColumnName(Columns.ScheduleRunId);
            e.Property(x => x.ScheduleId).HasColumnName(Columns.ScheduleId);
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.ScheduledFireAt).HasColumnName(Columns.ScheduledFireAt);
            e.Property(x => x.Manual).HasColumnName(Columns.Manual);
            e.Property(x => x.Outcome).HasMaxLength(32).HasColumnName(Columns.Outcome);
            e.Property(x => x.ExecutionId).HasColumnName(Columns.ExecutionId);
            e.Property(x => x.ErrorCode).HasMaxLength(64).HasColumnName(Columns.ErrorCode);
            e.Property(x => x.SummaryJson).HasColumnName(Columns.SummaryJson);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.HasIndex(x => new { x.ScheduleId, x.ScheduledFireAt })
                .IsUnique()
                .HasFilter("\"scheduled_fire_at\" IS NOT NULL");
            e.HasOne<ExecutionScheduleRow>()
                .WithMany()
                .HasForeignKey(x => x.ScheduleId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne<TenantRow>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    /// <summary>
    /// Principal の実行リソース許可。主キー順は Principal と種別の参照を兼ねる。
    /// </summary>
    private static void ConfigurePrincipalResourceGrants(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PrincipalResourceGrantRow>(e =>
        {
            e.ToTable("principal_resource_grants", table =>
            {
                table.HasCheckConstraint(
                    "ck_principal_resource_grants_resource_kind",
                    "resource_kind IN ('project', 'definition')");
            });
            e.HasKey(x => new { x.PrincipalId, x.ResourceKind, x.ResourceId });
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.PrincipalId).HasColumnName(Columns.PrincipalId);
            e.Property(x => x.ResourceKind)
                .HasMaxLength(PrincipalResourceGrantKinds.MaxLength)
                .HasColumnName(Columns.ResourceKind);
            e.Property(x => x.ResourceId).HasColumnName(Columns.ResourceId);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.HasIndex(x => x.TenantId);
            e.HasOne<PrincipalRow>()
                .WithMany()
                .HasForeignKey(x => x.PrincipalId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne<TenantRow>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    /// <summary>
    /// 管理操作の監査記録。テナントと連番の索引で、テナント内を連番順に読めるようにする。
    /// </summary>
    private static void ConfigureAuditRecords(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AuditRecordRow>(e =>
        {
            e.ToTable("audit_records");
            e.HasKey(x => x.AuditRecordId);
            e.Property(x => x.AuditRecordId).HasColumnName(Columns.AuditRecordId);
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.Seq).HasColumnName(Columns.Seq).UseIdentityByDefaultColumn();
            e.Property(x => x.OccurredAt).HasColumnName(Columns.OccurredAt);
            e.Property(x => x.ActorKind).HasMaxLength(32).HasColumnName(Columns.ActorKind);
            e.Property(x => x.ActorId).HasMaxLength(256).HasColumnName(Columns.ActorId);
            e.Property(x => x.CorrelationId).HasMaxLength(256).HasColumnName(Columns.CorrelationId);
            e.Property(x => x.Operation).HasMaxLength(128).HasColumnName(Columns.Operation);
            e.Property(x => x.TargetKind).HasMaxLength(64).HasColumnName(Columns.TargetKind);
            e.Property(x => x.TargetId).HasMaxLength(256).HasColumnName(Columns.TargetId);
            e.Property(x => x.ProjectId).HasColumnName(Columns.ProjectId);
            e.Property(x => x.PayloadJson).HasColumnType(ColumnTypes.Jsonb).HasColumnName(Columns.PayloadJson);
            e.Property(x => x.SchemaVersion).HasColumnName(Columns.SchemaVersion);
            e.HasIndex(x => x.Seq).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.Seq });
            e.HasOne<TenantRow>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    /// <summary>
    /// テナントスコープ行は <see cref="ITenantContext.TenantId"/> のみで fail-closed フィルタする。
    /// </summary>
    private void ConfigureTenantScopedFilters(ModelBuilder modelBuilder) =>
        ConfigureTenantIdEntityFilters(modelBuilder);

    private void ConfigureTenantIdEntityFilters(ModelBuilder modelBuilder)
    {
        ConfigureCoreTenantIdEntityFilters(modelBuilder);
        ConfigureScheduleTenantIdEntityFilters(modelBuilder);
        ConfigureSecurityTenantIdEntityFilters(modelBuilder);
        ConfigureNotificationSmtpTenantIdEntityFilter(modelBuilder);
        ConfigureLimitOverrideTenantIdEntityFilter(modelBuilder);
        ConfigureActionBindingTenantIdEntityFilter(modelBuilder);
        ConfigureAuditRecordTenantIdEntityFilter(modelBuilder);
    }

    /// <summary>audit_records のテナント query filter。別テナントの監査記録を読ませない。</summary>
    private void ConfigureAuditRecordTenantIdEntityFilter(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<AuditRecordRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));

    private void ConfigureCoreTenantIdEntityFilters(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TenantRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));

        modelBuilder.Entity<WorkflowDefinitionRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));

        modelBuilder.Entity<DefinitionRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));

        modelBuilder.Entity<ExecutionRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));

        modelBuilder.Entity<ExecutionCursorRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));

        modelBuilder.Entity<EventDeliveryDedupRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));
    }

    /// <summary>schedules / schedule_runs のテナント query filter。</summary>
    private void ConfigureScheduleTenantIdEntityFilters(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ExecutionScheduleRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));

        modelBuilder.Entity<ExecutionScheduleRunRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));
    }

    private void ConfigureSecurityTenantIdEntityFilters(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PrincipalRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));

        modelBuilder.Entity<UserRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));

        modelBuilder.Entity<GroupRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));

        modelBuilder.Entity<ServiceAccountRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));

        modelBuilder.Entity<ApiKeyRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));

        modelBuilder.Entity<ProjectRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));

        modelBuilder.Entity<PrincipalResourceGrantRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));
    }

    /// <summary>通知 SMTP のテナント query filter。</summary>
    private void ConfigureNotificationSmtpTenantIdEntityFilter(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TenantNotificationSmtpRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));
    }

    /// <summary>テナント上限の上書きのテナント query filter。</summary>
    private void ConfigureLimitOverrideTenantIdEntityFilter(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TenantLimitOverrideRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));
    }

    /// <summary>Action バインディングのテナント query filter。</summary>
    private void ConfigureActionBindingTenantIdEntityFilter(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TenantActionBindingRow>().HasQueryFilter(e =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && e.TenantId == _tenantAccessor.TenantId));
        modelBuilder.Entity<TenantActionBindingActionRow>().HasQueryFilter(action =>
            !_queryFilterOptions.IsEnabled ||
            (_tenantAccessor.IsResolved && action.Binding!.TenantId == _tenantAccessor.TenantId));
    }

    private static void ConfigureSecurityEntities(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TenantRow>(e =>
        {
            e.ToTable("tenants");
            e.HasKey(x => x.TenantId);
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.TenantKey).HasMaxLength(64).HasColumnName(Columns.TenantKey);
            e.HasIndex(x => x.TenantKey).IsUnique();
            e.Property(x => x.DisplayName).HasMaxLength(256).HasColumnName(Columns.DisplayName);
            e.Property(x => x.Lifecycle).HasConversion<string>().HasMaxLength(32).HasColumnName(Columns.Lifecycle);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.Property(x => x.UpdatedAt).HasColumnName(Columns.UpdatedAt);
        });

        modelBuilder.Entity<PermissionDefinitionRow>(e =>
        {
            e.ToTable("permission_definitions");
            e.HasKey(x => x.PermissionDefinitionId);
            e.Property(x => x.PermissionDefinitionId).HasColumnName(Columns.PermissionDefinitionId);
            e.Property(x => x.PermissionKey).HasMaxLength(128).HasColumnName(Columns.PermissionKey);
            e.HasIndex(x => x.PermissionKey).IsUnique();
            e.Property(x => x.DisplayLabel).HasMaxLength(256).HasColumnName(Columns.DisplayLabel);
            e.Property(x => x.DisplayKey).HasMaxLength(128).HasColumnName(Columns.DisplayKey);
            e.Property(x => x.OwnerType).HasMaxLength(64).HasColumnName(Columns.OwnerType);
            e.Property(x => x.OwnerKey).HasMaxLength(128).HasColumnName(Columns.OwnerKey);
            e.Property(x => x.IsSystem).HasColumnName(Columns.IsSystem);
            e.Property(x => x.IsDeprecated).HasColumnName(Columns.IsDeprecated);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
        });

        modelBuilder.Entity<PrincipalRow>(e =>
        {
            e.ToTable("principals");
            e.HasKey(x => x.PrincipalId);
            e.Property(x => x.PrincipalId).HasColumnName(Columns.PrincipalId);
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.PrincipalScope).HasConversion<string>().HasMaxLength(32).HasColumnName(Columns.PrincipalScope);
            e.Property(x => x.PrincipalType).HasConversion<string>().HasMaxLength(32).HasColumnName(Columns.PrincipalType);
            e.Property(x => x.DisplayName).HasMaxLength(256).HasColumnName(Columns.DisplayName);
            e.Property(x => x.IsSystem).HasColumnName(Columns.IsSystem);
            e.Property(x => x.IsActive).HasColumnName(Columns.IsActive);
            e.Property(x => x.DisabledAt).HasColumnName(Columns.DisabledAt);
            e.Property(x => x.DeletedAt).HasColumnName(Columns.DeletedAt);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.Property(x => x.UpdatedAt).HasColumnName(Columns.UpdatedAt);
        });

        modelBuilder.Entity<UserPrincipalRow>(e =>
        {
            e.ToTable("user_principals");
            e.HasKey(x => x.PrincipalId);
            e.Property(x => x.PrincipalId).HasColumnName(Columns.PrincipalId);
            e.Property(x => x.UserId).HasColumnName(Columns.UserId);
        });

        modelBuilder.Entity<UserRow>(e =>
        {
            e.ToTable("users");
            e.HasKey(x => x.UserId);
            e.Property(x => x.UserId).HasColumnName(Columns.UserId);
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.Username).HasMaxLength(UsernameConstraints.MaxLength).HasColumnName(Columns.Username);
            e.HasIndex(x => new { x.TenantId, x.Username }).IsUnique();
            e.Property(x => x.Email).HasMaxLength(UserEmailConstraints.MaxLength).HasColumnName(Columns.Email);
            e.HasIndex(x => new { x.TenantId, x.Email })
                .IsUnique()
                .HasFilter("\"email\" IS NOT NULL");
            e.Property(x => x.PasswordHash).HasColumnName(Columns.PasswordHash);
            e.Property(x => x.IsTenantAdmin).HasColumnName(Columns.IsTenantAdmin);
            e.Property(x => x.IsPlatformAdmin).HasColumnName(Columns.IsPlatformAdmin);
            e.Property(x => x.IsActive).HasColumnName(Columns.IsActive);
            e.Property(x => x.DisabledAt).HasColumnName(Columns.DisabledAt);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.Property(x => x.UpdatedAt).HasColumnName(Columns.UpdatedAt);
        });

        modelBuilder.Entity<GroupRow>(e =>
        {
            e.ToTable("groups");
            e.HasKey(x => x.GroupId);
            e.Property(x => x.GroupId).HasColumnName(Columns.GroupId);
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.Name).HasMaxLength(128).HasColumnName(Columns.Name);
            e.Property(x => x.IsSystem).HasColumnName(Columns.IsSystem);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.Property(x => x.UpdatedAt).HasColumnName(Columns.UpdatedAt);
            e.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
        });

        modelBuilder.Entity<GroupPermissionRow>(e =>
        {
            e.ToTable("group_permissions");
            e.HasKey(x => new { x.GroupId, x.PermissionKey });
            e.Property(x => x.GroupId).HasColumnName(Columns.GroupId);
            e.Property(x => x.PermissionKey).HasMaxLength(128).HasColumnName(Columns.PermissionKey);
        });

        modelBuilder.Entity<UserGroupMemberRow>(e =>
        {
            e.ToTable("user_group_members");
            e.HasKey(x => new { x.UserId, x.GroupId });
            e.Property(x => x.UserId).HasColumnName(Columns.UserId);
            e.Property(x => x.GroupId).HasColumnName(Columns.GroupId);
        });

        modelBuilder.Entity<ServiceAccountRow>(e =>
        {
            e.ToTable("service_accounts");
            e.HasKey(x => x.ServiceAccountId);
            e.Property(x => x.ServiceAccountId).HasColumnName(Columns.ServiceAccountId);
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.PrincipalId).HasColumnName(Columns.PrincipalId);
            e.Property(x => x.Name).HasMaxLength(128).HasColumnName(Columns.Name);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
        });

        modelBuilder.Entity<ServiceAccountGroupMemberRow>(e =>
        {
            e.ToTable("service_account_group_members");
            e.HasKey(x => new { x.ServiceAccountId, x.GroupId });
            e.Property(x => x.ServiceAccountId).HasColumnName(Columns.ServiceAccountId);
            e.Property(x => x.GroupId).HasColumnName(Columns.GroupId);
        });

        modelBuilder.Entity<ApiKeyRow>(e =>
        {
            e.ToTable("api_keys");
            e.HasKey(x => x.ApiKeyId);
            e.Property(x => x.ApiKeyId).HasColumnName(Columns.ApiKeyId);
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.PrincipalId).HasColumnName(Columns.PrincipalId);
            e.Property(x => x.KeyPrefix).HasMaxLength(16).HasColumnName(Columns.KeyPrefix);
            e.Property(x => x.KeyHash).HasMaxLength(128).HasColumnName(Columns.KeyHash);
            e.Property(x => x.AllowedScopesJson).HasColumnName(Columns.AllowedScopesJson);
            e.Property(x => x.ExpiresAt).HasColumnName(Columns.ExpiresAt);
            e.Property(x => x.LastUsedAt).HasColumnName(Columns.LastUsedAt);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.HasIndex(x => new { x.TenantId, x.KeyPrefix });
        });

        modelBuilder.Entity<ProjectRow>(e =>
        {
            e.ToTable("projects");
            e.HasKey(x => x.ProjectId);
            e.Property(x => x.ProjectId).HasColumnName(Columns.ProjectId);
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.Slug).HasMaxLength(128).HasColumnName(Columns.Slug);
            e.Property(x => x.DisplayName).HasMaxLength(256).HasColumnName(Columns.DisplayName);
            e.Property(x => x.Description).HasColumnName(Columns.Description);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.HasIndex(x => new { x.TenantId, x.Slug }).IsUnique();
            e.HasOne<TenantRow>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ProjectAccessRow>(e =>
        {
            e.ToTable("project_accesses");
            e.HasKey(x => new { x.ProjectId, x.PrincipalId });
            e.Property(x => x.ProjectId).HasColumnName(Columns.ProjectId);
            e.Property(x => x.PrincipalId).HasColumnName(Columns.PrincipalId);
            e.Property(x => x.Role).HasConversion<string>().HasMaxLength(32).HasColumnName(Columns.Role);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.HasOne<ProjectRow>()
                .WithMany()
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne<PrincipalRow>()
                .WithMany()
                .HasForeignKey(x => x.PrincipalId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<LoginFailureLockRow>(e =>
        {
            e.ToTable("login_failure_locks");
            e.HasKey(x => new { x.TenantKey, x.Username });
            e.Property(x => x.TenantKey).HasMaxLength(64).HasColumnName(Columns.TenantKey);
            e.Property(x => x.Username).HasMaxLength(UsernameConstraints.MaxLength).HasColumnName(Columns.Username);
            e.Property(x => x.LockedUntil).HasColumnName(Columns.LockedUntil);
            e.HasIndex(x => x.LockedUntil);
        });

        modelBuilder.Entity<LoginFailureAttemptRow>(e =>
        {
            e.ToTable("login_failure_attempts");
            e.HasKey(x => x.AttemptId);
            e.Property(x => x.AttemptId).HasColumnName(Columns.AttemptId);
            e.Property(x => x.TenantKey).HasMaxLength(64).HasColumnName(Columns.TenantKey);
            e.Property(x => x.Username).HasMaxLength(UsernameConstraints.MaxLength).HasColumnName(Columns.Username);
            e.Property(x => x.FailedAt).HasColumnName(Columns.FailedAt);
            e.HasIndex(x => new { x.TenantKey, x.Username, x.FailedAt });
            e.HasOne<LoginFailureLockRow>()
                .WithMany()
                .HasForeignKey(x => new { x.TenantKey, x.Username })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TenantNotificationSmtpRow>(e =>
        {
            e.ToTable("tenant_notification_smtp");
            e.HasKey(x => x.TenantId);
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.Host).HasMaxLength(255).HasColumnName(Columns.Host);
            e.Property(x => x.Port).HasColumnName(Columns.Port);
            e.Property(x => x.SmtpUser).HasMaxLength(256).HasColumnName(Columns.SmtpUser);
            e.Property(x => x.PasswordProtected).HasColumnName(Columns.PasswordProtected);
            e.Property(x => x.DefaultFrom).HasMaxLength(256).HasColumnName(Columns.DefaultFrom);
            e.Property(x => x.UpdatedAt).HasColumnName(Columns.UpdatedAt);
            e.HasOne<TenantRow>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TenantLimitOverrideRow>(e =>
        {
            e.ToTable("tenant_limit_overrides");
            e.HasKey(x => new { x.TenantId, x.LimitKey });
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.LimitKey).HasMaxLength(64).HasColumnName(Columns.LimitKey);
            e.Property(x => x.ValueNumeric).HasPrecision(10, 2).HasColumnName(Columns.ValueNumeric);
            e.Property(x => x.UpdatedAt).HasColumnName(Columns.UpdatedAt);
            e.HasOne<TenantRow>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TenantActionBindingRow>(e =>
        {
            e.ToTable("tenant_action_bindings", table =>
            {
                table.HasCheckConstraint(
                    "CK_tenant_action_bindings_kind_value",
                    "(kind = 'variable' AND value_plaintext IS NOT NULL AND value_protected IS NULL) OR (kind = 'secret' AND value_plaintext IS NULL AND value_protected IS NOT NULL)");
            });
            e.HasKey(x => x.BindingId);
            e.Property(x => x.BindingId).HasColumnName(Columns.BindingId);
            e.Property(x => x.TenantId).HasColumnName(Columns.TenantId);
            e.Property(x => x.Name).HasMaxLength(64).HasColumnName(Columns.Name);
            e.Property(x => x.Kind).HasMaxLength(16).HasColumnName(Columns.Kind);
            e.Property(x => x.ValuePlaintext).HasColumnName(Columns.ValuePlaintext);
            e.Property(x => x.ValueProtected).HasColumnName(Columns.ValueProtected);
            e.Property(x => x.CreatedAt).HasColumnName(Columns.CreatedAt);
            e.Property(x => x.UpdatedAt).HasColumnName(Columns.UpdatedAt);
            e.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
            e.HasOne<TenantRow>()
                .WithMany()
                .HasForeignKey(x => x.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x => x.AllowedActions)
                .WithOne(x => x.Binding!)
                .HasForeignKey(x => x.BindingId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TenantActionBindingActionRow>(e =>
        {
            e.ToTable("tenant_action_binding_actions");
            e.HasKey(x => new { x.BindingId, x.ActionId });
            e.Property(x => x.BindingId).HasColumnName(Columns.BindingId);
            e.Property(x => x.ActionId).HasMaxLength(256).HasColumnName(Columns.ActionId);
        });
    }
}
