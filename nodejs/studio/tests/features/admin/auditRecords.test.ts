import { describe, expect, it } from "vitest";
import { formatAuditValue, splitAuditPayload } from "@/features/admin/auditRecordPayload";
import {
  buildAuditActorOptions,
  buildAuditRecordsPath,
  EMPTY_AUDIT_RECORDS_QUERY,
  isoToLocalDate,
  localDateToIso,
  readAuditRecordsQuery
} from "@/features/admin/auditRecordsApi";

describe("buildAuditRecordsPath", () => {
  it("空の条件は含めず、limit と offset は常に付ける", () => {
    // Arrange
    const query = { ...EMPTY_AUDIT_RECORDS_QUERY, offset: 50 };

    // Act
    const path = buildAuditRecordsPath(query);

    // Assert
    expect(path).toBe("/admin/audit-records?limit=50&offset=50");
  });

  it("操作名は繰り返しで並べ、文字列の条件は前後の空白を除く", () => {
    // Arrange
    const query = {
      ...EMPTY_AUDIT_RECORDS_QUERY,
      operations: ["api_key.issued", "user.created"],
      actorId: " actor-1 ",
      correlationId: "trace-1"
    };

    // Act
    const params = new URL(buildAuditRecordsPath(query), "http://localhost").searchParams;

    // Assert
    expect(params.getAll("operation")).toEqual(["api_key.issued", "user.created"]);
    expect(params.get("actorId")).toBe("actor-1");
    expect(params.get("correlationId")).toBe("trace-1");
    expect(params.has("targetId")).toBe(false);
  });
});

describe("readAuditRecordsQuery", () => {
  it("組み立てたパスを読み戻すと同じ条件になる", () => {
    // Arrange
    const query = {
      ...EMPTY_AUDIT_RECORDS_QUERY,
      offset: 100,
      operations: ["project.updated"],
      projectId: "p-1",
      occurredFrom: "2026-12-01T00:00:00.000Z"
    };
    const search = buildAuditRecordsPath(query).split("?")[1];

    // Act
    const read = readAuditRecordsQuery(new URLSearchParams(search));

    // Assert
    expect(read).toEqual(query);
  });

  it("負や数でない offset は 0 にし、重複と空の操作名を除く", () => {
    // Arrange
    const params = new URLSearchParams("offset=-5&operation=a&operation=&operation=a");

    // Act
    const read = readAuditRecordsQuery(params);

    // Assert
    expect(read.offset).toBe(0);
    expect(read.operations).toEqual(["a"]);
  });
});

describe("localDateToIso / isoToLocalDate", () => {
  it("日付の入力を地方時の 0 時の ISO にし、読み戻すと同じ日付になる", () => {
    // Arrange
    const date = "2026-12-04";

    // Act
    const iso = localDateToIso(date);
    const nextDayIso = localDateToIso(date, 1);

    // Assert
    expect(isoToLocalDate(iso)).toBe(date);
    expect(isoToLocalDate(nextDayIso, -1)).toBe(date);
    expect(new Date(nextDayIso).getTime() - new Date(iso).getTime()).toBeGreaterThanOrEqual(23 * 60 * 60 * 1000);
  });

  it("不正な入力は空文字にする", () => {
    // Arrange & Act & Assert
    expect(localDateToIso("2026/12/04")).toBe("");
    expect(isoToLocalDate("not-a-date")).toBe("");
  });
});

describe("splitAuditPayload", () => {
  it("changes を項目ごとの前後に、changedFields を名前の一覧に、残りをその他に分ける", () => {
    // Arrange
    const payload = {
      changes: { displayName: { before: "A", after: "B" } },
      changedFields: ["password"],
      scheduleRunId: "run-1"
    };

    // Act
    const view = splitAuditPayload(payload);

    // Assert
    expect(view.changes).toEqual([{ field: "displayName", before: "A", after: "B" }]);
    expect(view.changedFields).toEqual(["password"]);
    expect(view.rest).toEqual({ scheduleRunId: "run-1" });
  });

  it("置換の前後（members など）はその他として残す", () => {
    // Arrange
    const payload = { members: { before: ["u1"], after: ["u1", "u2"] } };

    // Act
    const view = splitAuditPayload(payload);

    // Assert
    expect(view.changes).toEqual([]);
    expect(view.changedFields).toEqual([]);
    expect(view.rest).toEqual(payload);
  });

  it("形の違う changes と changedFields は捨てずにその他へ回す", () => {
    // Arrange
    const payload = { changes: ["x"], changedFields: [1] };

    // Act
    const view = splitAuditPayload(payload);

    // Assert
    expect(view.changes).toEqual([]);
    expect(view.changedFields).toEqual([]);
    expect(view.rest).toEqual(payload);
  });

  it("null は空、オブジェクトでない値は rest.value に入れる", () => {
    // Arrange & Act & Assert
    expect(splitAuditPayload(null)).toEqual({ changes: [], changedFields: [], rest: null });
    expect(splitAuditPayload(42).rest).toEqual({ value: 42 });
  });
});

describe("formatAuditValue", () => {
  it("文字列はそのまま、null は —、それ以外は JSON にする", () => {
    // Arrange & Act & Assert
    expect(formatAuditValue("text")).toBe("text");
    expect(formatAuditValue(null)).toBe("—");
    expect(formatAuditValue(false)).toBe("false");
    expect(formatAuditValue(["a"])).toBe('["a"]');
  });
});

describe("buildAuditActorOptions", () => {
  it("ユーザーとサービスアカウントを Principal ID と名前の候補にまとめ、名前順に並べる", () => {
    // Arrange
    const users = [{ principalId: "p-user", displayName: "zoe" }];
    const serviceAccounts = [{ principalId: "p-sa", name: "batch" }];

    // Act
    const options = buildAuditActorOptions(users, serviceAccounts);

    // Assert
    expect(options).toEqual([
      { principalId: "p-sa", label: "batch", kind: "service_account" },
      { principalId: "p-user", label: "zoe", kind: "user" }
    ]);
  });
});
