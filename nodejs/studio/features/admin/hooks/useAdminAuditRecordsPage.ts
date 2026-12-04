"use client";

import { useRouter, useSearchParams } from "next/navigation";
import { useCallback, useEffect, useMemo, useState } from "react";
import { listAdminProjects } from "@/features/projects";
import { apiGet } from "@/shared/api";
import type { ProjectSummary } from "@/shared/project/types";
import {
  AUDIT_RECORDS_PAGE_SIZE,
  buildAuditActorOptions,
  buildAuditRecordsPath,
  EMPTY_AUDIT_RECORDS_QUERY,
  isoToLocalDate,
  listAuditRecords,
  localDateToIso,
  readAuditRecordsQuery,
  type AuditActorOption,
  type AuditRecord,
  type AuditRecordsQuery
} from "../auditRecordsApi";
import { listServiceAccounts } from "../serviceAccountsApi";
import type { AdminUserListItem } from "../types";

/** 絞り込みの入力欄の値。日付は `YYYY-MM-DD`（地方時）で持ち、当てるときに ISO 8601 へ直す。 */
export type AuditRecordFilterDraft = {
  /** 操作名。空なら絞らない。 */
  operation: string;
  /** Project ID。空なら絞らない。 */
  projectId: string;
  /** 開始日。 */
  occurredFromDate: string;
  /** 終了日（この日を含む）。 */
  occurredToDate: string;
  /** 操作者の ID。 */
  actorId: string;
  /** 対象の種類。 */
  targetKind: string;
  /** 対象の ID。 */
  targetId: string;
  /** 相関 ID。 */
  correlationId: string;
};

/** 監査記録の画面の状態とコマンド。 */
export type AdminAuditRecordsPageModel = {
  /** URL から読んだ今の条件。 */
  query: AuditRecordsQuery;
  /** 絞り込みの入力欄。 */
  draft: AuditRecordFilterDraft;
  /** 入力欄を 1 つ変える。 */
  setDraftField: (field: keyof AuditRecordFilterDraft, value: string) => void;
  /** 入力欄の値を当てる（URL を変え、先頭ページに戻す）。開始日が終了日より後なら当てずに false。 */
  applyDraft: () => boolean;
  /** 条件を直接当てる（チップで 1 つ外すときなど）。 */
  applyQuery: (query: AuditRecordsQuery) => void;
  /** ページ内の監査記録。読み込み前と失敗時は null。 */
  items: AuditRecord[] | null;
  /** 総件数。読み込み前と失敗時は null。 */
  totalCount: number | null;
  /** 読み込み中か。 */
  loading: boolean;
  /** 読み込みに失敗したか。 */
  loadFailed: boolean;
  /** 同じ条件で読み直す。 */
  reload: () => Promise<void>;
  /** 絞り込みの選択肢に出す Project。読めなければ空。 */
  projects: ProjectSummary[];
  /** 操作者の絞り込みで選べるユーザーとサービスアカウント。読めなければ空。 */
  actorOptions: AuditActorOption[];
  /** 行の操作者で絞る（他の条件は保ち、先頭ページに戻す）。 */
  filterByActor: (actorId: string) => void;
  /** 行の対象で絞る（他の条件は保ち、先頭ページに戻す）。 */
  filterByTarget: (targetKind: string, targetId: string) => void;
  /** 今のページ（1 始まり）。 */
  currentPage: number;
  /** 前のページがあるか。 */
  hasPrev: boolean;
  /** 次のページがあるか。 */
  hasNext: boolean;
  /** 前のページへ。 */
  goPrev: () => void;
  /** 次のページへ。 */
  goNext: () => void;
};

const toDraft = (query: AuditRecordsQuery): AuditRecordFilterDraft => ({
  operation: query.operations[0] ?? "",
  projectId: query.projectId,
  occurredFromDate: isoToLocalDate(query.occurredFrom),
  occurredToDate: isoToLocalDate(query.occurredTo, -1),
  actorId: query.actorId,
  targetKind: query.targetKind,
  targetId: query.targetId,
  correlationId: query.correlationId
});

/**
 * 監査記録の画面の状態。条件とページは URL のクエリに写し、再読み込みしても同じ一覧になる。
 * 読み込みの失敗は `loadFailed` で返し、空の一覧にしない。
 * @returns 描画用の状態とコマンド。
 */
export function useAdminAuditRecordsPage(): AdminAuditRecordsPageModel {
  const router = useRouter();
  const searchParams = useSearchParams();
  // 参照が毎レンダー変わっても、クエリ文字列が同じなら読み直さない。
  const searchParamsKey = searchParams.toString();
  const query = useMemo(() => readAuditRecordsQuery(new URLSearchParams(searchParamsKey)), [searchParamsKey]);
  const [draft, setDraft] = useState<AuditRecordFilterDraft>(() => toDraft(query));
  const [items, setItems] = useState<AuditRecord[] | null>(null);
  const [totalCount, setTotalCount] = useState<number | null>(null);
  const [loading, setLoading] = useState(true);
  const [loadFailed, setLoadFailed] = useState(false);
  const [projects, setProjects] = useState<ProjectSummary[]>([]);
  const [actorOptions, setActorOptions] = useState<AuditActorOption[]>([]);

  useEffect(() => {
    setDraft(toDraft(query));
  }, [query]);

  useEffect(() => {
    // 選択肢の補助なので、失敗しても一覧は出す（選択肢が空になるだけ）。
    listAdminProjects()
      .then(setProjects)
      .catch(() => setProjects([]));
    // 片方が読めなくても、読めた方だけで候補を作る。
    void Promise.all([
      apiGet<AdminUserListItem[]>("/admin/users").catch(() => []),
      listServiceAccounts().catch(() => [])
    ]).then(([users, serviceAccounts]) => setActorOptions(buildAuditActorOptions(users, serviceAccounts)));
  }, []);

  const reload = useCallback(async () => {
    setLoading(true);
    setLoadFailed(false);
    try {
      const page = await listAuditRecords(query);
      setItems(page.items);
      setTotalCount(page.totalCount);
    } catch {
      setItems(null);
      setTotalCount(null);
      setLoadFailed(true);
    } finally {
      setLoading(false);
    }
  }, [query]);

  useEffect(() => {
    void reload();
  }, [reload]);

  const applyQuery = useCallback(
    (next: AuditRecordsQuery) => {
      router.replace(buildAuditRecordsPath(next), { scroll: false });
    },
    [router]
  );

  const setDraftField = useCallback((field: keyof AuditRecordFilterDraft, value: string) => {
    setDraft((current) => ({ ...current, [field]: value }));
  }, []);

  const applyDraft = useCallback(() => {
    if (draft.occurredFromDate && draft.occurredToDate && draft.occurredFromDate > draft.occurredToDate) return false;
    applyQuery({
      ...EMPTY_AUDIT_RECORDS_QUERY,
      operations: draft.operation ? [draft.operation] : [],
      projectId: draft.projectId,
      occurredFrom: localDateToIso(draft.occurredFromDate),
      occurredTo: localDateToIso(draft.occurredToDate, 1),
      actorId: draft.actorId.trim(),
      targetKind: draft.targetKind,
      targetId: draft.targetId.trim(),
      correlationId: draft.correlationId.trim()
    });
    return true;
  }, [applyQuery, draft]);

  const hasPrev = query.offset > 0;
  const hasNext = totalCount !== null && query.offset + (items?.length ?? 0) < totalCount;

  return {
    query,
    draft,
    setDraftField,
    applyDraft,
    applyQuery,
    items,
    totalCount,
    loading,
    loadFailed,
    reload,
    projects,
    actorOptions,
    filterByActor: (actorId) => applyQuery({ ...query, actorId, offset: 0 }),
    filterByTarget: (targetKind, targetId) => applyQuery({ ...query, targetKind, targetId, offset: 0 }),
    currentPage: Math.floor(query.offset / AUDIT_RECORDS_PAGE_SIZE) + 1,
    hasPrev,
    hasNext,
    goPrev: () => applyQuery({ ...query, offset: Math.max(0, query.offset - AUDIT_RECORDS_PAGE_SIZE) }),
    goNext: () => applyQuery({ ...query, offset: query.offset + AUDIT_RECORDS_PAGE_SIZE })
  };
}
