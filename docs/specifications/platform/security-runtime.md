# Runtime Security Boundary

| 項目 | 値 |
| --- | --- |
| 種別 | Specification |
| Version | 1.2.11 |
| 更新日 | 2027-01-02 |
| 関連 | [decisions/action-module-signing.md](../../decisions/action-module-signing.md), [actions/platform.md](../actions/platform.md) |

---

## Normative 要約

- **MUST**: Runtime API は Principal 必須（JWT / API キー）+ `X-Tenant-Id`（`tenant_key`）。
- **MUST**: テナント境界を跨ぐデータアクセスを許可してはならない（QueryFilter + 認可）。
- **MUST**: 停止・アーカイブテナントへの API は fail-closed（403）。
- **MUST**: 一時停止の前に受け付けた開始・再開を、停止を理由に捨ててはならない。保留し、解除の後に適用する。
- **SHOULD**: `tenant_key` は immutable として扱う（alias 施策まで変更しない）。

---

## 概要

Service API のテナント・Principal・認証・認可の境界を定義する。現行（E3 反映）では **単一テナント前提の QueryFilter**、**JWT / API キー + 移行期 `X-Tenant-Id`**、**Runtime API の Principal 必須化**、**テナントライフサイクルの fail-closed** を固定する。

## テナント識別子

| 識別子 | 用途 | 変更 |
| --- | --- | --- |
| `tenants.tenant_id`（UUID） | 内部 FK・JWT クレーム | 不変 |
| `tenant_key` | SDK / CLI / `X-Tenant-Id` / 既存 `tenant_id` varchar | **immutable**（alias 施策まで変更しない） |

実行系テーブルの `tenant_id` は **`tenants.tenant_id`（UUID）FK**（マイグレーション `ExecutionTenantIdUuidFk`）。HTTP の `X-Tenant-Id` は引き続き **`tenant_key`**。

## LifecycleTransitionPolicy

### 状態

| 値 | 意味 |
| --- | --- |
| `Active` | 通常利用可能 |
| `Suspended` | 一時停止（支払停止・abuse 等）。API は fail-closed |
| `Archived` | 論理終了。復帰不可 |

### 初期状態

- 新規テナント作成時の初期状態は **`Active`**。

### 許可遷移

| From | To |
| --- | --- |
| `Active` | `Suspended`, `Archived` |
| `Suspended` | `Active`, `Archived` |
| `Archived` | （なし） |

`Archived` から `Active` / `Suspended` への復帰は **禁止**。

### API 挙動（非 Active）

| 状態 | HTTP | コード |
| --- | --- | --- |
| `Suspended` | 403 Forbidden | `TENANT_SUSPENDED` |
| `Archived` | 403 Forbidden | `TENANT_ARCHIVED` |
| テナント未解決 | 401 Unauthorized | `TENANT_UNRESOLVED` |

### 受け付け済みの処理（非 Active）

API が受け付けた後にテナントが非 Active になると、Worker は取り出した work item を次のように扱う。

| work item | `Suspended` | `Archived` |
| --- | --- | --- |
| `Start` / `Resume`（Delay の期限、分岐の子の終わりの通知、止まった実行の引き継ぎを含む） | 適用せずに保留する。試行の回数に数えず、約 1 分ごとに確かめ直し、`Active` に戻った後に適用する（ログ `70025`） | 適用せずに終える（ログ `70026`、Warning）。実行は終端にならずに残る |
| `Cancel` | 適用する | 適用する |

- 非 Active になった時点で Worker が動かしている実行は止めない。次の待機か終端まで進む。止めるときは、非 Active にする前に Cancel する（非 Active のテナントの API は 403 になる）。
- 実行かテナントが見つからない work item は、適用せずに終える（ログ `70027`、Warning）。
- 定期実行は、非 Active の間は開始しない。その間の回は、解除しても開始しない。

## CrossTenantExecutionPolicy

**現時点: 未確定（単一テナント前提）**

- Tenant A から Tenant B のワークフローを起動する federation は **採用しない**。
- QueryFilter は **現在解決済みテナント 1 件**のみを対象とする。
- 将来 federation を許可する場合は、本節を改訂し、専用 capability と監査経路を追加してから実装する。

## ITenantContext と HasQueryFilter

- **`ITenantContextAccessor`**（AsyncLocal ベース）が HTTP / ワーカー共通のテナント文脈を保持する。
- **`ITenantContext` 未設定（fail-closed）** 時、テナント列を持つ DbSet の `HasQueryFilter` は **0 件**を返す。
- **`IgnoreQueryFilters()`** は **`IPlatformDataAccess`**（platform 専用層）にのみ許容する。それ以外での利用はレビュー必須。

## TenantExecutionScope

- バックグラウンド処理（投影キュー等）では **`TenantExecutionScope`** を標準入口とする。
- AsyncLocal **単独依存を避け**、重要パスでは明示的な tenant 引数との併用余地を残す（設計上の推奨）。

## 認証（初版）

### JWT クレーム

| クレーム | 内容 |
| --- | --- |
| `tenant_id` | テナント内部 UUID |
| `tenant_key` | 外部向けキー |
| `principal_id` | 実行主体 UUID |
| `sub` | principal_id と同値（互換） |

### 移行期 `X-Tenant-Id` と Runtime API 認証

- Runtime API（`/v1/definitions` / `/v1/executions`）は **Principal 必須**。JWT または API キーで `ITenantContext.PrincipalId` を解決する。
- JWT / API キー **なし** + `X-Tenant-Id` のみ: Runtime API は **401**（`UNAUTHORIZED`）。
- JWT **あり** かつ `X-Tenant-Id` **あり**: **`tenant_key` が一致しない場合は 403**（`TENANT_HEADER_MISMATCH`）。
- `X-Tenant-Id` は **移行専用**であり恒久仕様ではない（`docs/specifications/api-http.md` 参照）。

### Credential

| 種別 | 初版 |
| --- | --- |
| Password + JWT | 実装（`POST /v1/auth/login`。識別子は `tenantKey` + `username` + `password`。メールは任意連絡先でテナント内一意） |
| API キー | 実装（`X-Api-Key`、prefix + SHA-256 hash 検証、`last_used_at` 更新） |
| OIDC / PAT | 設計余地のみ（未実装） |

パスワードは ASP.NET Core `PasswordHasher` で保存する。新規・更新時の平文は **8〜128 文字・空白なし**（記号可。大文字小文字の混在は必須にしない。履歴照合なし）。ログイン時の現行パスワードにはこの制約をかけない。API キーは **平文非保存**（prefix + SHA-256 ハッシュ）。有効スコープは **`effective = expanded_permissions ∩ allowed_scopes`**（deny リストなし）とする。

## ログのテナント識別子

- HTTP ログ（`RequestLoggingMiddleware`）は解決済み **`TenantId={tenantId}`**（`tenants.tenant_id` UUID）を出力する。テナント解決をスキップするパスでは値は null。
- 実行系・dedup 系の構造化ログも同様に内部 UUID を `TenantId` キーで載せる。

## Execution Security Snapshot（E4）

Start 成功時に `ExecutionSecuritySnapshot` を `executions.security_snapshot_json`（**`text`** — 認可用 BLOB）に保存する。分析・監査の検索・集計は **別テーブルへ投影**する想定（本列を `jsonb` 化したり SQL で部分参照しない）。詳細は [`execution-security-snapshot.md`](./execution-security-snapshot.md)。

| 操作 | Identity | Authorization |
| --- | --- | --- |
| Start | Live | Live（`executions.write`、project executor、実行リソース許可）。成功時 Snapshot 作成 |
| Resume / Cancel | Live | **Owner**: 許可キーは `evaluationMode`（既定 **Snapshot**）。実行リソース許可は Live / **Operator**: 常に Live の `executions.write` と Live の実行リソース許可 |
| Read | Live | Live（`executions.read` と、User / ServiceAccount の実行リソース許可） |

- **Owner** = `startedByPrincipalId`（Start 発行者）。Snapshot 上の `effectivePermissionKeys` で Owner 経路を評価できる（権限剥奪後も Resume / Cancel 可 — Principal が有効な場合）。定期実行の Start では Owner は run-as の ServiceAccount であり、スケジュール作成者ではない。
- **Operator** = Owner 以外。常に Live の `executions.write` を要求。人間が定期実行の Resume / Cancel をするときは Operator。
- 定期実行の run-as の ServiceAccount も、ユーザーと同じく定義の Project の所属で認可する。定期実行だけ所属を免除する経路は無い。発火の Start は run-as を呼び出し元にするため、run-as は定義の Project に executor 以上で所属している必要がある。有効なスケジュールの保存と手動実行の前に同じ条件を確かめ、満たさなければ 422（`field=runAsPrincipalId`）にする（[api-http.md](../api-http.md) §3.12）。
- スケジュールの一覧と取得は、定義の Project での reader 以上の所属と実行リソース許可で絞る。`tenant.admin` でも所属が無ければ見えない。
- 集合配送（`POST /v1/events`）は、呼び出し元が executor 以上で所属し実行リソース許可に入る実行の購読だけを照合する。Builtin `event.publish` は、発行した実行の開始者（`startedByPrincipalId`）で同じ判定をする。開始者が無効なら照合しない。範囲の外の購読は応答を変えずに除く。候補（`GET /v1/event-subscriptions`）は reader 以上の所属と実行リソース許可で絞る。
- Builtin `workflow.invoke` の子の開始は、親の実行の開始者（`startedByPrincipalId`）が有効で、子の定義の Project に executor 以上で所属し、実行リソース許可に入るときだけ通す。どれもいまの値を見る。開始者の permission key（`executions.write`）は、いまの値では見直さない。Worker のテナント文脈には Principal が無いので、文脈では判定しない。満たさなければ子を作らず、親のノードは失敗する。
- スナップショット未保存の execution（移行前データ）は Resume / Cancel で **Live** にフォールバック。
- Principal 無効化（`disabled_at` / `deleted_at` / `is_active=false`）は Identity で **403**（`PRINCIPAL_INACTIVE`）。

## Principal の実行リソース許可

User と ServiceAccount は、所属のあとに `principal_resource_grants` を評価する。対象は定義と実行の閲覧、`POST /v1/executions`、API キー（紐づく ServiceAccount）、定期実行の発火と手動実行、Resume、イベント送信、集合配送（`POST /v1/events` と Builtin `event.publish`）とその候補（`GET /v1/event-subscriptions`）、Cancel。publish、Project 設定、メンバー、Group には付けない。

| project の行 | definition の行 | 追加で許される対象 |
| --- | --- | --- |
| なし | なし | 所属の範囲すべて |
| あり | なし | 許可した project 内 |
| なし | あり | 許可した定義 |
| あり | あり | 両方を満たす定義だけ |

不一致は **403**（`RESOURCE_GRANT_DENIED`）。定義が当該テナントに無いとき、または Project 未所属のときは **404**。論理定義 ID を見る。版は見ない。一覧は外れた行を件数ごと落とす。

- System と、並列分岐で作られる子の Start はこの表を見ない。Builtin `workflow.invoke` の子の開始は、親の実行の開始者でこの表を見る。
- 許可は Snapshot に焼き込まない。Resume と Cancel の Owner も Live の名簿を見る。許可キーの Snapshot / Operator 判定はそのまま。
- 変更はテナント管理者 API だけ。一般の Runtime API では自分の許可を書き換えられない。他テナントの Principal・project・定義は **404**。
- 定義を論理削除しても許可行は残ってよい。Start は **404**。削除済み定義の実行でも Resume と Cancel は所属 project を解決してこの表を見る。
- 付与先の Principal が executor 以上で所属していない project と、その project に属する定義は **422**（`VALIDATION_ERROR`）で保存しない。実行は所属と許可の両方を要求するため、所属の外へ付けた許可は何も通さないからである。操作するテナント管理者自身の所属は問わない。
- 1 Principal あたり project 32 件、definition 128 件。超過は **422**（`VALIDATION_ERROR`）。この件数は既定で、テナント上限の上書きがあるテナントはその件数で数える（[actions/platform.md §4.3](../actions/platform.md#43-テナント上限ソフトリミット)）。重複 ID は 1 件に畳んでから数える。空の配列はその種別の行を消し、その種別の追加制限を無くす。

HTTP のパスと本文は [api-http.md](../api-http.md) §3.12 / §4.1.3。表は [database-schema.md](../../reference/database-schema.md)。

Permission key 一覧: [permission-keys.md](../../reference/permission-keys.md) · エラーコード: [error-codes.md](../../reference/error-codes.md)。
