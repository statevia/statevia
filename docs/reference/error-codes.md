# HTTP エラーコード一覧

| 項目 | 値 |
| --- | --- |
| 種別 | Reference |
| Version | 1.7 |
| 更新日 | 2026-12-07 |
| 関連 | [api-http.md](../specifications/api-http.md), [data-integration.md](../specifications/data-integration.md) |

---

Service API が返す `error.code` の**調べ物**一覧。Normative 契約は [api-http.md](../specifications/api-http.md) §4.3、[data-integration.md](../specifications/data-integration.md) §7 を正とする。

**Version 1.7（2026-12-07）**: テナント内の作成件数が上限に達したときの `TENANT_LIMIT_EXCEEDED`（422）を載せる。

**Version 1.6（2026-11-22）**: `RESOURCE_GRANT_DENIED` をイベント送信（`POST /v1/executions/{id}/events`）にも使う。

**Version 1.5（2026-11-18）**: コードの正本実装を `ApiErrorCodes` に集め、本書の表との一致を CI のテストで確かめる。定期実行の結果のコードは本書の対象外と明記した。

**Version 1.4（2026-11-01）**: リクエストボディ上限超過の `PAYLOAD_TOO_LARGE`（413）を載せる。

**Version 1.3（2026-10-25）**: `RESOURCE_GRANT_DENIED` は閲覧・開始・再開・取消にも使う。

**Version 1.2（2026-09-29）**: Start の実行リソース許可不足 `RESOURCE_GRANT_DENIED` を載せる。

**Version 1.1（2026-09-01）**: 実装に無い `COMMAND_REJECTED` を外し、`STATE_CONFLICT` を載せる。

コードの正本実装は `ApiErrorCodes`（`dotnet/core/application/Statevia.Core.Application.Contracts/ApiErrorCodes.cs`）。例外から応答への写像は主に `ApiExceptionFilter` / `ApiErrorResult` / `TenantContextMiddleware` / 各 Service。本書の表と `ApiErrorCodes` の一致は CI のテスト（`ErrorCodeDocsConsistencyTests`）が確かめるので、コードを足すときは両方を同じ変更で直す。

定期実行の失敗の記録（`schedule_runs.error_code`。`START_FAILED`・`REPORT_FAILED`・`TENANT_NOT_ACTIVE` など）と、Action の実行結果のコードは HTTP の応答に出ないので、本書の対象外とする。

## 応答形（共通）

```json
{
  "error": {
    "code": "VALIDATION_ERROR",
    "message": "…",
    "details": { }
  }
}
```

- `details` は 422 の定義検証・ModelState 等で `{ "field", "message" }[]` またはオブジェクト。
- 機微値（action input/output 等）は [io-log-masking.md](../specifications/platform/io-log-masking.md) に従い `details` / ログに含めない。

## 一覧（HTTP ステータス順）

### 401 Unauthorized

| `error.code` | 典型状況 | 備考 |
| --- | --- | --- |
| `UNAUTHORIZED` | JWT / API キー不正、Principal 未解決、Runtime API で認証なし | 既定の認証失敗 |
| `TENANT_UNRESOLVED` | `X-Tenant-Id` の `tenant_key` が存在しない | [security-runtime.md](../specifications/platform/security-runtime.md) Lifecycle |

### 403 Forbidden

| `error.code` | 典型状況 | 備考 |
| --- | --- | --- |
| `PERMISSION_DENIED` | semantic permission key 不足 | [permission-keys.md](permission-keys.md) |
| `PROJECT_ACCESS_DENIED` | プロジェクト `project_accesses` のロール不足（例: Reader のみで Start） | 存在秘匿のため未登録は **404** |
| `RESOURCE_GRANT_DENIED` | User / ServiceAccount の実行リソース許可に無い project または定義で閲覧、Start、Resume、イベント送信、Cancel、または定期実行へ割り当てた | 行が無い種別は追加制限なし。未所属と未登録の定義は **404** |
| `FORBIDDEN` | テナント管理者必須、テナント非 Active（汎用）、その他拒否 | Admin API 等 |
| `TENANT_SUSPENDED` | テナント `Suspended` | fail-closed |
| `TENANT_ARCHIVED` | テナント `Archived` | 復帰不可 |
| `TENANT_HEADER_MISMATCH` | JWT `tenant_key` と `X-Tenant-Id` 不一致 | 移行期 |
| `PRINCIPAL_INACTIVE` | Principal 無効（`disabled_at` / `deleted_at` / `is_active=false`） | Resume / Cancel 等 |

### 404 Not Found

| `error.code` | 典型状況 | 備考 |
| --- | --- | --- |
| `NOT_FOUND` | リソース未存在、他テナント秘匿 | 定義・実行・graph 等 |

### 409 Conflict

| `error.code` | 典型状況 | 備考 |
| --- | --- | --- |
| `IDEMPOTENCY_KEY_CONFLICT` | 同一 `X-Idempotency-Key` で本文が異なる | `POST /v1/executions` のみ |
| `STATE_CONFLICT` | 状態競合（例: 未削除定義の復元） | catalog restore |

### 413 Payload Too Large

| `error.code` | 典型状況 | 備考 |
| --- | --- | --- |
| `PAYLOAD_TOO_LARGE` | リクエストボディが `[RequestSizeLimit]` の上限を超えた | 定義の作成・検証・publish（2MiB）。YAML 自体の上限超過は 422 |

### 422 Unprocessable Entity

| `error.code` | 典型状況 | 備考 |
| --- | --- | --- |
| `VALIDATION_ERROR` | 入力検証失敗、定義コンパイル失敗、`ArgumentException` | 既定。`error.details` あり得る |
| `DEFINITION_MIGRATION_REQUIRED` | 版共存・Legacy 定義の再 compile が必要 | Module 複数版ロード等 |
| `MODULE_VERSION_RESOLUTION_FAILED` | compile 時の Module 版解決失敗 | alias / range 不一致 |
| `TENANT_LIMIT_EXCEEDED` | テナント内の件数がテナント上限に達していて、作成できない | `error.details` は `{ "limitKey", "limit" }`（達した上限のキーと件数）。入力を直しても通らない。上限を変えられるのは運用者だけ |

### 500 Internal Server Error

| `error.code` | 典型状況 | 備考 |
| --- | --- | --- |
| `INTERNAL_ERROR` | 未処理例外 | クライアント向けに内部詳細を含めない |

## 関連

- HTTP 契約: [api-http.md](../specifications/api-http.md)
- UI エラー表示: [data-integration.md](../specifications/data-integration.md) §7
- OpenAPI: [api-openapi.md](api-openapi.md)
