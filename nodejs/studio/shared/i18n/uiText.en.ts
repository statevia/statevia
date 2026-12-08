import { definitionsUiTextEn } from "@/features/definitions/i18n";
import { authUiTextEn } from "@/features/auth/i18n";
import { adminUiTextEn } from "@/features/admin/i18n";
import { dashboardUiTextEn } from "@/features/dashboard/i18n";
import { definitionEditorUiTextEn } from "@/features/definition-editor/i18n";
import { executionsUiTextEn } from "@/features/executions/i18n";
import { projectsUiTextEn } from "@/features/projects/i18n";
import { schedulesUiTextEn } from "@/features/schedules/i18n";
import type { UiText } from "./uiText";
import { actionCatalogUiTextEnOverrides, actionCatalogUiTextJa } from "./actionCatalogUiText";
import { uiTextJa } from "./uiText";

/**
 * 英語辞書。段階移行のため、未翻訳キーは日本語辞書を継承する。
 */
export const uiTextEn: UiText = {
  ...uiTextJa,
  ...definitionsUiTextEn,
  ...authUiTextEn,
  ...adminUiTextEn,
  ...dashboardUiTextEn,
  ...definitionEditorUiTextEn,
  ...executionsUiTextEn,
  ...projectsUiTextEn,
  ...schedulesUiTextEn,
  actionCatalog: {
    ...actionCatalogUiTextJa,
    ...actionCatalogUiTextEnOverrides,
  },
  actionLinks: {
    aria: {
      navigation: "Navigation links",
    },

  },
  navigation: {
    dashboard: "Dashboard",
    definitions: "Definitions",
    executions: "Executions",
    schedules: "Schedules",
    projectMembers: "Members",
    projectCreate: "Create project",
    adminUsers: "Users",
    adminGroups: "Groups",
    adminApiKeys: "API keys",
    adminServiceAccounts: "Service accounts",
    adminActionBindings: "Action bindings",
    adminNotificationSmtp: "Notification email",
    adminAuditRecords: "Audit records",
    adminModules: "Action modules",
    adminProjects: "Projects",
    account: "Account",
    logout: "Sign out",
    groups: {
      workflow: "Workflow",
      project: "Project",
      tenantAccess: "Tenant: Access",
      tenantSettings: "Tenant: Integrations & settings",
    },
    ariaSideNav: "Main menu",
    openMenu: "Open menu",
    closeMenu: "Close menu",
    collapse: "Collapse menu",
    expand: "Expand menu",
    userMenu: "User menu",

  },
  entities: {
    definition: "Definition",
    execution: "Execution",
    node: "Node",

  },
  lists: {
    ...uiTextJa.lists,
    executions: "Executions",
    definitions: "Definitions",
    nodeCount: (count: number) => `${count} items`,

  },
  actions: {
    ...uiTextJa.actions,
    load: "Load",
    loading: "Loading...",
    reload: "Reload",
    cancel: "Cancel",
    resume: "Resume",
    retry: "Retry",
    save: "Save",
    sendEvent: "Send event",
    openDetail: "Details",
    closeToast: "Close notification",
    viewList: "List",
    viewGraph: "Graph",

  },
  pagination: {
    prev: "Prev",
    next: "Next",

  },
  labels: {
    ...uiTextJa.labels,
    status: "Status",
    nodeId: "Node ID",
    definitionId: "Definition ID",
    displayId: "ID",
    resourceId: "UUID",
    input: "Input",
    definitionEditor: "Definition Editor",

  },
  status: {
    edgeTypeResume: "Resume",
    edgeTypeCancel: "Cancel",

  },
  pageState: {
    loading: "Loading...",
    empty: "No data to display.",
    error: "Failed to load data.",

  },
  dialog: {
    close: "Close",
    typeNameToConfirm: (name: string) => `Type "${name}" to confirm`,
    required: "Required",
  },
  breadcrumbs: {
    aria: "Breadcrumb",
  },
  searchableCheckList: {
    searchLabel: (listLabel) => `Search ${listLabel}`,
    searchPlaceholder: "Filter by name",
    selectedCount: (selected, total) => `${selected} of ${total} selected`,
    noMatch: "No items match.",
    added: "Add",
    removed: "Remove",
  },
  filterChips: {
    ariaLabel: "Active filters",
    remove: (label) => `Remove ${label}`,
    clearAll: "Clear all",
  },
  statusBadge: {
    waiting: "Waiting",
  },
  errorPrefixes: {
    unauthorized401: "401 Authentication required",
    forbidden403: "403 Insufficient permission or tenant is missing",
    conflict409: "409 State conflict",
    unprocessable422: "422 Invalid input",
    server500: "500 Server error",

  },
  tenantMissingBanner: {
    noticeParts: (loadLabel: string, cancelLabel: string, resumeLabel: string) => ({
      beforePrimaryEnv: `Tenant is not set. ${loadLabel} / ${cancelLabel} / ${resumeLabel} may fail. Set `,
      betweenEnvs: " or configure ",
      afterSecondaryEnv: " in the server environment.",
    }),

  },
  tenantLimit: {
    title: "The tenant limit has been reached, so no more can be added",
    projects: (limit: number) => `This tenant can have up to ${limit} projects. Projects cannot be deleted.`,
    definitions: (limit: number) =>
      `This tenant can have up to ${limit} definitions. Delete definitions you no longer use to create or restore more. A deleted definition cannot be restored until the count drops below the limit.`,
    schedules: (limit: number) =>
      `This tenant can have up to ${limit} schedules, including disabled ones. Delete schedules you no longer use to create more. Deleted schedules cannot be restored.`,
    unknownWithLimit: (limit: number) => `This tenant can have up to ${limit} items.`,
    unknown: "This tenant has reached the limit on the number of items.",
    askOperator: "Trying again will not change the result. Only the system operator can raise the limit.",
  },
};
