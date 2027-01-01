import { describe, expect, it } from "vitest";
import { executionsUiTextEn } from "@/features/executions/i18n/en";
import { executionsUiTextJa } from "@/features/executions/i18n/ja";
import { describeNodeFailure } from "@/features/executions/lib/nodeFailureText";
import type { NodeFailureDTO } from "@/features/executions/types";

const dictionaries = [
  ["ja", executionsUiTextJa.nodeDetail.failure],
  ["en", executionsUiTextEn.nodeDetail.failure],
] as const;

const fixedTextCodes = [
  ["action.failed", "actionFailed"],
  ["action.binding.rejected", "bindingRejected"],
  ["action.host.not_configured", "hostNotConfigured"],
  ["action.host.busy", "hostBusy"],
  ["action.host.unavailable", "hostUnavailable"],
  ["action.timeout", "timeout"],
  ["action.not_found", "notFound"],
  ["action.sandbox.not_configured", "sandboxNotConfigured"],
  ["action.outcome_unknown", "outcomeUnknown"],
  ["execution.restore_failed", "executionRestoreFailed"],
  ["execution.restore_limit_exceeded", "executionRestoreLimitExceeded"],
  ["execution.value.too_deep", "executionValueTooDeep"],
] as const;

function failureOf(code: string, args: Record<string, string> = {}): NodeFailureDTO {
  return { code, arguments: args };
}

describe("describeNodeFailure", () => {
  describe.each(dictionaries)("辞書 %s", (_locale, text) => {
    it.each(fixedTextCodes)("公開コード %s は対応する固定の文になる", (code, key) => {
      // Arrange
      const failure = failureOf(code);

      // Act
      const description = describeNodeFailure(failure, text);

      // Assert
      expect(description).toBe(text[key]);
    });

    it("一覧に無いコードは汎用の文になる", () => {
      // Arrange
      const failure = failureOf("acme.custom");

      // Act
      const description = describeNodeFailure(failure, text);

      // Assert
      expect(description).toBe(text.unknown);
    });

    it("バインディング未解決でスロットと参照名があれば、両方を文に埋める", () => {
      // Arrange
      const failure = failureOf("action.binding.unavailable", { slot: "pageSize", bindingName: "order-page-size" });

      // Act
      const description = describeNodeFailure(failure, text);

      // Assert
      expect(description).toContain("pageSize");
      expect(description).toContain("order-page-size");
    });

    it("バインディング未解決でスロットだけなら、スロットだけを文に埋める", () => {
      // Arrange
      const failure = failureOf("action.binding.unavailable", { slot: "pageSize" });

      // Act
      const description = describeNodeFailure(failure, text);

      // Assert
      expect(description).toContain("pageSize");
      expect(description).toBe(text.bindingUnavailable("pageSize", null));
    });

    it("バインディング未解決で引数が無ければ、引数なしの文になる", () => {
      // Arrange
      const failure = failureOf("action.binding.unavailable");

      // Act
      const description = describeNodeFailure(failure, text);

      // Assert
      expect(description).toBe(text.bindingUnavailable(null, null));
      expect(description).not.toContain("null");
    });

    it("コードの併記はコードを含む", () => {
      // Act
      const label = text.code("action.timeout");

      // Assert
      expect(label).toContain("action.timeout");
    });
  });
});
