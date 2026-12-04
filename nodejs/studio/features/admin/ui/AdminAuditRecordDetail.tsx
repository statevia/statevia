"use client";

import { useUiText } from "@/shared/i18n/uiTextContext";
import { formatAuditValue, splitAuditPayload } from "../auditRecordPayload";
import type { AuditRecord } from "../auditRecordsApi";

/** 監査記録の詳細の引数。 */
export type AdminAuditRecordDetailProps = {
  /** 表示する監査記録。 */
  record: AuditRecord;
};

/**
 * 監査記録 1 件の詳細。相関 ID・Project ID・操作者の ID と payload を出す。
 * payload の `changes` は項目ごとの前後の表、`changedFields` は値を残さない項目の名前、それ以外は整形した JSON で出す。
 * @param props 表示する監査記録。
 * @returns 詳細の表示。
 */
export function AdminAuditRecordDetail({ record }: Readonly<AdminAuditRecordDetailProps>) {
  const text = useUiText().admin.auditRecords;
  const payload = splitAuditPayload(record.payload);
  const hasPayload = payload.changes.length > 0 || payload.changedFields.length > 0 || payload.rest !== null;

  return (
    <div className="mt-3 flex flex-col gap-3 rounded-sm border border-md-outline-variant bg-md-surface-container p-3 text-xs">
      <dl className="grid gap-x-3 gap-y-1 sm:grid-cols-[auto_minmax(0,1fr)]">
        <dt className="font-medium text-md-on-surface-variant">{text.correlationIdDetail}</dt>
        <dd className="break-all font-mono text-md-on-surface">{record.correlationId ?? "—"}</dd>
        <dt className="font-medium text-md-on-surface-variant">{text.projectIdDetail}</dt>
        <dd className="break-all font-mono text-md-on-surface">{record.projectId ?? "—"}</dd>
        <dt className="font-medium text-md-on-surface-variant">{text.actorIdDetail}</dt>
        <dd className="break-all font-mono text-md-on-surface">{record.actorId ?? "—"}</dd>
      </dl>
      {hasPayload ? null : <p className="text-md-on-surface-variant">{text.noPayload}</p>}
      {payload.changes.length > 0 ? (
        <section aria-label={text.changesTitle}>
          <h4 className="mb-1 font-semibold text-md-on-surface">{text.changesTitle}</h4>
          <table className="w-full table-fixed border-collapse">
            <thead>
              <tr className="text-left text-md-on-surface-variant">
                <th className="w-1/4 py-1 pr-2 font-medium">{text.fieldColumn}</th>
                <th className="py-1 pr-2 font-medium">{text.beforeColumn}</th>
                <th className="py-1 font-medium">{text.afterColumn}</th>
              </tr>
            </thead>
            <tbody>
              {payload.changes.map((change) => (
                <tr key={change.field} className="border-t border-md-outline-variant align-top">
                  <td className="break-all py-1 pr-2 font-mono">{change.field}</td>
                  <td className="whitespace-pre-wrap break-all py-1 pr-2">{formatAuditValue(change.before)}</td>
                  <td className="whitespace-pre-wrap break-all py-1">{formatAuditValue(change.after)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </section>
      ) : null}
      {payload.changedFields.length > 0 ? (
        <section aria-label={text.changedFieldsTitle}>
          <h4 className="mb-1 font-semibold text-md-on-surface">{text.changedFieldsTitle}</h4>
          <p className="mb-1 text-md-on-surface-variant">{text.changedFieldsHint}</p>
          <ul className="flex flex-wrap gap-1">
            {payload.changedFields.map((field) => (
              <li key={field} className="rounded-sm border border-md-outline-variant px-2 py-0.5 font-mono">
                {field}
              </li>
            ))}
          </ul>
        </section>
      ) : null}
      {payload.rest ? (
        <section aria-label={text.otherPayloadTitle}>
          <h4 className="mb-1 font-semibold text-md-on-surface">{text.otherPayloadTitle}</h4>
          <pre className="overflow-x-auto whitespace-pre-wrap break-all font-mono text-md-on-surface">
            {JSON.stringify(payload.rest, null, 2)}
          </pre>
        </section>
      ) : null}
    </div>
  );
}
