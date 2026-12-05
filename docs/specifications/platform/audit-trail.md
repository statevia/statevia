# 監査の正本

| 項目 | 値 |
| --- | --- |
| 種別 | Specification |
| Version | 1.1 |
| 更新日 | 2026-12-04 |
| 関連 | [events-and-commands.md](../execution/events-and-commands.md), [logging-operations.md](logging-operations.md), [io-log-masking.md](io-log-masking.md), [database-schema.md](../../reference/database-schema.md), [glossary.md](../../reference/glossary.md), [audit-hash-chain.md](../../future/audit-hash-chain.md) |

---

## Normative 要約

- **必須**: 監査の正本は 2 つ。実行の監査は監査イベント（`event_store`）、管理操作の監査は監査記録（`audit_records`）に残す。
- **必須**: どちらも業務の変更と同じトランザクションで書く。監査の書き込みが失敗したら、業務の変更も残さない。
- **必須**: 監査イベントと監査記録には、起こした者（Actor）と、HTTP の要求で起きたときは相関 ID を残す。
- **必須**: 監査記録はテナントごとに分け、別テナントからは読ませない。行の UPDATE・DELETE・TRUNCATE は DB が拒否する。
- **禁止**: パスワード、API キー、メールアドレス、秘密を含みうる設定値を、監査記録の payload に値のまま入れてはならない。
- **禁止**: 読み取りの操作は監査しない。

---

**Version 1.1（2026-12-04）**: 監査記録を読む API と画面を足した（§4.4）。

**Version 1.0（2026-12-04）**: 初版。監査の正本を実行と管理操作の 2 つに分け、管理操作の監査記録を足した。

## 1. 範囲

本書は、誰が・いつ・何を・どの経路でしたかを後から確かめるための記録（監査の正本）を定める。

| 対象 | 正本 | 本書の節 |
| --- | --- | --- |
| Execution への操作（Start・Cancel・待機イベントの配送・Worker の処理） | `event_store` の監査イベント | §3 |
| 管理操作（ユーザー・グループ・API キー・Project・定義・定期実行・テナントの設定など） | `audit_records` の監査記録 | §4 |

次は本書の範囲外で、実装に無い。

- 監査イベントを監査記録と同じ一覧で読むこと（監査イベントは実行の詳細で見る）
- 監査イベントと監査記録から非同期に作る検索用のデータ・hash chain・外部への転送（構想は [audit-hash-chain.md](../../future/audit-hash-chain.md)）
- 監査記録の保持期間と削除の手順。決まるまで監査記録は消さない

構造化ログ（[logging-operations.md](logging-operations.md)）は障害の調査に使うもので、監査の正本ではない。

## 2. 共通の決まり

### 2.1 書き込みの方式

- 監査イベントと監査記録は、業務の変更と同じトランザクションで書く（**必須**）。後から非同期に書かない。
- 監査の書き込みが失敗したときは、業務の変更ごとロールバックし、操作はエラーになる（**必須**）。監査の無い変更は残らない。
- 検証で弾いた操作と、変更の無い操作（存在しない設定の削除、削除済みの定義の削除）は記録しない。

「状態は Event からの投影で、Write は Event のみ」という考え方は、実行に限る。管理操作は状態のテーブルを直接更新し、その変更を監査記録で残す。

### 2.2 Actor

Actor は、記録を起こした者である。Principal と同じではない。値は `actor_kind` と `actor_id` の組で残す。

| `actor_kind` | `actor_id` | 使う場面 |
| --- | --- | --- |
| `user` | Principal ID | ユーザーが呼んだ HTTP の操作 |
| `service_account` | Principal ID | サービスアカウント（API キー）が呼んだ HTTP の操作 |
| `scheduler` | スケジュール ID | 定期実行による Execution の開始 |
| `system` | 空 | 人がその時に操作していない処理（Worker の回復、Fork の子の開始、Builtin `event.publish` など） |
| `external` | — | 予約。いまは書かない |

### 2.3 相関 ID

相関 ID は、1 つの外部要求から起きた記録をまとめる ID である。

- HTTP の要求で起きた記録には、その要求の TraceId を残す。TraceId は `traceparent`、`X-Trace-Id`、`X-Request-Id` の順に要求から取り、どれも無ければサーバーが採番する。
- HTTP の外で起きた記録（定期実行の発火、Worker の回復など）は空にする。
- 値は呼び出し元が決められるので、記録をまとめる目印に使い、本人の確認には使わない。
- 冪等キー（`X-Idempotency-Key`）とは別のものである。

## 3. 実行の監査（監査イベント）

監査イベントの種別と payload は [events-and-commands.md](../execution/events-and-commands.md) §4、列は [database-schema.md](../../reference/database-schema.md) を正とする。種別は `WorkflowStarted` / `WorkflowCancelled` / `EventPublished` の 3 つだけである。

経路ごとに残る Actor と相関 ID は次のとおり。

| 経路 | 監査イベントを書く場所 | Actor | 相関 ID |
| --- | --- | --- | --- |
| Start（`POST /v1/executions`） | Service API（受理時） | 呼び出し元 | TraceId |
| Cancel（`POST /v1/executions/{id}/cancel`） | Worker | 受理したときの呼び出し元 | 受理したときの TraceId |
| 待機イベントの送信（`POST /v1/executions/{id}/events`）・ノードの再開（`POST /v1/executions/{id}/nodes/{nodeId}/resume`） | Service API | 呼び出し元 | TraceId |
| 集合配送（`POST /v1/events`） | Worker | 受理したときの呼び出し元 | 受理したときの TraceId |
| Builtin `event.publish` | Worker | `system`。発行した Execution は `EventPublished` の payload の `publishingExecutionId` に残る | 空 |
| 定期実行の発火 | Scheduler | `scheduler` | 空 |
| 定期実行の手動実行（`POST /v1/schedules/{id}/run`）による開始 | Service API | `scheduler` | TraceId |
| Fork の子の開始・Worker の回復・遅延待機の解除・所有の回復 | Worker | `system` | 空 |

- Worker が書く経路では、受理したときの Actor と相関 ID を Worker の作業項目（`execution_work_items`）に持たせて引き継ぐ。
- 定期実行の手動実行を求めた人は、監査イベントではなく監査記録 `schedule.run_requested`（§4.3）に残る。
- 処理中の Start・再開に割り込んだ Cancel の後に、もう一度 Cancel を受けたときは、2 回目の Cancel を `system` で書く。受け付けた人は 1 回目の Cancel が残す。
- `causation_id` の列はあるが、いまは書かない。

## 4. 管理操作の監査（監査記録）

### 4.1 監査記録の項目

列の定義は [database-schema.md](../../reference/database-schema.md) の `audit_records` を正とする。

| 項目 | 内容 |
| --- | --- |
| テナント | 操作したテナント。必ず入る |
| 発生日時 | 操作を記録した日時（UTC） |
| Actor | §2.2 |
| 相関 ID | §2.3 |
| 操作名 | `対象.過去分詞` の形の閉じた一覧（§4.3）。保存した後に名前を変えない |
| 対象 | 対象の種類（`user`、`project` など）と対象の ID。テナントに 1 つしかない設定は ID が空 |
| Project ID | Project・定義・定期実行の操作で入る。テナント単位の操作は空 |
| payload | 変わった項目（§4.2）。無いときは空 |

### 4.2 payload

payload は camelCase の JSON で、次の形を使う。

| 形 | 使う場面 | 例 |
| --- | --- | --- |
| 前後の値 | 更新で変わった項目 | `{"changes": {"displayName": {"before": "A", "after": "B"}}}` |
| 項目の名前だけ | 値を残せない項目を変えたとき | `{"changedFields": ["password"]}` |
| 両方 | 値を残せる項目と残せない項目を一度に変えたとき | `{"changes": {...}, "changedFields": ["value"]}` |
| 置換の前後 | 一覧を置き換えたとき（グループのメンバーなど） | `{"members": {"before": [...], "after": [...]}}` |

値を残さない項目（**禁止**の対象）は次のとおり。変えたときは名前だけを `changedFields` に残す。

- パスワードの平文とハッシュ
- API キーの本体・prefix・ハッシュ
- メールアドレス（ユーザーのメールアドレス、SMTP のユーザーと既定の送信元）
- SMTP のパスワード
- Action の別名の値（シークレットも変数も）
- 定期実行の開始 input
- 定義 YAML の本体（版番号と版 ID は残す）

### 4.3 監査する操作

| 領域 | エンドポイント | 操作名 |
| --- | --- | --- |
| ユーザー | `POST /v1/admin/users`、`PATCH /v1/admin/users/{id}`、`PUT /v1/admin/users/{id}/password`、`PUT /v1/auth/me/password` | `user.created`、`user.updated`、`user.password_reset`、`user.password_changed` |
| グループ | `POST /v1/admin/groups`、`PUT /v1/admin/groups/{id}/members`、`PUT /v1/admin/groups/{id}/permissions` | `group.created`、`group.members_replaced`、`group.permissions_replaced` |
| API キー | `POST /v1/admin/api-keys`、`DELETE /v1/admin/api-keys/{id}` | `api_key.issued`、`api_key.revoked` |
| サービスアカウント | `POST /v1/admin/service-accounts`、`PATCH /v1/admin/service-accounts/{id}` | `service_account.created`、`service_account.updated` |
| 操作できる定義 | `PUT /v1/admin/users/{id}/resource-grants`、`PUT /v1/admin/service-accounts/{id}/resource-grants` | `resource_grants.replaced` |
| 通知の SMTP | `PUT` / `DELETE /v1/admin/notification-smtp` | `notification_smtp.replaced`、`notification_smtp.deleted` |
| Action の別名 | `POST /v1/admin/action-bindings`、`PUT` / `DELETE /v1/admin/action-bindings/{name}` | `action_binding.created`、`action_binding.updated`、`action_binding.deleted` |
| Project | `POST /v1/projects`、`PATCH /v1/projects/{id}`、`PUT` / `DELETE /v1/projects/{id}/members/{principalId}` | `project.created`、`project.updated`、`project.member_set`、`project.member_removed` |
| 定期実行 | `POST /v1/schedules`、`PATCH` / `DELETE /v1/schedules/{id}`、`POST /v1/schedules/{id}/run` | `schedule.created`、`schedule.updated`、`schedule.deleted`、`schedule.run_requested` |
| 定義 | `POST /v1/definitions`、`PUT /v1/definitions/{id}`、`DELETE /v1/definitions/{id}`、`POST /v1/definitions/{id}/restore` | `definition.created`、`definition.version_published`、`definition.deleted`、`definition.restored` |

- `schedule.run_requested` の Actor は手動実行を求めた人で、payload に枠結果の ID（`scheduleRunId`）を残す。開始した Execution の監査イベントの Actor は `scheduler` になる（§3）。
- 次の操作はいま監査しない: Module の再ロード（`POST /internal/modules/reload`）、ログインの成功と失敗、bootstrap CLI の操作、起動時のシステムスケジュールの補完。

### 4.4 監査記録の読み取り

- テナント管理者だけが、自テナントの監査記録を `GET /v1/admin/audit-records` と Studio の「監査記録」の画面で読める。契約は [api-http.md](../api-http.md) §4.1.3。
- 並びは `seq` の降順。操作名・Actor の ID・対象・Project・発生日時の期間・相関 ID で絞り込める。
- Actor と対象の名前は、記録の時点ではなく読んだ時点の名前を返す。名前の変更そのものは `user.updated` などの監査記録に残る。対象が消えたときは名前を返せないので、確実に追うときは ID で絞る。
- 同じ人でも、Actor の ID（Principal ID）と、対象が `user` のときの対象の ID（ユーザー ID）は別の値である。
- payload は保存した形のまま返す。読むときに値を足したり削ったりしない。
- 読み取りは監査しない（Normative 要約）。

## 5. エラー

| 場面 | 振る舞い |
| --- | --- |
| 監査イベント・監査記録の書き込みが失敗した | 業務の変更ごとロールバックし、操作はエラーになる。クライアントへの応答に DB の詳細は含めない |
| 監査記録の行を UPDATE・DELETE・TRUNCATE しようとした | DB のトリガーが拒否する |
