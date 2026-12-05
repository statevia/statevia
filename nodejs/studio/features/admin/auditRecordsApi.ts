import { apiGet } from "@/shared/api";

/** 監査記録の一覧の 1 ページの件数。 */
export const AUDIT_RECORDS_PAGE_SIZE = 50;

/**
 * 管理 API の監査記録 1 件（`GET /v1/admin/audit-records` の要素）。
 * `payload` は保存した JSON のままで、秘密は書くときに除かれている。
 */
export type AuditRecord = {
  /** 監査記録の ID。 */
  auditRecordId: string;
  /** 全体の連番。一覧はこの降順。 */
  seq: number;
  /** 操作が起きた日時（ISO 8601、UTC）。 */
  occurredAt: string;
  /** Actor の種類（`user` / `service_account` / `system` / `scheduler` / `external`）。 */
  actorKind: string;
  /** Actor の ID。持たない種類では null。 */
  actorId: string | null;
  /** 読んだ時点の Actor の表示名（ユーザー・サービスアカウント・定期実行）。見つからないときと、それ以外の種類では null。 */
  actorDisplayName: string | null;
  /** 相関 ID。HTTP の外の操作では null。 */
  correlationId: string | null;
  /** 操作名（例: `api_key.issued`）。 */
  operation: string;
  /** 対象の種類（例: `api_key`）。 */
  targetKind: string;
  /** 対象の ID。対象が 1 つに決まらない操作では null。 */
  targetId: string | null;
  /** 読んだ時点の対象の名前。対象が消えたときと、名前を持たない種類では null。 */
  targetDisplayName: string | null;
  /** Project に属する操作のときの Project ID。 */
  projectId: string | null;
  /** 変えた項目と秘密でない前後の値。無ければ null。 */
  payload: unknown;
  /** payload の形の版。 */
  schemaVersion: number;
};

/** 監査記録の一覧のページ。 */
export type AuditRecordPage = {
  /** ページ内の監査記録。 */
  items: AuditRecord[];
  /** 条件に一致する総件数。 */
  totalCount: number;
  /** 先頭からの位置。 */
  offset: number;
  /** ページサイズ。 */
  limit: number;
  /** 次のページがあるか。 */
  hasMore: boolean;
};

/**
 * 監査記録の一覧の絞り込みとページ。画面の URL と API のクエリは同じ名前・同じ値を使う。
 * 空の文字列と空の配列は絞らない。
 */
export type AuditRecordsQuery = {
  /** 先頭からの位置。 */
  offset: number;
  /** 操作名（どれかに一致）。 */
  operations: string[];
  /** Actor の ID と等しい。 */
  actorId: string;
  /** 対象の種類と等しい。 */
  targetKind: string;
  /** 対象の ID と等しい。 */
  targetId: string;
  /** Project ID と等しい。 */
  projectId: string;
  /** 相関 ID と等しい。 */
  correlationId: string;
  /** 発生日時の下限（含む。ISO 8601 で Z かオフセット付き）。 */
  occurredFrom: string;
  /** 発生日時の上限（含まない。ISO 8601 で Z かオフセット付き）。 */
  occurredTo: string;
};

/** 絞り込みの無い先頭ページ。 */
export const EMPTY_AUDIT_RECORDS_QUERY: AuditRecordsQuery = {
  offset: 0,
  operations: [],
  actorId: "",
  targetKind: "",
  targetId: "",
  projectId: "",
  correlationId: "",
  occurredFrom: "",
  occurredTo: ""
};

const TEXT_PARAMS = ["actorId", "targetKind", "targetId", "projectId", "correlationId", "occurredFrom", "occurredTo"] as const;

/**
 * URL のクエリから一覧の条件を読む。負や数でない offset は 0 にする。
 * @param searchParams 画面の URL のクエリ。
 * @returns 一覧の条件。
 */
export function readAuditRecordsQuery(searchParams: URLSearchParams): AuditRecordsQuery {
  const offset = Number.parseInt(searchParams.get("offset") ?? "0", 10);
  const text = Object.fromEntries(
    TEXT_PARAMS.map((name) => [name, searchParams.get(name)?.trim() ?? ""])
  ) as Record<(typeof TEXT_PARAMS)[number], string>;
  return {
    ...text,
    offset: Number.isFinite(offset) && offset > 0 ? offset : 0,
    operations: [...new Set(searchParams.getAll("operation").map((value) => value.trim()).filter(Boolean))]
  };
}

/**
 * 一覧の相対パス `/admin/audit-records?...` を組み立てる。空の条件は含めない。
 * API（`/v1` の下）と App Router の画面の両方で同じ形を使う。
 * @param query 一覧の条件。
 * @returns `/admin/audit-records?...`
 */
export function buildAuditRecordsPath(query: AuditRecordsQuery): string {
  const params = new URLSearchParams();
  params.set("limit", String(AUDIT_RECORDS_PAGE_SIZE));
  params.set("offset", String(query.offset));
  query.operations.forEach((operation) => params.append("operation", operation));
  TEXT_PARAMS.filter((name) => query[name].trim() !== "").forEach((name) => params.set(name, query[name].trim()));
  return `/admin/audit-records?${params.toString()}`;
}

/**
 * 監査記録の一覧を読む。テナント管理者でなければ 403 で失敗する。
 * @param query 一覧の条件。
 * @returns 監査記録のページ。
 */
export function listAuditRecords(query: AuditRecordsQuery): Promise<AuditRecordPage> {
  return apiGet<AuditRecordPage>(buildAuditRecordsPath(query));
}

/**
 * 日付の入力（`YYYY-MM-DD`、ブラウザの地方時）を、その日の 0 時の ISO 8601（UTC）にする。
 * @param date 日付の入力。空なら空文字。
 * @param addDays 足す日数（上限は翌日の 0 時を含まない端にするため 1）。
 * @returns ISO 8601 の日時。不正な入力は空文字。
 */
export function localDateToIso(date: string, addDays = 0): string {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(date);
  if (!match) return "";
  const local = new Date(Number(match[1]), Number(match[2]) - 1, Number(match[3]) + addDays);
  return Number.isNaN(local.getTime()) ? "" : local.toISOString();
}

/**
 * ISO 8601 の日時を、日付の入力（`YYYY-MM-DD`、ブラウザの地方時）に戻す。
 * @param iso ISO 8601 の日時。空なら空文字。
 * @param addDays 足す日数（上限の端を入力の日付に戻すため -1）。
 * @returns 日付の入力。不正な値は空文字。
 */
export function isoToLocalDate(iso: string, addDays = 0): string {
  if (!iso) return "";
  const parsed = new Date(iso);
  if (Number.isNaN(parsed.getTime())) return "";
  parsed.setDate(parsed.getDate() + addDays);
  const pad = (value: number) => String(value).padStart(2, "0");
  return `${parsed.getFullYear()}-${pad(parsed.getMonth() + 1)}-${pad(parsed.getDate())}`;
}

/** 操作者の絞り込みで選べる候補（ユーザーとサービスアカウント）。 */
export type AuditActorOption = {
  /** Principal ID。監査記録の操作者の ID と同じ値。 */
  principalId: string;
  /** 表示名。 */
  label: string;
  /** Actor の種類（`user` / `service_account`）。 */
  kind: "user" | "service_account";
};

/**
 * ユーザーとサービスアカウントを、操作者の候補（Principal ID と名前）にまとめる。名前順に並べる。
 * @param users ユーザー一覧。
 * @param serviceAccounts サービスアカウント一覧。
 * @returns 操作者の候補。
 */
export function buildAuditActorOptions(
  users: readonly { principalId: string; displayName: string }[],
  serviceAccounts: readonly { principalId: string; name: string }[]
): AuditActorOption[] {
  return [
    ...users.map((user) => ({ principalId: user.principalId, label: user.displayName, kind: "user" as const })),
    ...serviceAccounts.map((account) => ({ principalId: account.principalId, label: account.name, kind: "service_account" as const }))
  ].sort((left, right) => left.label.localeCompare(right.label));
}

