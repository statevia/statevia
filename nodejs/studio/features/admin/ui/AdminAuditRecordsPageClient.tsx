"use client";

import { Filter } from "lucide-react";
import { useState, type FormEvent } from "react";
import { getDateTimeLocale } from "@/shared/i18n/i18n";
import { useI18n } from "@/shared/i18n/uiTextContext";
import { formatDateTimeLocalized } from "@/shared/lib/dateTime";
import { Breadcrumbs } from "@/shared/ui/Breadcrumbs";
import { Button } from "@/shared/ui/Button";
import { DataList, type DataListColumn } from "@/shared/ui/DataList";
import { FilterChips, type FilterChip } from "@/shared/ui/FilterChips";
import { ListPagination } from "@/shared/ui/ListPagination";
import { PageShell } from "@/shared/ui/PageShell";
import { PageState } from "@/shared/ui/PageState";
import { SelectField } from "@/shared/ui/SelectField";
import { TextField } from "@/shared/ui/TextField";
import { EMPTY_AUDIT_RECORDS_QUERY, type AuditRecord, type AuditRecordsQuery } from "../auditRecordsApi";
import { useAdminAuditRecordsPage, type AdminAuditRecordsPageModel } from "../hooks/useAdminAuditRecordsPage";
import { AdminAuditRecordDetail } from "./AdminAuditRecordDetail";

type AuditRecordText = ReturnType<typeof useI18n>["uiText"]["admin"]["auditRecords"];

/** 辞書に無い値はそのまま出す（新しい操作名を足したときに画面が空にならないように）。 */
const labelOf = (labels: Readonly<Record<string, string>>, value: string) => labels[value] ?? value;

/**
 * 監査記録の画面。テナント管理者だけが開け、読み取りだけで主導線（緑のボタン）は置かない。
 * 条件とページは URL に写す。読み込みの失敗は空の一覧にせず、エラーと再試行を出す。
 * @returns 監査記録の画面。
 */
export function AdminAuditRecordsPageClient() {
  const { locale, uiText } = useI18n();
  const text = uiText.admin.auditRecords;
  const page = useAdminAuditRecordsPage();
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(new Set());
  const [dateError, setDateError] = useState(false);
  const dateTimeLocale = getDateTimeLocale(locale);

  const toggle = (auditRecordId: string) =>
    setExpanded((current) => {
      const next = new Set(current);
      if (next.has(auditRecordId)) next.delete(auditRecordId);
      else next.add(auditRecordId);
      return next;
    });

  const onSubmit = (event: FormEvent) => {
    event.preventDefault();
    setDateError(!page.applyDraft());
  };

  const columns = buildColumns(text, dateTimeLocale, expanded, toggle, page);
  const items = page.items;

  return (
    <PageShell
      title={text.title}
      description={text.description}
      breadcrumbs={<Breadcrumbs items={[{ label: uiText.navigation.groups.tenantSettings }, { label: text.title }]} />}
    >
      <AuditRecordFilterForm text={text} page={page} dateError={dateError} onSubmit={onSubmit} />
      <div className="my-3">
        <FilterChips chips={buildChips(text, page)} onClearAll={() => page.applyQuery(EMPTY_AUDIT_RECORDS_QUERY)} />
      </div>
      {page.loading ? <PageState state="loading" /> : null}
      {!page.loading && page.loadFailed ? (
        <PageState state="error" message={text.loadFailed} retryLabel={text.retry} onRetry={() => void page.reload()} />
      ) : null}
      {!page.loading && items !== null && items.length === 0 ? <PageState state="empty" message={text.empty} /> : null}
      {!page.loading && items !== null && items.length > 0 ? (
        <>
          <DataList
            ariaLabel={text.title}
            columns={columns}
            items={items}
            getRowKey={(record) => record.auditRecordId}
            renderRowFooter={(record) => (expanded.has(record.auditRecordId) ? <AdminAuditRecordDetail record={record} /> : null)}
          />
          <ListPagination
            className="mt-3"
            ariaLabel={text.paginationLabel}
            currentPageLabel={text.pageLabel(page.currentPage, page.totalCount ?? 0)}
            hasPrev={page.hasPrev}
            hasNext={page.hasNext}
            onPrev={page.goPrev}
            onNext={page.goNext}
          />
        </>
      ) : null}
    </PageShell>
  );
}

/** 行の ID と絞り込みボタンの引数。 */
type RowFilterIdProps = Readonly<{
  /** 表示する ID。 */
  id: string;
  /** この ID で絞り込み中か（ボタンを出さない）。 */
  active: boolean;
  /** ボタンの文言（aria-label と title にも使う）。 */
  label: string;
  /** この ID で絞る。 */
  onFilter: () => void;
}>;

/**
 * 一覧の行の ID と、その ID で絞り込むボタン。絞り込み中の ID にはボタンを出さない。
 * @param props ID・絞り込み中か・文言・絞り込み。
 * @returns ID と絞り込みボタン。
 */
function RowFilterId({ id, active, label, onFilter }: RowFilterIdProps) {
  return (
    <div className="flex items-start gap-1">
      <p className="min-w-0 break-all font-mono text-xs text-md-on-surface-variant">{id}</p>
      {active ? null : (
        <Button variant="ghost" size="icon" aria-label={label} title={label} onClick={onFilter}>
          <Filter aria-hidden="true" className="h-3.5 w-3.5" />
        </Button>
      )}
    </div>
  );
}

/** 絞り込みのフォームの引数。 */
type AuditRecordFilterFormProps = Readonly<{
  text: AuditRecordText;
  page: AdminAuditRecordsPageModel;
  dateError: boolean;
  onSubmit: (event: FormEvent) => void;
}>;

/**
 * 監査記録の絞り込みのフォーム。操作・Project・期間・操作者・対象・相関 ID を入力し、「絞り込む」で URL に当てる。
 * @param props 辞書・画面の状態・期間の誤り・送信。
 * @returns 絞り込みのフォーム。
 */
function AuditRecordFilterForm({ text, page, dateError, onSubmit }: AuditRecordFilterFormProps) {
  const { draft, setDraftField } = page;
  return (
    <form
      onSubmit={onSubmit}
      aria-label={text.filterTitle}
      className="flex flex-col gap-3 rounded-card border border-md-outline bg-md-surface p-4"
    >
      <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
        <SelectField
          id="audit-operation"
          label={text.operationLabel}
          value={draft.operation}
          onChange={(event) => setDraftField("operation", event.target.value)}
        >
          <option value="">{text.allOperations}</option>
          {Object.entries(text.operations).map(([value, label]) => (
            <option key={value} value={value}>
              {label}
            </option>
          ))}
        </SelectField>
        <SelectField
          id="audit-project"
          label={text.projectLabel}
          value={draft.projectId}
          onChange={(event) => setDraftField("projectId", event.target.value)}
        >
          <option value="">{text.allProjects}</option>
          {page.projects.map((project) => (
            <option key={project.projectId} value={project.projectId}>
              {project.displayName}
            </option>
          ))}
        </SelectField>
        <TextField
          id="audit-occurred-from"
          type="date"
          label={text.occurredFromLabel}
          value={draft.occurredFromDate}
          error={dateError ? text.invalidDateRange : undefined}
          onChange={(event) => setDraftField("occurredFromDate", event.target.value)}
        />
        <TextField
          id="audit-occurred-to"
          type="date"
          label={text.occurredToLabel}
          value={draft.occurredToDate}
          onChange={(event) => setDraftField("occurredToDate", event.target.value)}
        />
        <SelectField
          id="audit-actor"
          label={text.actorLabel}
          value={draft.actorId}
          onChange={(event) => setDraftField("actorId", event.target.value)}
        >
          <option value="">{text.allActors}</option>
          {draft.actorId && !page.actorOptions.some((option) => option.principalId === draft.actorId) ? (
            <option value={draft.actorId}>{text.actorIdOption(draft.actorId)}</option>
          ) : null}
          {(["user", "service_account"] as const).map((kind) => (
            <optgroup key={kind} label={labelOf(text.actorKinds, kind)}>
              {page.actorOptions
                .filter((option) => option.kind === kind)
                .map((option) => (
                  <option key={option.principalId} value={option.principalId}>
                    {option.label}
                  </option>
                ))}
            </optgroup>
          ))}
        </SelectField>
        <SelectField
          id="audit-target-kind"
          label={text.targetKindLabel}
          value={draft.targetKind}
          onChange={(event) => setDraftField("targetKind", event.target.value)}
        >
          <option value="">{text.allTargetKinds}</option>
          {Object.entries(text.targetKinds).map(([value, label]) => (
            <option key={value} value={value}>
              {label}
            </option>
          ))}
        </SelectField>
        <TextField
          id="audit-target-id"
          label={text.targetIdLabel}
          value={draft.targetId}
          maxLength={256}
          autoComplete="off"
          onChange={(event) => setDraftField("targetId", event.target.value)}
        />
        <TextField
          id="audit-correlation-id"
          label={text.correlationIdLabel}
          value={draft.correlationId}
          maxLength={256}
          autoComplete="off"
          onChange={(event) => setDraftField("correlationId", event.target.value)}
        />
      </div>
      <div className="flex justify-end">
        <Button variant="standard" type="submit" disabled={page.loading}>
          {text.applyFilters}
        </Button>
      </div>
    </form>
  );
}

/**
 * 一覧の列（発生日時・操作者・操作・対象・詳細の開閉）。
 * 操作者は種類・名前・ID、対象は種類・名前・ID を出す。名前は読んだ時点のもので、引けないときは出さない。
 * ID の横の絞り込みボタンで、その操作者・対象の履歴に移る。
 * @param text 監査記録の辞書。
 * @param dateTimeLocale 日時の書式のロケール。
 * @param expanded 詳細を開いている監査記録の ID。
 * @param toggle 詳細を開閉する。
 * @param page 画面の状態（行からの絞り込みに使う）。
 * @returns 列の定義。
 */
function buildColumns(
  text: AuditRecordText,
  dateTimeLocale: string,
  expanded: ReadonlySet<string>,
  toggle: (auditRecordId: string) => void,
  page: AdminAuditRecordsPageModel
): DataListColumn<AuditRecord>[] {
  return [
    {
      id: "occurredAt",
      header: text.occurredAtColumn,
      width: "11rem",
      cell: (record) => formatDateTimeLocalized(record.occurredAt, dateTimeLocale, { dateStyle: "short", timeStyle: "medium" })
    },
    {
      id: "actor",
      header: text.actorColumn,
      width: "minmax(0,1.5fr)",
      cell: (record) => (
        <div className="min-w-0">
          <p className="text-xs text-md-on-surface-variant">{labelOf(text.actorKinds, record.actorKind)}</p>
          {record.actorDisplayName ? <p className="break-all text-md-on-surface">{record.actorDisplayName}</p> : null}
          {record.actorId ? (
            <RowFilterId
              id={record.actorId}
              active={page.query.actorId === record.actorId}
              label={text.filterByActor}
              onFilter={() => page.filterByActor(record.actorId!)}
            />
          ) : null}
        </div>
      )
    },
    {
      id: "operation",
      header: text.operationColumn,
      width: "minmax(0,1.5fr)",
      cell: (record) => labelOf(text.operations, record.operation)
    },
    {
      id: "target",
      header: text.targetColumn,
      width: "minmax(0,1.5fr)",
      cell: (record) => (
        <div className="min-w-0">
          <p className="text-xs text-md-on-surface-variant">{labelOf(text.targetKinds, record.targetKind)}</p>
          {record.targetDisplayName ? <p className="break-all text-md-on-surface">{record.targetDisplayName}</p> : null}
          {record.targetId ? (
            <RowFilterId
              id={record.targetId}
              active={page.query.targetKind === record.targetKind && page.query.targetId === record.targetId}
              label={text.filterByTarget}
              onFilter={() => page.filterByTarget(record.targetKind, record.targetId!)}
            />
          ) : null}
        </div>
      )
    },
    {
      id: "detail",
      header: "",
      width: "6rem",
      hideLabelOnMobile: true,
      cell: (record) => (
        <Button
          variant="outline"
          size="sm"
          aria-expanded={expanded.has(record.auditRecordId)}
          onClick={() => toggle(record.auditRecordId)}
        >
          {expanded.has(record.auditRecordId) ? text.hideDetail : text.showDetail}
        </Button>
      )
    }
  ];
}

/**
 * かけている条件をチップにする。各チップはその条件だけを外し、先頭ページに戻す。
 * @param text 監査記録の辞書。
 * @param page 画面の状態。
 * @returns チップ。
 */
function buildChips(text: AuditRecordText, page: AdminAuditRecordsPageModel): FilterChip[] {
  const { query } = page;
  const remove = (patch: Partial<AuditRecordsQuery>) => () => page.applyQuery({ ...query, ...patch, offset: 0 });
  const actorName = page.actorOptions.find((option) => option.principalId === query.actorId)?.label ?? query.actorId;
  const projectName = page.projects.find((project) => project.projectId === query.projectId)?.displayName ?? query.projectId;
  const chips: (FilterChip | null)[] = [
    ...query.operations.map((operation) => ({
      id: `operation:${operation}`,
      label: `${text.operationLabel}: ${labelOf(text.operations, operation)}`,
      onRemove: remove({ operations: query.operations.filter((value) => value !== operation) })
    })),
    query.projectId ? { id: "project", label: `${text.projectLabel}: ${projectName}`, onRemove: remove({ projectId: "" }) } : null,
    query.occurredFrom
      ? { id: "from", label: `${text.occurredFromLabel}: ${page.draft.occurredFromDate || query.occurredFrom}`, onRemove: remove({ occurredFrom: "" }) }
      : null,
    query.occurredTo
      ? { id: "to", label: `${text.occurredToLabel}: ${page.draft.occurredToDate || query.occurredTo}`, onRemove: remove({ occurredTo: "" }) }
      : null,
    query.actorId ? { id: "actor", label: `${text.actorLabel}: ${actorName}`, onRemove: remove({ actorId: "" }) } : null,
    query.targetKind
      ? { id: "targetKind", label: `${text.targetKindLabel}: ${labelOf(text.targetKinds, query.targetKind)}`, onRemove: remove({ targetKind: "" }) }
      : null,
    query.targetId ? { id: "targetId", label: `${text.targetIdLabel}: ${query.targetId}`, onRemove: remove({ targetId: "" }) } : null,
    query.correlationId
      ? { id: "correlation", label: `${text.correlationIdLabel}: ${query.correlationId}`, onRemove: remove({ correlationId: "" }) }
      : null
  ];
  return chips.filter((chip): chip is FilterChip => chip !== null);
}
