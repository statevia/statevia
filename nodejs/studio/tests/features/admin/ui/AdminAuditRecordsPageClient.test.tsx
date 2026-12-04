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
  targetDisplayName: "bob",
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
    if (path === "/admin/users") return [{ userId: "user-1", principalId: "principal-1", displayName: "Alice" }];
    if (path === "/admin/service-accounts") return [{ serviceAccountId: "sa-1", principalId: "principal-sa", name: "nightly-sync", isActive: true }];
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

  it("一覧に操作者の名前と ID、対象の種類・名前・ID を出し、操作名は辞書の文に写す", async () => {
    // Arrange
    mockApi(async () => page([record]));

    // Act
    renderWithUiText(<AdminAuditRecordsPageClient />);

    // Assert
    expect(await screen.findByText("principal-1")).toBeInTheDocument();
    expect(screen.getAllByText("Alice").length).toBeGreaterThan(0);
    expect(screen.getAllByText("ユーザーを更新").length).toBeGreaterThan(0);
    expect(screen.getByText("bob")).toBeInTheDocument();
    expect(screen.getByText("user-1")).toBeInTheDocument();
  });

  it("行の絞り込みボタンで、その操作者・その対象に絞った URL に移る（他の条件は保つ）", async () => {
    // Arrange
    searchParams = new URLSearchParams("offset=50&correlationId=trace-1");
    mockApi(async () => page([record], 60));
    renderWithUiText(<AdminAuditRecordsPageClient />);
    await screen.findByText("principal-1");

    // Act
    fireEvent.click(screen.getByRole("button", { name: "この操作者で絞る" }));
    fireEvent.click(screen.getByRole("button", { name: "この対象で絞る" }));

    // Assert
    expect(replace).toHaveBeenNthCalledWith(
      1,
      "/admin/audit-records?limit=50&offset=0&actorId=principal-1&correlationId=trace-1",
      { scroll: false }
    );
    expect(replace).toHaveBeenNthCalledWith(
      2,
      "/admin/audit-records?limit=50&offset=0&targetKind=user&targetId=user-1&correlationId=trace-1",
      { scroll: false }
    );
  });

  it("操作者は名前から選び、選ぶと Principal ID で絞る", async () => {
    // Arrange
    mockApi(async () => page([record]));
    renderWithUiText(<AdminAuditRecordsPageClient />);
    await screen.findByText("principal-1");
    await screen.findByRole("option", { name: "nightly-sync" });

    // Act
    fireEvent.change(screen.getByLabelText("操作者"), { target: { value: "principal-sa" } });
    fireEvent.click(screen.getByRole("button", { name: "絞り込む" }));

    // Assert
    expect(replace).toHaveBeenCalledWith("/admin/audit-records?limit=50&offset=0&actorId=principal-sa", { scroll: false });
  });

  it("名前が無い操作者と対象は種類の文言と ID を出し、辞書に無い操作名は値のまま出す", async () => {
    // Arrange
    mockApi(async () =>
      page([
        { ...record, actorDisplayName: null, actorKind: "scheduler", actorId: "schedule-9", targetDisplayName: null, operation: "future.thing" }
      ])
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
    await screen.findByText("principal-1");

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
    await screen.findByText("principal-1");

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
    await screen.findByText("principal-1");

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
    await screen.findByText("principal-1");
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
    await waitFor(() => expect(screen.getByText("principal-1")).toBeInTheDocument());
  });
});
