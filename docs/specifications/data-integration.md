# データ連携契約

| 項目 | 値 |
| --- | --- |
| 種別 | Specification |
| Version | 1.24 |
| 更新日 | 2027-01-01 |
| Scope | Core-Engine / Service API / UI |
| 関連 | [concepts/durability.md](../concepts/durability.md), [api-http.md](api-http.md) |

---

## Normative 要約

- **MUST**: UI は状態を直接書き換えず、Command を API 経由で発行する。
- **MUST**: HTTP read-model（`GET /v1/executions` / graph）は、実行の状態を実行の記録（`executions`）から、グラフを投影（`execution_graph_snapshots`）から読む。グラフは実行の状態より遅れることがあり、追いついたかは `graphUpToDate` で返す。
- **MUST**: 実行の記録（`executions` の状態 / durable wait / Checkpoint）と `event_store` の更新は、該当ミューテーションの**同一トランザクション**内で整合させる。グラフスナップショットは表示用の投影で、このトランザクションに入れない（例外は §3.3）。
- **MUST**: Engine は純粋ロジックとし、I/O は Service API が担当する。
- **SHOULD**: Cancel / Publish 等は契約どおりの tx 分割と Serializable リトライを用いる。

責務の背景は [Concept: 永続化](../concepts/durability.md) を参照。

---

**Version 1.24（2027-01-01）**: **破壊的変更。** ノードの `attempt` を `occurrence` に改名した。値と意味は変わらない。旧名は併記しない。

**Version 1.23（2027-01-01）**: 投影の元を、保存済みの Checkpoint だけにした。古いグラフを書かない条件は保存の連番だけになり、追いつきは Worker が動かしている実行も対象にする。

**Version 1.22（2026-12-31）**: Checkpoint をステップごとに保存するようにした。応答から `restartLost` を外した。

**Version 1.21（2026-12-31）**: 期限を過ぎた冪等キーの記録を、定期的に消すようにした。

**Version 1.20（2026-12-31）**: 期限を過ぎた冪等キーの扱いと、実行の中の Action（`workflow.invoke` と `event.publish`）の重複の抑止を書いた。

**Version 1.19（2026-12-23）**: 実行の Read Model を、実行の状態（実行の記録）とグラフ（投影）に分けて書いた。`executions.status` の値を「投影の値」ではなく「内部の値」と呼ぶ。

**Version 1.18（2026-12-22）**: `execution_cursors` を削除した。

**Version 1.17（2026-12-21）**: 待機・再開・合流の記録とグラフの投影を、別のトランザクションにした。グラフを一緒に書く例外を書いた。`execution_waits` は Checkpoint から作り、`execution_cursors` は書かない。

**Version 1.16（2026-12-20）**: 終端を投影キューが書かないようにした。終端の実行のグラフも、保存した Checkpoint から作り、書いた後に Checkpoint を消す。追いつきの対象に、終端の実行を含めた。

**Version 1.15（2026-12-20）**: 投影の元、古いグラフを書かない条件、投影の失敗と追いつきを書いた。SSE（§5.1）は、終端でもグラフが追いつくまで閉じない。終端になったことと追いついたことも知らせる。実行の Read Model に `waiting` と `graphUpToDate` を書いた。

**Version 1.14（2026-12-16）**: `cancelRequested` は一度 `true` になったら戻らないことと、キャンセルの要求と完了が行き違うと `COMPLETED` かつ `cancelRequested: true` になることを書いた。要求を受けた後の投影の更新が `false` に戻す不具合を直した。

**Version 1.13（2026-12-16）**: ノード完了ごとの投影のデバウンスは実装済みなので、未実装としていた §3.3 の記述を直した。挙動は変わらない。

**Version 1.12（2026-12-11）**: SSE（§5.1）の接続を、Service API が停止するときにも閉じる。

**Version 1.11（2026-11-14）**: 一覧 Query 契約に、実行の `waiting` / `needsAttention` / `startedFrom` / `startedTo` と件数の読み取り、定義の `updatedAt` の並び順と `lastExecution` を足した（[api-http.md](api-http.md) §2.2・§3.2）。

**Version 1.10（2026-11-13）**: §2.1 を実際の応答（`ExecutionResponse` と `ExecutionViewDto`）に合わせた。呼び出し元の無かった Execution Read Model の形（`executionId` / `canceledAt` など）を外した。実行ステータスは HTTP の契約の値（`ACTIVE` など）で返る（[api-http.md](api-http.md) §3.2.1）。

**Version 1.9（2026-10-07）**: `GET /v1/executions` の一覧と件数は、`execution_branches.execution_id` に無いルートのみ。

**Version 1.8（2026-09-17）**: 投影の graph JSON 未変化 skip。durable Wait が無い Running では `execution_cursors` を書かない。終端の GET graph 鮮度は変えない。

**Version 1.7（2026-09-03）**: 定義検証 `POST /v1/definitions/validate` の 422 details は create / publish と同形。catalog は増やさない。

**Version 1.6（2026-09-01）**: `COMMAND_REJECTED` と `X-Correlation-Id` を現行契約から外す。冪等は `StatusCode` / `ResponseBody`。SSE は現行。未実装 Push は Future へ。

**Version 1.5（2026-05-26）**: ExecutionSpace 命名統一（7a〜7d）。HTTP `/v1/executions`、永続 `executions` / `execution_events`、`StartExecutionRequest.input` / `IExecutionEngine.Start(..., input)` に同期。

**Version 1.4（2026-05-20）**: immutable 定義版と実行の `definition_version_id` 固定、publish の truth 先行順序を追記。詳細は [api-http.md](api-http.md) §1.1。

**Version 1.3（2026-05-05）**: 定義 publish `PUT /v1/definitions/{id}`（版 append）と、`DefinitionResponse` の `updatedAt` / `latestVersion` を追記。

**Version 1.2（2026-04-28）**: Definition 向け nodes スキーマ取得 API（`GET /v1/definitions/schema/nodes`）と、Definition 登録時の 422 details 契約を追記。

---

## 0. 全体像（責務の境界）

### Core-Engine（Domain Kernel・ライブラリ）

- 事実駆動の状態遷移（[fsm.md](execution/fsm.md)）。Command・Fact・監査イベントの区別は [events-and-commands.md](execution/events-and-commands.md)
- **純粋ロジック**（I/O は API 層が担当）

### Service API（C# / Integration Boundary）

- HTTP API 契約（[api-http.md](api-http.md)）
- 永続化（EF Core）・Read API（`/v1/executions`、`/v1/definitions`）
- **UI Push（SSE）**: `GET /v1/executions/{id}/stream` を実装済み（`Content-Type: text/event-stream`）。グラフか、終端・追いつきの状態が変わったときだけ `GraphJson` を読み、`GraphUpdated` を `data:` 行で 1 件送出する（詳細は §5）。**WebSocket は未実装**。

### UI（Presentation）

- Command 発行（実行開始・キャンセル・イベント）
- Read Model 表示（一覧・詳細・ExecutionGraph）

---

## 1. 連携の基本原則

1. UI は「状態を直接書き換えない」
   - UIは **Command** を送るだけ

2. UI が読むのは **Read Model**（実行の状態は実行の記録、グラフは投影）
   - UI は Event を直接読む必要はない（監査画面は例外）

3. Core は “ライブラリ” として Service API に組み込む（現状）
   - 将来マイクロサービス化しても契約（Command / Read / Push）は同一

4. 更新は「Command → 成功レスポンス（`201` / `204` 等）→ Read Model 更新（サーバ側）→ **任意**で SSE 通知」
   - UI は成功レスポンスのあと **GET で Read Model を取得**するか、**SSE を購読**して変化を受けたうえで GET で揃える

---

## 2. データモデル（UIが依存してよい形）

### 2.0 定義版（KnowledgeSpace）

- **truth:** `definition_versions`（`UNIQUE(definition_id, version)`）。publish / 初回作成は **INSERT のみ**。
- **投影:** `definitions.latest_version`（非権威）。
- **実行固定:** `executions.definition_version_id` — Start 時に解決した版を永続化。Engine には当該版の `compiled_json` を供給する。
- **display_id:** UI・運用向け短識別子（namespace 相当の安定識別は `definitionId` + version）。

### 2.1 Execution Read Model（UI向け正規形）

UI が依存してよいレスポンス形を固定する。実行は `GET /v1/executions` / `GET /v1/executions/{id}` の `ExecutionResponse` で読む。

```json
{
  "displayId": "ex-1",
  "resourceId": "uuid",
  "graphId": "def-1",
  "status": "ACTIVE|COMPLETED|FAILED|CANCELED|UNKNOWN",
  "startedAt": "2026-02-28T00:00:00Z",
  "updatedAt": "2026-02-28T00:00:00Z|null",
  "cancelRequested": false,
  "waiting": false,
  "graphUpToDate": true
}
```

- **`status`**: 実行ステータスの契約の値。内部の値（`Running` / `Cancelled` など）は返さない（[api-http.md](api-http.md) §3.2.1）。
- キャンセルの要求を受けたかどうかは `status` ではなく `cancelRequested` で表す。要求を受けたときか、`CANCELED` で終わったときに `true` になり、その後は戻らない。
- 要求と完了・失敗が行き違うと、`COMPLETED` や `FAILED` で `cancelRequested` が `true` の実行になる。実行の結果は `status` で判断する。

ノードは `GET /v1/executions/{id}/state` の `ExecutionViewDto.nodes`、または `GET /v1/executions/{id}/graph` で読む。`ExecutionViewDto` の主な形は次のとおり。

```json
{
  "displayId": "ex-1",
  "status": "ACTIVE|COMPLETED|FAILED|CANCELED|UNKNOWN",
  "nodes": [
    {
      "nodeId": "task-1",
      "nodeName": "ApproveTask",
      "nodeType": "Task|Wait|Fork|Join|...",
      "status": "IDLE|READY|RUNNING|WAITING|SUCCEEDED|FAILED|CANCELED",
      "occurrence": 1,
      "workerId": "w1|null",
      "waitKey": "approval-1|null",
      "allowedEvents": ["approve","reject"]|"null",
      "canceledByExecution": true
    }
  ]
}
```

- **`nodes[*].nodeName`**: 定義上の状態名（StateName と同値）。実行グラフ JSON の `nodeName` を投影する。
- **`nodes[*].nodeType`**: ノード種別（`Task` / `Wait` / `Join` 等）。**`nodeName` とは別**であり、状態名を種別として返してはならない。
- 現行 HTTP の実行ノード識別子は `nodeId`（短名 UUID。定義 YAML の `name` / Graph Def の `nodeName` とは別）。

#### UI側の最低保証

- UIは上記のフィールドのみを前提に描画できる
- ノードやグラフのレイアウト情報（座標など）は **別のGraph定義**として扱う（後述）

---

## 3. Service API（HTTP）: Command 送信と Read 取得

### 3.1 Command API（Write）

- **現行の HTTP ステータス**: `POST /v1/executions` は成功時 **`201 Created`**（ボディに `displayId` / `resourceId` 等）。`POST /v1/definitions` は成功時 **`201 Created`**（`DefinitionResponse`）。`PUT /v1/definitions/{id}` は成功時 **`200 OK`**（`DefinitionResponse`）。`POST /v1/executions/{id}/cancel`・`POST /v1/executions/{id}/events`・`POST /v1/executions/{id}/nodes/{nodeId}/resume` は成功時 **`204 No Content`**。
- **任意ヘッダ**:
  - **`X-Tenant-Id`**: テナントスコープ（`tenant_key`）。Runtime API では Principal と組み合わせて必須。
- **推奨ヘッダ**:
  - `X-Idempotency-Key`（冪等・`event_delivery_dedup` の `client_event_id` 導出。省略時は dedup 保証の対象外）

#### 例: Cancel

`POST /v1/executions/{id}/cancel`（現行）

- 成功時: **`204 No Content`**（レスポンス本文なし）。冪等再送時も同様に **204** で整合（重複適用は抑止される）。

#### Idempotency-Key の保持期間

- Service API は `X-Idempotency-Key` 単位でコマンドを **`command_dedup` テーブルに保存**し、同一キー＋同一エンドポイントの再送時には**重複適用を抑止**する。成功時は初回と同じ HTTP ステータスと、保存した `StatusCode` / `ResponseBody` を返す。
- `command_dedup.expires_at` の **デフォルト値は `created_at + 24h`** とし、この期間を過ぎたキーは、もう一度使える（古い記録は、同じキーを使い直したときに置き換える）。
- 期限を過ぎた記録は、定期的に消す。消すのは期限切れの記録だけで、1 回のトランザクションで 1000 件まで。上限まで消したときは続けて次を消し、残りが無くなれば 5 分後にもう一度確かめる。削除は Scheduler（プロセスを分けない構成では Service API）が行い、複数のプロセスで同時に動いてもよい。期限切れの記録は消える前でも無効なので、削除が遅れても重複の判定は変わらない。
- 実行の中の Action（`workflow.invoke` の子の開始と `event.publish` の配送）も、Action の冪等キーで同じ表に記録し、24 時間は重複を抑止する（[execution-guarantees.md §4](actions/execution-guarantees.md#4-標準の-action-の重複)）。
- **旧 `idempotency_keys` は使用しない（廃止）。冪等は `command_dedup` に一本化している。**

### 3.2 Read API（Query）

- 一覧・詳細はいずれも **`X-Tenant-Id`** でスコープする。他テナントのリソースは返さない（404 相当）。

`GET /v1/executions/{id}`（現行）

- UIは最終状態確認にこれを使う
- コマンド直後の UI 更新は、この GET を**短い間隔でポーリング**してもよいし、**§5 の SSE** を併用してから GET で揃えてもよい

#### 一覧 Query 契約（現行）

- `GET /v1/definitions`
  - `limit` / `offset`（ページング）
  - `name`（部分一致）
  - `sortBy`（`createdAt` / `name` / `updatedAt`）。許可値以外は 422
  - `sortOrder`（`asc` / `desc`。既定 `desc`）。許可値以外は 422
  - 各要素に `lastExecution`（最後の実行。無ければ `null`）
- `GET /v1/executions`
  - 対象は `execution_branches.execution_id` に無いルートのみ（`items` と `totalCount`）
  - `limit` / `offset`（ページング）
  - `status`（契約の値。[api-http.md](api-http.md) §3.2.1）
  - `name`（`display_id` 部分一致。Guid 形式時は `execution_id` 完全一致も許容）
  - `definitionId`（displayId または UUID）
  - `waiting` / `needsAttention`（待機中・要対応。[api-http.md](api-http.md) §3.2.2）
  - `startedFrom` / `startedTo`（開始日時の期間。ISO 8601 で `Z` かオフセットが必須）
  - `sortBy`（`updatedAt` / `displayId` / `startedAt`）。許可値以外は 422
  - `sortOrder`（`asc` / `desc`。既定 `desc`）。許可値以外は 422
  - 各要素に `waiting`
- `GET /v1/executions/counts`
  - 状態ごと・待機中・要対応の件数。絞り込みは `definitionId` / `projectId` / `name` / `startedFrom` / `startedTo`（[api-http.md](api-http.md) §3.2.3）

実装上、UI は `limit` / `offset` / `sortBy` / `sortOrder` を URL 同期し、サーバ側で全件対象ソートした結果を受け取る。

#### Definition スキーマ取得（現行）

- **`GET /v1/definitions/schema/nodes`**
- 返却: `schemaVersion`, `nodesVersion`, `schema`
- 用途: UI の補完/Lint の入力源泉（`nodes` 仕様変更時の UI ハードコード追従を抑制）

---

## 3.3 投影・event_store・再送べき等

本節が投影更新、`event_store` に載せる種別、HTTP 再送のべき等の現行契約である。ノード完了による投影の更新は、投影キューが同じ実行の分をデバウンスしてまとめる（既定 50 ms。設定は `ExecutionProjectionQueue:ProjectionFlushDebounceMs`）。`batchId` 再送は未実装（[sse-and-projection-extensions.md](../future/sse-and-projection-extensions.md)）。

### 投影更新（コマンド同期経路）

- Worker は、Engine が 1 ステップ進むたびに、実行の状態・待機・Checkpoint をまとめて保存してから次の Action を呼ぶ。`event_store` 追記は、下表の種別に限り、同じトランザクションに載せる。グラフ（`execution_graph_snapshots`）は、コミットの後に投影が書く。graph JSON が未変化なら書かない。
- **グラフを同じトランザクションで書く例外**: 開始を受け付けたときの空のグラフと、Engine の終端を通らない終端（開始前のキャンセル、続けられない実行）だけ。
- 途中失敗時はバッチ全体をロールバックし、再送時のべき等は本節の再送べき等に従う。
- **Read Model の正本**: `executions` + `execution_graph_snapshots`。UI・SSE の正本は Read API / 投影済み JSON（§5.1）。終端後の GET graph は完了ノードを含む（HTTP 受理直後の空グラフは Worker 投影までの現行ギャップ）。
- **`execution_waits`**: durable wait は初版 EventWait のみ。実行の記録であり、Checkpoint の待機から作る。グラフからは作らない。実行の状態・Checkpoint と同じトランザクションで書き、終端で消す。
- 投影キューは HTTP 外のバックグラウンド処理のため、投影更新前に `executions.tenant_id` でテナント境界を設定してから repository を呼ぶ。実行が無ければ書かない。
- **投影の元**: 保存済みの Checkpoint だけからグラフを作る。Engine のメモリからは作らない。Worker が動かしている実行でも同じ。グラフだけを書き、実行の状態・待機・Checkpoint・所有は変えない。終端の実行で、持ち主の Worker がいなければ、最後のグラフを書いた後に、同じトランザクションで Checkpoint を消す。ステップの保存・待機の保存・終端の記録の後は、投影をキューに積む。
- **終端**: 投影キューは終端を書かない。所有を持つ Worker が実行の状態・待機の削除・終端の Checkpoint・親への通知を 1 つのトランザクションで記録する（[durability.md](../concepts/durability.md)）。終端になった直後は、グラフが実行の状態より遅れることがある（`graphUpToDate` が `false`）。
- **古いグラフを書かない条件**: 同じかより新しい保存が反映済み（`projected_seq`）なら書かない。所有の世代は見ない（保存の連番は、所有が替わっても増えるだけのため）。終端の実行では、読んだ Checkpoint が残っていなければ書かない（Checkpoint を消して失敗の理由を付けたグラフを上書きしないため）。
- **投影の失敗と追いつき**: 投影に失敗したら、その場では再試行せずログに残す（`70404`）。30 秒ごとの追いつきが、保存の連番（`checkpoint_seq`）が反映済みの連番より進んでいて、Checkpoint の更新（lease の延長は数えない）から 10 秒以上たった実行を、Worker が動かしているものも含めて、古い順に 100 件までキューに積む（ログ `70411`）。持ち主のいない終端の実行は、グラフが追いついていても、残った Checkpoint を消すために積む。失敗した実行は、次の試行を 30 秒から倍々に、最長 10 分まで遅らせる。追いつきは Service API と Worker の両方のプロセスで動く。

SSE（`GET /v1/executions/{id}/stream`）のサーバ挙動（約 2 秒間隔の確かめと、閉じる条件）は §5.1。

### event_store 対応表（現行）

| event_store `type` | 発火契機（HTTP） | payload（概要） |
| ------------------ | ---------------- | --------------- |
| `WorkflowStarted` | `POST /v1/executions` 成功 | `definitionId`, `tenantId` |
| `WorkflowCancelled` | `POST /v1/executions/{id}/cancel` 成功 | `tenantId` |
| `EventPublished` | `POST /v1/executions/{id}/events` 成功 | `tenantId`, `name` |

ノード完了（Engine 内部）は当面 `event_store` に載せない。

### 再送べき等（現行）

- HTTP コマンドの再送は `command_dedup`（`X-Idempotency-Key` + endpoint）で初回レスポンスを再現する（`StatusCode` / `ResponseBody`）。
- `POST /v1/executions/{id}/cancel` と `POST /v1/executions/{id}/events` では、さらに **`event_delivery_dedup`** テーブルで `(tenant_id, execution_id, client_event_id)` を一意とし、先行 `RECEIVED` → 成功時 `APPLIED`（失敗時 `FAILED`）で配送冪等の正本を DB に持つ。
- `client_event_id` は `X-Idempotency-Key` から解決する（RFC 4122 UUID 形式のキーはその値をそのまま用いる。それ以外は実装既定の決定論的導出）。
- Engine は同一 `client_eventId` の再適用で `AlreadyApplied` を返し得る。API はそれに応じて投影更新は行いつつ `event_store` は **insert-skip** で DB と収束させる。
- `event_delivery_dedup` への `RECEIVED` 先行 INSERT は一時障害時に段階的バックオフで再試行する。
- **API プロセス再起動などで Engine に当該実行が存在しない**とき、コマンド適用は行わず **HTTP 422** とする。投影を壊す更新を防ぐ。

---

## 4. Graph 定義（UI描画に必要な静的データ）

Read Model は「状態」だけなので、UIは別途「構造」を知る必要がある。

### 4.1 Graph Definition（推奨API）

**現行**: `GET /v1/graphs/{graphId}`（`graphId` は定義の **display_id**。`X-Tenant-Id` でスコープ）。UI からはプロキシ経由で `GET /graphs/{graphId}` として呼ぶ構成でもよい（`specifications/api-http.md` に準拠）。

```json
{
  "graphId": "hello",
  "nodes": [
    { "nodeName": "start", "nodeType": "Start", "label": "Start" },
    { "nodeName": "task-1", "nodeType": "Task", "label": "Task A" }
  ],
  "edges": [{ "from": "start", "to": "task-1" }]
}
```

- **Graph Definition** の `edges[*].from` / `to` は **定義キャンバス上の `nodeName`**（状態名と一致しやすい）を指す。一方 **`GET /v1/executions/{id}/graph`** の実行グラフでは **`from` / `to` が実行ノード ID**（`nodes[*].nodeId`）を指す（`docs/specifications/execution/execution-graph.md`）。
- **現行の `GraphDefinitionResponse` には UI 専用のレイアウト塊は含めない**（クライアント側レジストリ等で補う）。上記 `json` の `ui` は参考用の擬似例であり、API 本文には載らない。

#### 重要

- Execution Read Model（状態）と Graph Definition（構造）は分離する
- UIは **構造×状態** を合成して描画する

---

## 5. Realtime Push（SSE）

SSE でサーバから UI へ「再取得のきっかけ」を送ると、ポーリングだけより変化が追いやすい。**WebSocket は現行未実装**。SSE は Principal 必須（未認証は 401）。

### 5.1 SSE エンドポイント

- **`GET /v1/executions/{id}/stream`**（`{id}` は **display_id または resource_id（UUID）**。`X-Tenant-Id` は他 Read API と同様。UI からは `EventSource` 等でプロキシ URL に接続し、テナントは [ui-auth-tenant-config.md](../guides/ui-auth-tenant-config.md) に従う）
- 応答ヘッダ: `Content-Type: text/event-stream`、`Cache-Control: no-cache, no-transform` 等
- **サーバ側挙動**: 約 **2 秒**間隔で、グラフの更新時刻、実行の状態、グラフが実行の記録に追いついているかを読む。前回送ったときと同じなら `GraphJson` は読まず、`data:` も書かない。次のどれかのときに `GraphJson` を 1 回読み、**1 行の `data:`**（`GraphUpdated`）を書く。
  - グラフの内容が変わった
  - 実行が終端（HTTP の `COMPLETED` / `CANCELED` / `FAILED`）になった。グラフの内容が同じでも書く
  - 終端の実行のグラフが追いついた（最後のグラフを書いて Checkpoint の行が消えた。並列分岐の子孫のグラフも同じ）。グラフの内容が同じでも書く
- **接続を閉じるとき**: 実行が終端で、グラフが追いつき、最後の `GraphUpdated` を書いた後に閉じる。追いつかなくても、その接続で終端を見てから **2 分**で閉じる。Service API が停止するときと、実行が無くなったときも閉じる。ノードが完了しているだけでは閉じない。
- **接続が閉じたとき**: 閉じただけでは終端と判断しない。つなぎ直すか、`GET /v1/executions/{id}` の `status` と `graphUpToDate`（[api-http.md](api-http.md) §3.3）で確かめる。終端で `graphUpToDate` が `true` なら、購読も読み直しもやめてよい。

#### 5.1.1 `data:` 行の JSON 形（`GraphUpdated`）

Service API は Execution Read Model 全体ではなく、グラフスナップショット由来の `patch.nodes` を送る。

```json
{
  "type": "GraphUpdated",
  "executionId": "<execution display_id>",
  "patch": {
    "nodes": {}
  }
}
```

- `executionId`: 実行の **display_id**
- `patch.nodes`: 実行ノード ID をキーとするマップ。`nodeName` / `status` 等を含み得る（[api-http.md](api-http.md)）

本イベントを受けたら **`GET /v1/executions/{id}`** で Read Model を再取得する。SSE は通知であり、正本は Read API である。

`GraphUpdated` 以外の Push 種別は未実装（[sse-and-projection-extensions.md](../future/sse-and-projection-extensions.md)）。

---

## 6. UI の更新戦略（推奨）

### 6.1 GET 再取得（SSE を使わない場合）

- Command 送信（`201` / `204`）
- UI は短い間隔で `GET /v1/executions/{id}` をポーリング（例: 0.5s→1s→2s などバックオフ）
- 状態が終端でかつ `graphUpToDate` が `true` になるか、一定時間で停止

### 6.2 SSE 併用（現行で利用可能）

- Command 送信（`201` / `204`）
- **`GET /v1/executions/{id}/stream`** を `EventSource` 等で購読し、`GraphUpdated` を受信したタイミングで実行とグラフの GET を再取得する。受信したパッチは描画へマージしない
- 即時に UI が追従しやすい（§5.1 の約 2 秒間隔に合わせ、過剰な GET を抑えられる）

---

## 7. エラーとUI表現（最小ルール）

- 409 Conflict: 状態競合（例: 論理削除済み定義の復元失敗は `STATE_CONFLICT`。cancel 後 resume など）
- 422: 入力不正、および Engine に実行が無くコマンドを適用できない場合
- 404: execution/node 不在

UI は 409 を「操作できない理由」として表示できる。応答形は [error-codes.md](../reference/error-codes.md)。実装に無い `error.code` は使わない。

Definition 登録（`POST /v1/definitions`）、更新（`PUT /v1/definitions/{id}`）、検証（`POST /v1/definitions/validate`）の 422 では、`error.details` に `field` / `message` を含む構造化診断を返し、UI は `name` と `yaml` の表示位置を分離できる。検証は catalog を増やさない。  
同様に、実行開始時の `input`（JSON）・イベント名入力などの入力不正も 422 details で返せる前提とし、UI はフィールド優先で表示する。

```json
{
  "error": {
    "code": "VALIDATION_ERROR",
    "message": "Definition validation failed.",
    "details": [
      { "field": "yaml", "message": "Level 1 validation failed: ..." }
    ]
  }
}
```

---

## 8. シーケンス

### 8.1 GET 再取得

```text
UI -> Service API: POST /v1/executions/{id}/cancel
Service API -> UI: 204 No Content
UI -> Service API: GET /v1/executions/{id}
Service API -> UI: status 等
```

### 8.2 SSE 併用

```text
UI -> Service API: POST /v1/executions/{id}/cancel
Service API -> UI: 204 No Content
UI -> Service API: GET /v1/executions/{id}/stream (SSE、並行で開く)
Service API -> UI: data: {"type":"GraphUpdated", ...}
UI -> Service API: GET /v1/executions/{id}
Service API -> UI: Read Model（確定状態）
```

---

## 9. バージョニング（互換性）

- Read Model は後方互換を守る（フィールド追加は可、削除/意味変更は不可）
- Push payload も同様
- 破壊的変更が必要なら `v2` エンドポイントを追加する
