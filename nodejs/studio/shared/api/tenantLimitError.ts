import type { ApiError } from "./apiError";

/** テナント上限に達して作成を拒否されたときの `error.code`。Service API の 422 に付く。 */
const TENANT_LIMIT_EXCEEDED_CODE = "TENANT_LIMIT_EXCEEDED";

/** テナント上限（ソフトリミット）に達して、作成を拒否された内容。 */
export type TenantLimitExceeded = {
  /** 達した上限のキー（`tenant.projects` / `tenant.definitions` / `tenant.schedules`）。知らないキーも入りうる。 */
  limitKey: string;
  /** そのテナントの上限の件数。応答に数値が無ければ null。 */
  limit: number | null;
};

/**
 * `error.details` がキーと値の組（配列でも null でもない）か。
 * @param details 422 の details。
 * @returns キーと値の組なら true。
 */
function isDetailRecord(details: ApiError["error"]["details"]): details is Record<string, unknown> {
  return typeof details === "object" && details !== null && !Array.isArray(details);
}

/**
 * API の失敗が「テナント上限に達した」（422 `TENANT_LIMIT_EXCEEDED`）かを読む。
 * 入力の誤り（422 `VALIDATION_ERROR`）と区別して、入力欄のエラーではなく上限の案内を出すために使う。
 * @param error `apiPost` などが投げた値。
 * @returns 上限に達したときはキーと件数。それ以外は null。
 */
export function readTenantLimitExceeded(error: unknown): TenantLimitExceeded | null {
  if (typeof error !== "object" || error === null || !("error" in error)) return null;
  const apiError = error as ApiError;
  if (apiError.status !== 422 || apiError.error?.code !== TENANT_LIMIT_EXCEEDED_CODE) return null;
  const details = apiError.error.details;
  const record = isDetailRecord(details) ? details : {};
  return {
    limitKey: typeof record.limitKey === "string" ? record.limitKey : "",
    limit: typeof record.limit === "number" && Number.isFinite(record.limit) ? record.limit : null,
  };
}
