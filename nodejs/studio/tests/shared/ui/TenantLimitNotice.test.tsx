import { afterEach, describe, expect, it, vi } from "vitest";
import { screen } from "@testing-library/react";
import { TenantLimitNotice } from "@/shared/ui/TenantLimitNotice";
import { renderWithUiText } from "@/tests/testUtils";

describe("TenantLimitNotice", () => {
  afterEach(() => {
    // jsdom には scrollIntoView が無い。テストで足した分を消す。
    Reflect.deleteProperty(Element.prototype, "scrollIntoView");
  });

  it("達していなければ何も出さない", () => {
    // Arrange / Act
    renderWithUiText(<TenantLimitNotice exceeded={null} />);

    // Assert
    expect(screen.queryByRole("status")).toBeNull();
  });

  it.each([
    ["tenant.projects", "このテナントで作れるプロジェクトは 200 件までです。プロジェクトは削除できません。"],
    [
      "tenant.definitions",
      "このテナントで持てる定義は 200 件までです。使わない定義を削除すると、その分だけ作成や復元ができます。削除した定義は、件数が上限を下回るまで復元できません。",
    ],
    [
      "tenant.schedules",
      "このテナントで持てる定期実行は 200 件までです（無効のものも数えます）。使わない定期実行を削除すると、その分だけ作成できます。削除した定期実行は元に戻せません。",
    ],
    ["tenant.unknown", "このテナントで持てる件数は 200 件までです。"],
  ])("%s の文と、上限を上げられるのは運用者だけであることを、エラーではなく注意として出す", (limitKey, message) => {
    // Arrange / Act
    renderWithUiText(<TenantLimitNotice exceeded={{ limitKey, limit: 200 }} />);

    // Assert
    const notice = screen.getByRole("status");
    expect(notice).toHaveTextContent("テナントの上限に達しているため、これ以上は増やせません");
    expect(notice).toHaveTextContent(message);
    expect(notice).toHaveTextContent("もう一度試しても結果は変わりません。上限を上げられるのはシステムの運用者だけです。");
    expect(screen.queryByRole("alert")).toBeNull();
  });

  it("出たときに、案内が見える位置までスクロールする", () => {
    // Arrange
    const scrollIntoView = vi.fn();
    Element.prototype.scrollIntoView = scrollIntoView;

    // Act
    renderWithUiText(<TenantLimitNotice exceeded={{ limitKey: "tenant.definitions", limit: 2000 }} />);

    // Assert
    expect(scrollIntoView).toHaveBeenCalledWith({ block: "nearest" });
  });

  it("件数が読めないときは、件数を含まない文を出す", () => {
    // Arrange / Act
    renderWithUiText(<TenantLimitNotice exceeded={{ limitKey: "tenant.projects", limit: null }} />);

    // Assert
    expect(screen.getByRole("status")).toHaveTextContent("このテナントで持てる件数の上限に達しています。");
  });

  it("英語の辞書でも文を出す", () => {
    // Arrange / Act
    renderWithUiText(<TenantLimitNotice exceeded={{ limitKey: "tenant.schedules", limit: 500 }} />, { locale: "en" });

    // Assert
    expect(screen.getByRole("status")).toHaveTextContent("This tenant can have up to 500 schedules, including disabled ones.");
  });
});
