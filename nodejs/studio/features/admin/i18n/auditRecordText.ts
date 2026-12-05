import type { AdminFeatureUiText } from "./types";

type AuditRecordText = AdminFeatureUiText["admin"]["auditRecords"];

type LocaleCopy = {
  readonly en: string;
  readonly ja: string;
};

/**
 * 監査記録の画面の文言。
 * 英語と日本語は同じキーに並べ、locale ごとのオブジェクト複製を避ける。
 * Actor は「操作者」と書く（「実行者」は Project ロールと実行の UI 語に紛れる）。
 */
const auditRecordCopy = {
  title: { en: "Audit records", ja: "監査記録" },
  description: {
    en: "Who changed what and when in this tenant, newest first. Reading this page is not recorded.",
    ja: "このテナントで、誰がいつ何を変えたかを新しい順に表示します。この画面を見たことは記録しません。"
  },
  filterTitle: { en: "Filters", ja: "絞り込み" },
  operationLabel: { en: "Operation", ja: "操作" },
  allOperations: { en: "All operations", ja: "すべての操作" },
  projectLabel: { en: "Project", ja: "プロジェクト" },
  allProjects: { en: "All projects", ja: "すべてのプロジェクト" },
  occurredFromLabel: { en: "From", ja: "開始日" },
  occurredToLabel: { en: "To (inclusive)", ja: "終了日（この日を含む）" },
  actorLabel: { en: "Actor", ja: "操作者" },
  allActors: { en: "All actors", ja: "すべての操作者" },
  filterByActor: { en: "Show this actor's records", ja: "この操作者で絞る" },
  filterByTarget: { en: "Show this target's records", ja: "この対象で絞る" },
  targetKindLabel: { en: "Target type", ja: "対象の種類" },
  allTargetKinds: { en: "All types", ja: "すべての種類" },
  targetIdLabel: { en: "Target ID", ja: "対象の ID" },
  correlationIdLabel: { en: "Correlation ID", ja: "相関 ID" },
  applyFilters: { en: "Apply", ja: "絞り込む" },
  invalidDateRange: { en: "The start date must not be after the end date.", ja: "開始日は終了日より後にできません。" },
  occurredAtColumn: { en: "Occurred at", ja: "発生日時" },
  actorColumn: { en: "Actor", ja: "操作者" },
  operationColumn: { en: "Operation", ja: "操作" },
  targetColumn: { en: "Target", ja: "対象" },
  showDetail: { en: "Details", ja: "詳細" },
  hideDetail: { en: "Hide", ja: "閉じる" },
  correlationIdDetail: { en: "Correlation ID", ja: "相関 ID" },
  projectIdDetail: { en: "Project ID", ja: "プロジェクト ID" },
  actorIdDetail: { en: "Actor ID", ja: "操作者の ID" },
  changesTitle: { en: "Changes", ja: "変更した値" },
  fieldColumn: { en: "Field", ja: "項目" },
  beforeColumn: { en: "Before", ja: "変更前" },
  afterColumn: { en: "After", ja: "変更後" },
  changedFieldsTitle: { en: "Changed fields without values", ja: "値を残さない項目" },
  changedFieldsHint: {
    en: "These fields were changed, but their values are not recorded (passwords, keys, secrets and similar).",
    ja: "変えたことだけを記録し、値は残していない項目です（パスワード・キー・シークレットなど）。"
  },
  otherPayloadTitle: { en: "Other details", ja: "その他の内容" },
  noPayload: { en: "No details were recorded.", ja: "記録された内容はありません。" },
  empty: { en: "No audit records match.", ja: "条件に合う監査記録はありません。" },
  loadFailed: { en: "Failed to load audit records.", ja: "監査記録の読み込みに失敗しました。" },
  retry: { en: "Retry", ja: "再試行" },
  paginationLabel: { en: "Audit record pages", ja: "監査記録のページ" }
} as const satisfies Record<string, LocaleCopy>;

/** 操作名の表示。キーは `AuditOperations` の値。 */
const operationCopy = {
  "user.created": { en: "User created", ja: "ユーザーを作成" },
  "user.updated": { en: "User updated", ja: "ユーザーを更新" },
  "user.password_reset": { en: "User password reset", ja: "ユーザーのパスワードを再設定" },
  "user.password_changed": { en: "Own password changed", ja: "自分のパスワードを変更" },
  "group.created": { en: "Group created", ja: "グループを作成" },
  "group.members_replaced": { en: "Group members replaced", ja: "グループのメンバーを置換" },
  "group.permissions_replaced": { en: "Group permissions replaced", ja: "グループの権限を置換" },
  "api_key.issued": { en: "API key issued", ja: "API キーを発行" },
  "api_key.revoked": { en: "API key revoked", ja: "API キーを失効" },
  "service_account.created": { en: "Service account created", ja: "サービスアカウントを作成" },
  "service_account.updated": { en: "Service account updated", ja: "サービスアカウントを更新" },
  "resource_grants.replaced": { en: "Resource grants replaced", ja: "操作できる定義を置換" },
  "notification_smtp.replaced": { en: "Notification email replaced", ja: "通知メールの設定を置換" },
  "notification_smtp.deleted": { en: "Notification email deleted", ja: "通知メールの設定を削除" },
  "action_binding.created": { en: "Action binding created", ja: "アクションバインディングを作成" },
  "action_binding.updated": { en: "Action binding updated", ja: "アクションバインディングを更新" },
  "action_binding.deleted": { en: "Action binding deleted", ja: "アクションバインディングを削除" },
  "project.created": { en: "Project created", ja: "プロジェクトを作成" },
  "project.updated": { en: "Project updated", ja: "プロジェクトを更新" },
  "project.member_set": { en: "Project member set", ja: "プロジェクトのメンバーを設定" },
  "project.member_removed": { en: "Project member removed", ja: "プロジェクトのメンバーを外す" },
  "schedule.created": { en: "Schedule created", ja: "定期実行を作成" },
  "schedule.updated": { en: "Schedule updated", ja: "定期実行を更新" },
  "schedule.deleted": { en: "Schedule deleted", ja: "定期実行を削除" },
  "schedule.run_requested": { en: "Schedule run requested", ja: "定期実行を手動で実行" },
  "definition.created": { en: "Definition created", ja: "定義を作成" },
  "definition.version_published": { en: "Definition version published", ja: "定義の版を公開" },
  "definition.deleted": { en: "Definition deleted", ja: "定義を削除" },
  "definition.restored": { en: "Definition restored", ja: "定義を復元" }
} as const satisfies Record<string, LocaleCopy>;

/** Actor の種類の表示。キーは `AuditActorKinds` の値。 */
const actorKindCopy = {
  user: { en: "User", ja: "ユーザー" },
  service_account: { en: "Service account", ja: "サービスアカウント" },
  system: { en: "Statevia (system)", ja: "Statevia（システム）" },
  scheduler: { en: "Schedule", ja: "定期実行" },
  external: { en: "External", ja: "外部" }
} as const satisfies Record<string, LocaleCopy>;

/** 対象の種類の表示。キーは `AuditTargetKinds` の値。 */
const targetKindCopy = {
  user: { en: "User", ja: "ユーザー" },
  group: { en: "Group", ja: "グループ" },
  api_key: { en: "API key", ja: "API キー" },
  service_account: { en: "Service account", ja: "サービスアカウント" },
  notification_smtp: { en: "Notification email", ja: "通知メールの設定" },
  action_binding: { en: "Action binding", ja: "アクションバインディング" },
  project: { en: "Project", ja: "プロジェクト" },
  schedule: { en: "Schedule", ja: "定期実行" },
  definition: { en: "Definition", ja: "定義" }
} as const satisfies Record<string, LocaleCopy>;

/**
 * 監査記録の画面の文言を locale で選ぶ。
 * @param locale 表示言語。
 * @returns 画面文言。
 */
export function auditRecordText(locale: "en" | "ja"): AuditRecordText {
  const pick = (copy: Readonly<Record<string, LocaleCopy>>) =>
    Object.fromEntries(Object.entries(copy).map(([key, entry]) => [key, entry[locale]]));
  const base = pick(auditRecordCopy) as Record<keyof typeof auditRecordCopy, string>;
  return {
    ...base,
    actorIdOption: (actorId) => `ID: ${actorId}`,
    pageLabel: (page, totalCount) =>
      locale === "ja" ? `${page} ページ目（全 ${totalCount} 件）` : `Page ${page} (${totalCount} total)`,
    operations: pick(operationCopy),
    actorKinds: pick(actorKindCopy),
    targetKinds: pick(targetKindCopy)
  };
}
