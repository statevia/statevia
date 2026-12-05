/** payload の `changes` の 1 項目（項目名と前後の値）。 */
export type AuditPayloadChange = {
  /** 項目名（camelCase）。 */
  field: string;
  /** 変更前の値。 */
  before: unknown;
  /** 変更後の値。 */
  after: unknown;
};

/** 画面に出すために分けた payload。 */
export type AuditPayloadView = {
  /** 前後の値を残した項目。 */
  changes: AuditPayloadChange[];
  /** 値を残さない項目の名前。 */
  changedFields: string[];
  /** それ以外のキー（置換の前後など）。無ければ null。 */
  rest: Record<string, unknown> | null;
};

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === "object" && value !== null && !Array.isArray(value);

/**
 * 監査記録の payload を「前後」「値を残さない項目」「その他」に分ける。
 * `changes` は `{ field: { before, after } }`、`changedFields` は文字列の配列のときだけ読み、形が違えば「その他」に残す。
 * payload がオブジェクトでなければ、全体を `rest.value` に入れる。
 * @param payload 監査記録の payload（保存した JSON のまま）。
 * @returns 分けた payload。
 */
export function splitAuditPayload(payload: unknown): AuditPayloadView {
  if (payload === null || payload === undefined) return { changes: [], changedFields: [], rest: null };
  if (!isRecord(payload)) return { changes: [], changedFields: [], rest: { value: payload } };

  const { changes, changedFields, ...others } = payload;
  const changeEntries = isRecord(changes) ? Object.entries(changes) : [];
  const parsedChanges = changeEntries
    .filter((entry): entry is [string, Record<string, unknown>] => isRecord(entry[1]))
    .map(([field, value]) => ({ field, before: value.before, after: value.after }));
  const changesReadable = changes === undefined || (isRecord(changes) && parsedChanges.length === changeEntries.length);
  const fieldsReadable =
    changedFields === undefined || (Array.isArray(changedFields) && changedFields.every((field) => typeof field === "string"));

  const rest: Record<string, unknown> = {
    ...others,
    ...(changesReadable ? {} : { changes }),
    ...(fieldsReadable ? {} : { changedFields })
  };
  return {
    changes: changesReadable ? parsedChanges : [],
    changedFields: fieldsReadable && Array.isArray(changedFields) ? changedFields : [],
    rest: Object.keys(rest).length > 0 ? rest : null
  };
}

/**
 * payload の値を 1 行の表示にする。文字列はそのまま、null は「—」、それ以外は JSON。
 * @param value 値。
 * @returns 表示文字列。
 */
export function formatAuditValue(value: unknown): string {
  if (value === null || value === undefined) return "—";
  if (typeof value === "string") return value;
  return JSON.stringify(value);
}
