import { fireEvent, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { AuditRecord, AuditRecordPage } from "@/features/admin/auditRecordsApi";
import { AdminAuditRecordsPageClient } from "@/features/admin/ui/AdminAuditRecordsPageClient";
import * as api from "@/shared/api";
import { renderWithUiText } from "@/tests/testUtils";

const replace = vi.fn();
let searchParams = new URLSearchParams();

vi.mock("next/navigation", () => ({
  useRouter: () => ({ push: vi.fn(), replace }),
  useSearchParams: () => searchParams
}));

vi.mock("@/shared/api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@/shared/api")>()),
  apiGet: vi.fn()
}));

const record: AuditRecord = {
  auditRecordId: "a1",
  seq: 10,
  occurredAt: "2026-12-04T01:02:03Z",
  actorKind: "user",
  actorId: "principal-1",
  actorDisplayName: "Alice",
  correlationId: "trace-1",
  operation: "user.updated",
  targetKind: "user",
  targetId: "user-1",
  projectId: null,
  payload: { changes: { isActive: { before: true, after: false } }, changedFields: ["password"] },
  schemaVersion: 1
};

/**
 * 一覧と Project の GET の応答を入れる。
 * @param list 一覧の応答。
 */
function mockApi(list: () => Promise<AuditRecordPage>): void {
  vi.mocked(api.apiGet).mockImplementation(async (path: string) => {
    if (path.startsWith("/admin/audit-records?")) return list();
    if (path === "/admin/projects") return [];
    throw new Error(`unexpected path: ${path}`);
  });
}

const page = (items: AuditRecord[], totalCount = items.length): AuditRecordPage => ({
  items,
  totalCount,
  offset: 0,
  limit: 50,
  hasMore: totalCount > items.length
});

describe("AdminAuditRecordsPageClient", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    searchParams = new URLSearchParams();
  });

  it("一覧に発生日時・操作者・操作・対象を出し、操作名は辞書の文に写す", async () => {
    // Arrange
    mockApi(async () => page([record]));

    // Act
    renderWithUiText(<AdminAuditRecordsPageClient />);

    // Assert
    expect(await screen.findByText("Alice")).toBeInTheDocument();
    expect(screen.getAllByText("ユーザーを更新").length).toBeGreaterThan(0);
    expect(screen.getByText("user-1")).toBeInTheDocument();
  });

  it("表示名が無い操作者は種類の文言と ID を出し、辞書に無い操作名は値のまま出す", async () => {
    // Arrange
    mockApi(async () =>
      page([{ ...record, actorDisplayName: null, actorKind: "scheduler", actorId: "schedule-9", operation: "future.thing" }])
    );

    // Act
    renderWithUiText(<AdminAuditRecordsPageClient />);

    // Assert
    expect(await screen.findByText("schedule-9")).toBeInTheDocument();
    expect(screen.getAllByText("定期実行").length).toBeGreaterThan(0);
    expect(screen.getByText("future.thing")).toBeInTheDocument();
  });

  it("詳細を開くと相関 ID・前後の表・値を残さない項目が出る", async () => {
    // Arrange
    mockApi(async () => page([record]));
    renderWithUiText(<AdminAuditRecordsPageClient />);
    await screen.findByText("Alice");

    // Act
    fireEvent.click(screen.getByRole("button", { name: "詳細" }));

    // Assert
    expect(screen.getByText("trace-1")).toBeInTheDocument();
    expect(screen.getByText("isActive")).toBeInTheDocument();
    expect(screen.getByText("true")).toBeInTheDocument();
    expect(screen.getByText("false")).toBeInTheDocument();
    expect(screen.getByText("password")).toBeInTheDocument();
  });

  it("絞り込みを当てると条件を URL に写し、先頭ページに戻す", async () => {
    // Arrange
    searchParams = new URLSearchParams("offset=50");
    mockApi(async () => page([record], 60));
    renderWithUiText(<AdminAuditRecordsPageClient />);
    await screen.findByText("Alice");

    // Act
    fireEvent.change(screen.getByLabelText("操作"), { target: { value: "api_key.issued" } });
    fireEvent.change(screen.getByLabelText("相関 ID"), { target: { value: " trace-2 " } });
    fireEvent.click(screen.getByRole("button", { name: "絞り込む" }));

    // Assert
    expect(replace).toHaveBeenCalledWith(
      "/admin/audit-records?limit=50&offset=0&operation=api_key.issued&correlationId=trace-2",
      { scroll: false }
    );
  });

  it("開始日が終了日より後なら URL を変えずに誤りを出す", async () => {
    // Arrange
    mockApi(async () => page([record]));
    renderWithUiText(<AdminAuditRecordsPageClient />);
    await screen.findByText("Alice");

    // Act
    fireEvent.change(screen.getByLabelText("開始日"), { target: { value: "2026-12-05" } });
    fireEvent.change(screen.getByLabelText("終了日（この日を含む）"), { target: { value: "2026-12-04" } });
    fireEvent.click(screen.getByRole("button", { name: "絞り込む" }));

    // Assert
    expect(replace).not.toHaveBeenCalled();
    expect(screen.getByText("開始日は終了日より後にできません。")).toBeInTheDocument();
  });

  it("URL の条件で一覧を読む", async () => {
    // Arrange
    searchParams = new URLSearchParams("operation=user.updated&actorId=principal-1");
    mockApi(async () => page([record]));

    // Act
    renderWithUiText(<AdminAuditRecordsPageClient />);

    // Assert
    await screen.findByText("Alice");
    expect(api.apiGet).toHaveBeenCalledWith("/admin/audit-records?limit=50&offset=0&operation=user.updated&actorId=principal-1");
  });

  it("読み込みに失敗したら空の一覧にせずエラーを出し、再試行で読み直す", async () => {
    // Arrange
    let calls = 0;
    mockApi(async () => {
      calls += 1;
      if (calls === 1) throw new Error("boom");
      return page([record]);
    });
    renderWithUiText(<AdminAuditRecordsPageClient />);
    expect(await screen.findByText("監査記録の読み込みに失敗しました。")).toBeInTheDocument();
    expect(screen.queryByText("条件に合う監査記録はありません。")).toBeNull();

    // Act
    fireEvent.click(screen.getByRole("button", { name: "再試行" }));

    // Assert
    await waitFor(() => expect(screen.getByText("Alice")).toBeInTheDocument());
  });
});
