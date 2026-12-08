import {
  definitionsUiTextJa,
  type DefinitionsFeatureUiText,
} from "@/features/definitions/i18n";
import {
  authUiTextJa,
  type AuthFeatureUiText,
} from "@/features/auth/i18n";
import {
  adminUiTextJa,
  type AdminFeatureUiText,
} from "@/features/admin/i18n";
import {
  dashboardUiTextJa,
  type DashboardFeatureUiText,
} from "@/features/dashboard/i18n";
import {
  definitionEditorUiTextJa,
  type DefinitionEditorFeatureUiText,
} from "@/features/definition-editor/i18n";
import {
  executionsUiTextJa,
  type ExecutionsFeatureUiText,
} from "@/features/executions/i18n";
import {
  projectsUiTextJa,
  type ProjectsFeatureUiText,
} from "@/features/projects/i18n";
import {
  schedulesUiTextJa,
  type SchedulesFeatureUiText,
} from "@/features/schedules/i18n";
import { actionCatalogUiTextJa, type ActionCatalogUiText } from "./actionCatalogUiText";

export type UiText = DefinitionsFeatureUiText &
  AuthFeatureUiText &
  AdminFeatureUiText &
  DashboardFeatureUiText &
  DefinitionEditorFeatureUiText &
  ExecutionsFeatureUiText &
  ProjectsFeatureUiText &
  SchedulesFeatureUiText & {
  actionCatalog: ActionCatalogUiText;
  actionLinks: {
    aria: {
      navigation: string;
    };

  },
  navigation: {
    dashboard: string;
    definitions: string;
    executions: string;
    schedules: string;
    projectMembers: string;
    projectCreate: string;
    adminUsers: string;
    adminGroups: string;
    adminApiKeys: string;
    adminServiceAccounts: string;
    adminActionBindings: string;
    adminNotificationSmtp: string;
    adminAuditRecords: string;
    adminModules: string;
    adminProjects: string;
    account: string;
    logout: string;
    /** サイドメニューのグループ見出し。キーは `NavGroupId` と一致させる。 */
    groups: {
      workflow: string;
      project: string;
      tenantAccess: string;
      tenantSettings: string;
    };
    /** サイドメニュー `<nav>` の aria-label。 */
    ariaSideNav: string;
    openMenu: string;
    closeMenu: string;
    collapse: string;
    expand: string;
    userMenu: string;

  },
  entities: {
    definition: string;
    execution: string;
    node: string;

  },
  lists: {
    executions: string;
    definitions: string;
    nodeCount: (count: number) => string;

  },
  actions: {
    load: string;
    loading: string;
    reload: string;
    cancel: string;
    resume: string;
    retry: string;
    save: string;
    sendEvent: string;
    openDetail: string;
    closeToast: string;
    viewList: string;
    viewGraph: string;

  },
  pagination: {
    prev: string;
    next: string;

  },
  labels: {
    status: string;
    nodeId: string;
    definitionId: string;
    displayId: string;
    resourceId: string;
    input: string;
    definitionEditor: string;

  },
  status: {
    edgeTypeResume: string;
    edgeTypeCancel: string;

  },
  pageState: {
    loading: string;
    empty: string;
    error: string;

  },
  /** 共通のダイアログと入力欄の文言。 */
  dialog: {
    /** ダイアログを閉じるボタンの aria-label。 */
    close: string;
    /** 削除の確認で名前の入力を求める説明。 */
    typeNameToConfirm: (name: string) => string;
    /** 必須の入力欄のマークの読み上げ。 */
    required: string;
  },
  /** パンくずリストの文言。 */
  breadcrumbs: {
    /** `<nav>` の aria-label。 */
    aria: string;
  },
  /** 一覧の絞り込みのチップの文言。 */
  /** 検索できる選択の部品（`SearchableCheckList`）。 */
  searchableCheckList: {
    /** 検索欄の aria-label。引数は一覧の名前。 */
    searchLabel: (listLabel: string) => string;
    /** 検索欄のプレースホルダ。 */
    searchPlaceholder: string;
    /** 選択の件数。 */
    selectedCount: (selected: number, total: number) => string;
    /** 検索に当てはまる項目が無いとき。 */
    noMatch: string;
    /** 保存済みに無く、今は選んでいる行の印。 */
    added: string;
    /** 保存済みにあって、今は外した行の印。 */
    removed: string;
  },
  filterChips: {
    /** チップのまとまりの aria-label。 */
    ariaLabel: string;
    /** チップの × の aria-label。引数はチップの文言。 */
    remove: (label: string) => string;
    /** 全部の条件を外すボタン。 */
    clearAll: string;
  },
  /** 状態バッジの文言。 */
  statusBadge: {
    /** 実行の状態の横に付ける待機の印（状態の値ではない）。 */
    waiting: string;
  },
  errorPrefixes: {
    unauthorized401: string;
    forbidden403: string;
    conflict409: string;
    unprocessable422: string;
    server500: string;

  },
  tenantMissingBanner: {
    noticeParts: (
      loadLabel: string,
      cancelLabel: string,
      resumeLabel: string
    ) => {
      beforePrimaryEnv: string;
      betweenEnvs: string;
      afterSecondaryEnv: string;
    };

  };
  /** テナント上限（ソフトリミット）に達して作成を拒否されたときの案内。 */
  tenantLimit: {
    title: string;
    projects: (limit: number) => string;
    definitions: (limit: number) => string;
    schedules: (limit: number) => string;
    unknownWithLimit: (limit: number) => string;
    unknown: string;
    askOperator: string;
  };
};

export const uiText: UiText = {
  ...definitionsUiTextJa,
  ...authUiTextJa,
  ...adminUiTextJa,
  ...dashboardUiTextJa,
  ...definitionEditorUiTextJa,
  ...executionsUiTextJa,
  ...projectsUiTextJa,
  ...schedulesUiTextJa,
  actionCatalog: actionCatalogUiTextJa,
  actionLinks: {
    aria: {
      navigation: "画面導線",
    },

  },
  navigation: {
    dashboard: "ダッシュボード",
    definitions: "定義",
    executions: "実行",
    schedules: "定期実行",
    projectMembers: "メンバー",
    projectCreate: "プロジェクトを作成",
    adminUsers: "ユーザー管理",
    adminGroups: "グループ管理",
    adminApiKeys: "API キー",
    adminServiceAccounts: "サービスアカウント",
    adminActionBindings: "アクションバインディング",
    adminNotificationSmtp: "通知メールの設定",
    adminAuditRecords: "監査記録",
    adminModules: "アクションモジュール",
    adminProjects: "プロジェクト",
    account: "アカウント",
    logout: "ログアウト",
    groups: {
      workflow: "ワークフロー",
      project: "プロジェクト",
      tenantAccess: "テナント管理：アクセス",
      tenantSettings: "テナント管理：連携・設定",
    },
    ariaSideNav: "メインメニュー",
    openMenu: "メニューを開く",
    closeMenu: "メニューを閉じる",
    collapse: "メニューを畳む",
    expand: "メニューを広げる",
    userMenu: "ユーザーメニュー",

  },
  entities: {
    definition: "定義",
    execution: "実行",
    node: "ノード",

  },
  lists: {
    executions: "実行一覧",
    definitions: "定義一覧",
    nodeCount: (count: number) => `${count} 件`,

  },
  actions: {
    load: "読み込む",
    loading: "読み込み中...",
    reload: "再読み込み",
    cancel: "キャンセル",
    resume: "再開",
    retry: "再試行",
    save: "保存",
    sendEvent: "イベント送信",
    openDetail: "詳細",
    closeToast: "通知を閉じる",
    viewList: "リスト",
    viewGraph: "グラフ",

  },
  pagination: {
    prev: "前へ",
    next: "次へ",

  },
  labels: {
    status: "ステータス",
    nodeId: "ノードID",
    definitionId: "定義ID",
    displayId: "ID",
    resourceId: "UUID",
    input: "入力データ",
    definitionEditor: "定義エディタ",

  },
  status: {
    edgeTypeResume: "再開",
    edgeTypeCancel: "キャンセル",

  },
  pageState: {
    loading: "読み込み中...",
    empty: "表示できるデータがありません。",
    error: "データの取得に失敗しました。",

  },
  dialog: {
    close: "閉じる",
    typeNameToConfirm: (name: string) => `確認のため、「${name}」と入力してください`,
    required: "必須",
  },
  breadcrumbs: {
    aria: "パンくずリスト",
  },
  searchableCheckList: {
    searchLabel: (listLabel) => `${listLabel}を検索`,
    searchPlaceholder: "名前で絞り込む",
    selectedCount: (selected, total) => `${total} 件中 ${selected} 件を選択`,
    noMatch: "当てはまる項目はありません。",
    added: "追加",
    removed: "解除",
  },
  filterChips: {
    ariaLabel: "かけている条件",
    remove: (label) => `${label} を外す`,
    clearAll: "すべて外す",
  },
  statusBadge: {
    waiting: "待機中",
  },
  errorPrefixes: {
    unauthorized401: "401 認証が必要です",
    forbidden403: "403 権限不足またはテナント未指定",
    conflict409: "409 状態競合",
    unprocessable422: "422 入力不正",
    server500: "500 サーバーエラー",

  },
  tenantMissingBanner: {
    noticeParts: (loadLabel: string, cancelLabel: string, resumeLabel: string) => ({
      beforePrimaryEnv: `テナントが未指定です。${loadLabel} / ${cancelLabel} / ${resumeLabel} が失敗する場合は `,
      betweenEnvs: " を設定するか、サーバーで ",
      afterSecondaryEnv: " を設定してください。",
    }),

  },
  tenantLimit: {
    title: "テナントの上限に達しているため、これ以上は増やせません",
    projects: (limit: number) => `このテナントで作れるプロジェクトは ${limit} 件までです。プロジェクトは削除できません。`,
    definitions: (limit: number) =>
      `このテナントで持てる定義は ${limit} 件までです。使わない定義を削除すると、その分だけ作成や復元ができます。削除した定義は、件数が上限を下回るまで復元できません。`,
    schedules: (limit: number) =>
      `このテナントで持てる定期実行は ${limit} 件までです（無効のものも数えます）。使わない定期実行を削除すると、その分だけ作成できます。削除した定期実行は元に戻せません。`,
    unknownWithLimit: (limit: number) => `このテナントで持てる件数は ${limit} 件までです。`,
    unknown: "このテナントで持てる件数の上限に達しています。",
    askOperator: "もう一度試しても結果は変わりません。上限を上げられるのはシステムの運用者だけです。",
  },
};

export const uiTextJa: UiText = uiText;

/** グループ管理画面用 i18n 切片。 */
export type AdminGroupsUiText = UiText["admin"]["groupManagement"];

/**
 * グループ管理画面用 i18n 切片を取り出す。
 */
export function getAdminGroupManagementUiText(text: UiText): AdminGroupsUiText {
  return text.admin.groupManagement;
}
