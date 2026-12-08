import { describe, expect, it, vi, beforeEach } from "vitest";
import { fireEvent, screen, waitFor } from "@testing-library/react";
import { DefinitionsPageClient } from "@/features/definitions/ui/DefinitionsPageClient";
import { renderWithUiText, testProjectId } from "@/tests/testUtils";

const replaceMock = vi.fn();
const pushMock = vi.fn();
let searchParams = new URLSearchParams("limit=20&offset=0");

vi.mock("next/navigation", () => ({
  useRouter: () => ({ push: pushMock, replace: replaceMock }),
  useSearchParams: () => searchParams
}));

vi.mock("@/shared/api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/shared/api")>();
  return {
    ...actual,
    apiGet: vi.fn(),
    apiDelete: vi.fn(),
    apiPost: vi.fn()
  };
});

import { apiDelete, apiGet, apiPost } from "@/shared/api";
import { buildDefinitionsListPath } from "@/features/definitions/api";

describe("DefinitionsPageClient", () => {
  beforeEach(() => {
    searchParams = new URLSearchParams("limit=20&offset=0");
    replaceMock.mockReset();
    pushMock.mockReset();
    vi.mocked(apiGet).mockReset();
    vi.mocked(apiDelete).mockReset();
    vi.mocked(apiPost).mockReset();
    vi.mocked(apiGet).mockResolvedValue({ items: [], totalCount: 0 });
    vi.mocked(apiDelete).mockResolvedValue(undefined);
    vi.mocked(apiPost).mockResolvedValue({
      displayId: "def-1",
      resourceId: "res-1",
      name: "Demo",
      createdAt: "2026-01-01T00:00:00Z",
      updatedAt: "2026-01-01T00:00:00Z"
    });
  });

  it("定義一覧を読み込んで空状態を表示する", async () => {
    // Arrange / Act
    renderWithUiText(<DefinitionsPageClient />);

    // Assert
    await waitFor(() => {
      expect(apiGet).toHaveBeenCalled();
    });
    expect(apiGet).toHaveBeenCalledWith(
      `/definitions?limit=20&offset=0&sortBy=createdAt&sortOrder=desc&projectId=${testProjectId}`
    );
  });

  it("削除済みを含むトグルで includeDeleted=true の URL に置換する", async () => {
    // Arrange
    renderWithUiText(<DefinitionsPageClient />);
    await waitFor(() => {
      expect(apiGet).toHaveBeenCalled();
    });

    // Act
    fireEvent.click(screen.getByLabelText("削除済みを含む"));

    // Assert
    expect(replaceMock).toHaveBeenCalledWith(
      buildDefinitionsListPath({
        pagination: { limit: 20, offset: 0 },
        sort: { sortBy: "createdAt", sortOrder: "desc" },
        includeDeleted: true
      }),
      { scroll: false }
    );
  });

  it("active 行の削除確認後に apiDelete を呼ぶ", async () => {
    // Arrange
    vi.mocked(apiGet).mockResolvedValue({
      items: [
        {
          displayId: "def-1",
          resourceId: "res-1",
          name: "Demo",
          createdAt: "2026-01-01T00:00:00Z",
          updatedAt: "2026-01-01T00:00:00Z"
        }
      ],
      totalCount: 1
    });
    renderWithUiText(<DefinitionsPageClient />);
    await waitFor(() => {
      expect(screen.getByText("Demo")).toBeInTheDocument();
    });

    // Act
    fireEvent.click(screen.getByRole("button", { name: "削除" }));
    fireEvent.change(screen.getByLabelText("確認のため、「Demo」と入力してください"), { target: { value: "Demo" } });
    fireEvent.click(screen.getByRole("button", { name: "削除する" }));

    // Assert
    await waitFor(() => {
      expect(apiDelete).toHaveBeenCalledWith("/definitions/def-1");
    });
  });

  it("削除は定義名を入力するまで確定できない", async () => {
    // Arrange
    vi.mocked(apiGet).mockResolvedValue({
      items: [
        {
          displayId: "def-1",
          resourceId: "res-1",
          name: "Demo",
          createdAt: "2026-01-01T00:00:00Z",
          updatedAt: "2026-01-01T00:00:00Z"
        }
      ],
      totalCount: 1
    });
    renderWithUiText(<DefinitionsPageClient />);
    await screen.findByText("Demo");

    // Act
    fireEvent.click(screen.getByRole("button", { name: "削除" }));
    fireEvent.change(screen.getByLabelText("確認のため、「Demo」と入力してください"), { target: { value: "Dem" } });

    // Assert
    expect(screen.getByRole("button", { name: "削除する" })).toBeDisabled();
    expect(apiDelete).not.toHaveBeenCalled();
  });

  it("無効な検索語は入力欄の下にエラーを出し、URL を変えない", async () => {
    // Arrange
    vi.mocked(apiGet).mockResolvedValue({ items: [], totalCount: 0 });
    renderWithUiText(<DefinitionsPageClient />);
    const searchInput = await screen.findByLabelText("名前検索（部分一致）");

    // Act
    fireEvent.change(searchInput, { target: { value: "bad word!" } });
    fireEvent.click(screen.getByRole("button", { name: "検索" }));

    // Assert
    expect(await screen.findByRole("alert")).toHaveTextContent("検索キーワードは半角英数字");
    expect(replaceMock).not.toHaveBeenCalled();
  });

  it("名前の検索のチップを外すと name を消した URL に置換する", async () => {
    // Arrange
    searchParams = new URLSearchParams("limit=20&offset=0&name=order");
    vi.mocked(apiGet).mockResolvedValue({ items: [], totalCount: 0 });
    renderWithUiText(<DefinitionsPageClient />);

    // Act
    fireEvent.click(await screen.findByRole("button", { name: "名前: order を外す" }));

    // Assert
    expect(replaceMock).toHaveBeenCalledWith(expect.not.stringContaining("name="), { scroll: false });
  });

  it("削除済み行の復元確認後に apiPost restore を呼ぶ", async () => {
    // Arrange
    searchParams = new URLSearchParams("limit=20&offset=0&includeDeleted=true");
    vi.mocked(apiGet).mockResolvedValue({
      items: [
        {
          displayId: "def-1",
          resourceId: "res-1",
          name: "Demo",
          createdAt: "2026-01-01T00:00:00Z",
          updatedAt: "2026-01-01T00:00:00Z",
          deletedAt: "2026-07-01T00:00:00Z"
        }
      ],
      totalCount: 1
    });
    renderWithUiText(<DefinitionsPageClient />);
    await waitFor(() => {
      expect(screen.getByText("Demo")).toBeInTheDocument();
    });

    // Act
    fireEvent.click(screen.getByRole("button", { name: "復元" }));
    fireEvent.click(screen.getByRole("button", { name: "復元する" }));

    // Assert
    await waitFor(() => {
      expect(apiPost).toHaveBeenCalledWith("/definitions/def-1/restore", {});
    });
  });

  it("復元がテナント上限で拒否されたら、エラーのトーストではなく上限の案内を出す", async () => {
    // Arrange
    searchParams = new URLSearchParams("limit=20&offset=0&includeDeleted=true");
    vi.mocked(apiGet).mockResolvedValue({
      items: [
        {
          displayId: "def-1",
          resourceId: "res-1",
          name: "Demo",
          createdAt: "2026-01-01T00:00:00Z",
          updatedAt: "2026-01-01T00:00:00Z",
          deletedAt: "2026-07-01T00:00:00Z"
        }
      ],
      totalCount: 1
    });
    vi.mocked(apiPost).mockRejectedValue({
      status: 422,
      error: {
        code: "TENANT_LIMIT_EXCEEDED",
        message: "The tenant limit 'tenant.definitions' (2000) has been reached.",
        details: { limitKey: "tenant.definitions", limit: 2000 }
      }
    });
    renderWithUiText(<DefinitionsPageClient />);
    await waitFor(() => {
      expect(screen.getByText("Demo")).toBeInTheDocument();
    });

    // Act
    fireEvent.click(screen.getByRole("button", { name: "復元" }));
    fireEvent.click(screen.getByRole("button", { name: "復元する" }));

    // Assert
    expect(await screen.findByText("テナントの上限に達しているため、これ以上は増やせません")).toBeInTheDocument();
    expect(screen.getByText(/このテナントで持てる定義は 2000 件までです。/)).toBeInTheDocument();
    expect(screen.queryByText(/422/)).toBeNull();
  });

  it("復元に成功したあと、次の復元が上限で拒否されたら、前の成功のトーストを消して案内だけを出す", async () => {
    // Arrange
    searchParams = new URLSearchParams("limit=20&offset=0&includeDeleted=true");
    vi.mocked(apiGet).mockResolvedValue({
      items: [
        {
          displayId: "def-1",
          resourceId: "res-1",
          name: "Demo",
          createdAt: "2026-01-01T00:00:00Z",
          updatedAt: "2026-01-01T00:00:00Z",
          deletedAt: "2026-07-01T00:00:00Z"
        }
      ],
      totalCount: 1
    });
    vi.mocked(apiPost)
      .mockResolvedValueOnce({})
      .mockRejectedValueOnce({
        status: 422,
        error: {
          code: "TENANT_LIMIT_EXCEEDED",
          message: "The tenant limit 'tenant.definitions' (2000) has been reached.",
          details: { limitKey: "tenant.definitions", limit: 2000 }
        }
      });
    renderWithUiText(<DefinitionsPageClient />);
    await waitFor(() => {
      expect(screen.getByText("Demo")).toBeInTheDocument();
    });
    fireEvent.click(screen.getByRole("button", { name: "復元" }));
    fireEvent.click(screen.getByRole("button", { name: "復元する" }));
    expect(await screen.findByText("定義を復元しました。")).toBeInTheDocument();

    // Act
    fireEvent.click(screen.getByRole("button", { name: "復元" }));
    fireEvent.click(screen.getByRole("button", { name: "復元する" }));

    // Assert
    expect(await screen.findByText("テナントの上限に達しているため、これ以上は増やせません")).toBeInTheDocument();
    expect(screen.queryByText("定義を復元しました。")).toBeNull();
  });

  it("definitions.write があれば新規作成ボタンを出す", async () => {
    // Arrange / Act
    renderWithUiText(<DefinitionsPageClient />);

    // Assert
    expect(await screen.findByRole("link", { name: "新しい定義を作成" })).toBeInTheDocument();
  });

  it("Project ロールが足りても definitions.write が無ければ新規作成ボタンを出さない", async () => {
    // Arrange / Act
    renderWithUiText(<DefinitionsPageClient />, { permissions: ["definitions.read"] });

    // Assert
    await waitFor(() => {
      expect(apiGet).toHaveBeenCalled();
    });
    expect(screen.queryByRole("link", { name: "新しい定義を作成" })).not.toBeInTheDocument();
  });

  it("definitions.write が無ければ active 行に削除ボタンを出さない", async () => {
    // Arrange
    vi.mocked(apiGet).mockResolvedValue({
      items: [
        {
          displayId: "def-1",
          resourceId: "res-1",
          name: "Demo",
          createdAt: "2026-01-01T00:00:00Z",
          updatedAt: "2026-01-01T00:00:00Z"
        }
      ],
      totalCount: 1
    });

    // Act
    renderWithUiText(<DefinitionsPageClient />, { permissions: ["definitions.read"] });

    // Assert
    expect(await screen.findByText("Demo")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "削除" })).not.toBeInTheDocument();
  });

  it("definitions.write が無ければ削除済み行に復元ボタンを出さない", async () => {
    // Arrange
    searchParams = new URLSearchParams("limit=20&offset=0&includeDeleted=true");
    vi.mocked(apiGet).mockResolvedValue({
      items: [
        {
          displayId: "def-1",
          resourceId: "res-1",
          name: "Demo",
          createdAt: "2026-01-01T00:00:00Z",
          updatedAt: "2026-01-01T00:00:00Z",
          deletedAt: "2026-07-01T00:00:00Z"
        }
      ],
      totalCount: 1
    });

    // Act
    renderWithUiText(<DefinitionsPageClient />, { permissions: ["definitions.read"] });

    // Assert
    expect(await screen.findByText("Demo")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "復元" })).not.toBeInTheDocument();
  });

  it("最後の実行は状態と待機中の印を出して実行の詳細へリンクし、無ければまだ実行していないと出す", async () => {
    // Arrange
    vi.mocked(apiGet).mockResolvedValue({
      items: [
        {
          displayId: "def-1",
          resourceId: "res-1",
          name: "Waiting",
          createdAt: "2026-01-01T00:00:00Z",
          updatedAt: "2026-01-01T00:00:00Z",
          lastExecution: {
            displayId: "ExW1",
            status: "ACTIVE",
            startedAt: "2026-01-02T00:00:00Z",
            updatedAt: "2026-01-02T00:00:00Z",
            waiting: true
          }
        },
        {
          displayId: "def-2",
          resourceId: "res-2",
          name: "Fresh",
          createdAt: "2026-01-01T00:00:00Z",
          updatedAt: "2026-01-01T00:00:00Z",
          lastExecution: null
        }
      ],
      totalCount: 2
    });

    // Act
    renderWithUiText(<DefinitionsPageClient />);

    // Assert
    const link = await screen.findByTitle("ExW1");
    expect(link).toHaveAttribute("href", "/executions/ExW1");
    expect(link).toHaveTextContent("ACTIVE");
    expect(link).toHaveTextContent("待機中");
    expect(screen.getByText("まだ実行していません")).toBeInTheDocument();
  });

  it("並び順で更新日時を選ぶと sortBy=updatedAt の 1 ページ目へ移る", async () => {
    // Arrange
    renderWithUiText(<DefinitionsPageClient />);
    await waitFor(() => expect(apiGet).toHaveBeenCalled());

    // Act
    fireEvent.change(screen.getByLabelText("並び順"), { target: { value: "updatedAt:desc" } });

    // Assert
    expect(replaceMock).toHaveBeenCalledWith(
      expect.stringContaining("sortBy=updatedAt&sortOrder=desc"),
      { scroll: false }
    );
  });
});
