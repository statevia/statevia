import { describe, expect, it } from "vitest";
import { readTenantLimitExceeded } from "@/shared/api/tenantLimitError";

describe("readTenantLimitExceeded", () => {
  it("422 の TENANT_LIMIT_EXCEEDED からキーと件数を読む", () => {
    // Arrange
    const error = {
      status: 422,
      error: {
        code: "TENANT_LIMIT_EXCEEDED",
        message: "The tenant limit 'tenant.projects' (200) has been reached.",
        details: { limitKey: "tenant.projects", limit: 200 },
      },
    };

    // Act
    const result = readTenantLimitExceeded(error);

    // Assert
    expect(result).toEqual({ limitKey: "tenant.projects", limit: 200 });
  });

  it("details が無い、null、または形が違うときは、キーを空に、件数を null にする", () => {
    // Arrange
    const errors = [
      { status: 422, error: { code: "TENANT_LIMIT_EXCEEDED", message: "m" } },
      { status: 422, error: { code: "TENANT_LIMIT_EXCEEDED", message: "m", details: [{ field: "x" }] } },
      { status: 422, error: { code: "TENANT_LIMIT_EXCEEDED", message: "m", details: { limitKey: 1, limit: "200" } } },
      { status: 422, error: { code: "TENANT_LIMIT_EXCEEDED", message: "m", details: null } },
      { status: 422, error: { code: "TENANT_LIMIT_EXCEEDED", message: "m", details: { limitKey: "", limit: Number.NaN } } },
    ];

    // Act
    const results = errors.map(readTenantLimitExceeded);

    // Assert
    expect(results).toEqual([
      { limitKey: "", limit: null },
      { limitKey: "", limit: null },
      { limitKey: "", limit: null },
      { limitKey: "", limit: null },
      { limitKey: "", limit: null },
    ]);
  });

  it("入力の誤りの 422、別のステータス、API の失敗でない値は null にする", () => {
    // Arrange
    const errors: unknown[] = [
      { status: 422, error: { code: "VALIDATION_ERROR", message: "m", details: { field: "slug" } } },
      { status: 409, error: { code: "TENANT_LIMIT_EXCEEDED", message: "m" } },
      { error: { code: "TENANT_LIMIT_EXCEEDED", message: "m" } },
      new Error("network"),
      null,
      "TENANT_LIMIT_EXCEEDED",
    ];

    // Act
    const results = errors.map(readTenantLimitExceeded);

    // Assert
    expect(results).toEqual([null, null, null, null, null, null]);
  });
});
