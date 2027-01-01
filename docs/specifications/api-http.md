# Service API 契約（HTTP）

| 項目 | 値 |
| --- | --- |
| 種別 | Specification |
| Version | 1.68 |
| 更新日 | 2027-01-01 |
| 関連 | [reference/api-openapi.md](../reference/api-openapi.md), [concepts/platform.md](../concepts/platform.md), [execution/wait-cancel.md](execution/wait-cancel.md) |

---

## Normative 要約

- **MUST**: Runtime API（`/v1/definitions` / `/v1/executions` / `/v1/projects` / `/v1/schedules` / `/v1/events` / `/v1/event-subscriptions` / `/v1/actions`）は Principal 必須（JWT または `X-Api-Key`）+ `X-Tenant-Id`。
- **MUST**: `POST /v1/events` は `executions.write` 必須。不足は **403**（`PERMISSION_DENIED`）。照合するのは、呼び出し元が定義の Project に executor 以上で所属し、実行リソース許可に入る実行の購読だけ。成功は **204**（一致 0 件でも、範囲の外の購読を除いても）。
- **MUST**: `GET /v1/event-subscriptions` は `executions.read` 必須。成功は **200**。候補は、呼び出し元が閲覧できる実行（reader 以上の所属と実行リソース許可）の購読の一意な topic / key（最大 500）。
- **MUST**: 定義版は immutable。`PUT /v1/definitions/{definitionId}` は新版 INSERT のみ（既存版の上書き禁止）。
- **MUST**: 実行は開始時の `definition_version_id` に固定する。
- **MUST**: 入力検証失敗は **422**、`error.code = VALIDATION_ERROR`（[data-integration.md](data-integration.md) §7）。
- **MUST**: 実行ステータスは契約の値 `ACTIVE` / `COMPLETED` / `FAILED` / `CANCELED` / `UNKNOWN` で返す。内部の値（`Running` / `Cancelled` など）は返さない。一覧の `status` フィルタは `ACTIVE` / `COMPLETED` / `FAILED` / `CANCELED` だけを受け、それ以外は 422（§3.2.1）。
- **MUST**: 定義名・イベント名・topic / 非空 key / resumeKey / 指定時の initialState は ASCII 識別子（先頭英字、以降英数字と `.` `_` `-`）。表示名（ユーザー / グループ / API キー / テナント）は ASCII ラベル（先頭末尾英数字。途中のみスペース可）。パスワードと実行 payload は文字種制限しない。既存の非 ASCII 識別子は GET では落ちず、次回 write で 422。
- **SHOULD**: ミューテーションに `X-Idempotency-Key` を付与する（印字可能 ASCII。制御文字は 422）。
- **SHOULD**: Start 時の `input` / state `output` を一覧・GET で既定返却しない（[io-log-masking.md](platform/io-log-masking.md)）。

運用叙述・SSE・Read-model の注意は本書 § 以降。エンドポイントの機械可読な正本は OpenAPI（[api-openapi.md](../reference/api-openapi.md)）。

---

Service API（C#、`dotnet/service/api/`）の HTTP 契約。実装に準拠。

**Version 1.68（2027-01-01）**: **破壊的変更。** ノードの `attempt` を `occurrence` に改名した（`GET /v1/executions/{executionId}/graph` と `GET /v1/executions/{executionId}/state`）。値と意味は変わらない。旧名は併記しない。改名の前に保存したグラフは変換しない。`/graph` は `attempt` のまま返し、`/state` の `occurrence` は実際の回数によらず 1 になる。

**Version 1.67（2027-01-01）**: `graphUpToDate` は、Worker が動かしている実行でも、保存済みの最後のステップまでグラフに出ていれば `true` を返す。これまでは常に `false` だった。終端の実行での意味は変えていない。

**Version 1.66（2026-12-31）**: 応答から `restartLost` を外した。続けられない実行は `status` が `FAILED` になり、失敗理由がノードに付く（[execution-graph.md](execution/execution-graph.md) §4.1）。

**Version 1.65（2026-12-30）**: 不具合の修正。default 以外のテナントが `POST /internal/modules/reload` を呼ぶと、全体で共有するリモートの取得元（OCI・S3・Git）の Module が、そのテナントの所有として記録・登録されることがあったのを直す。リモートを読むのは default テナントが呼んだときだけにする（§4.1.4）。

**Version 1.64（2026-12-30）**: `GET /v1/admin/modules` の `sha256` を、起動口の DLL の SHA-256 から、Module の全ファイルのパスと SHA-256 から計算した値に変えた。応答の形は変わらない。

**Version 1.63（2026-12-29）**: Builtin `workflow.invoke` の子の開始も、親の実行の開始者の実行リソース許可で判定する（§1.1）。HTTP の要求と応答の形は変わらない。

**Version 1.62（2026-12-27）**: 定義 YAML の `output` のパスが `$.vars` の下で 58 段を超えるときは **422** を返す。実行時に深くなりすぎた値は、実行グラフの `failure.code` が `execution.value.too_deep` のノードとして返す（[execution-graph.md §4.2](execution/execution-graph.md#42-値の深さの上限)）。

**Version 1.61（2026-12-27）**: 定義 YAML の `input` の深さが 50 段を超えるときは **422** を返す。これまでは、ドットの多いキーの定義を保存でき、その実行は記録を書けずに `FAILED` になるか、`ACTIVE` のまま残った（§2.1、§2.1.0、§2.1.1）。

**Version 1.60（2026-12-27）**: 定義の検証エラーは 100 件までを返し、省いたときは `error.details` の末尾に `code` が `Validation.TooManyErrors` の 1 件を足す。状態名・ノード名と `on` のキーが 256 文字を超える定義は **422** を返す。これまでは、小さな定義で応答が数百 MB になり、API のメモリを使い切れた（§2.1、§2.1.0、§2.1.1）。

**Version 1.59（2026-12-27）**: 定義 YAML の `input` の論理キーが 256 文字を超えるときは **422** を返す。これまでは、長いキーを含む小さな定義で API のメモリと時間を使い切れた（§2.1、§2.1.0、§2.1.1）。

**Version 1.58（2026-12-27）**: 定義 YAML のネストが 50 段を超えるときと、YAML のエイリアス（`*name`）を含むときは **422** を返す。これまでは、深いネストや自分自身を指すエイリアスで API のプロセスが落ちた（§2.1、§2.1.0、§2.1.1）。保存済みの版への影響は [definition.md](definition.md) の Version 1.5.22 を参照。

**Version 1.57（2026-12-23）**: `executions.status` の値を「投影の値」ではなく「内部の値」と呼ぶ。`executions` は実行の記録で、投影ではないため。契約は変えていない。

**Version 1.56（2026-12-21）**: 終端の実行の `graphUpToDate` と SSE の終了は、並列分岐の子孫もすべて終端になり、そのグラフも追いつくまで待つようにした。親の Cancel や合流の失敗では、子より先に親が終端になるため。

**Version 1.55（2026-12-20）**: 追加。`GET /v1/executions/{executionId}` に、グラフが実行の記録に追いついているかを表す `graphUpToDate` を返す（§3.3）。SSE（§3.7）は、終端でもグラフが追いつくまで閉じない。

**Version 1.54（2026-12-10）**: §3.9 イベント送信と §3.10 ノード再開の 204 を「受け付け」に変えた。永続化した待機と照合して Worker へ積み、Engine での適用は Worker が行う。終端済みの実行へのイベント送信は 422 から 204 に変わった。Engine 未ロードかつ checkpoint 無しの 422 は HTTP では返らない。

**Version 1.53（2026-12-08）**: `POST /v1/projects`、`POST /v1/definitions`、`POST /v1/definitions/{definitionId}/restore`、`POST /v1/schedules` は、テナント内の件数がテナント上限に達していると **422**（`TENANT_LIMIT_EXCEEDED`）を返す。上書きの無いテナントの上限は Project 200 件、定義 2000 件、定期実行 500 件。

**Version 1.52（2026-12-07）**: 実行リソース許可の置換の件数上限（project 32 件、definition 128 件）は既定で、テナント上限の上書きがあればそのテナントの件数で数える。要求・応答の形と **422** は変わらない。

**Version 1.51（2026-12-04）**: 追加。`GET /v1/admin/audit-records` で、テナント管理者が自テナントの監査記録を `seq` の降順にページング一覧する。Studio の `/admin/audit-records`（画面名は「監査記録」）で読む。読み取りは監査しない。

**Version 1.50（2026-11-30）**: 追加。`GET …/graph` と `GET …/state` の `Failed` のノードに、失敗理由 `failure`（公開コードと許可引数）を返す。例外本文は含めない。値が無いノードではキーを出さない。HTTP の `error.code` の一覧は変えない。契約は [execution/execution-graph.md](execution/execution-graph.md) §4.1。

**Version 1.49（2026-11-23）**: **破壊的な変更**。集合配送（`POST /v1/events`）が、Project の所属も実行リソース許可も見ずに、テナント内のすべての購読を照合していたのを直す。照合するのは、呼び出し元が定義の Project に executor 以上で所属し、実行リソース許可に入る実行の購読だけにする（実行へのイベント送信・再開と同じ Live の判定）。範囲の外の購読は黙って除き、204 のまま返す（範囲の外に購読があるかを応答から読めないようにする）。`executions.write` だけを持ち、Project に所属しない API キーでは待機を再開しなくなる。連携の API キー（サービスアカウント）を、待機する実行の定義の Project に executor 以上で所属させること。Builtin `event.publish` も、発行した実行の開始者の所属と実行リソース許可で同じように絞る（[definition.md](definition.md)）。`GET /v1/event-subscriptions` の候補も、呼び出し元が閲覧できる実行の購読だけにする。§3.11 と所属の節に書く。

**Version 1.48（2026-11-22）**: 不具合の修正。`POST …/events` が実行リソース許可を見ていなかったのを、再開・取消と同じく Live の名簿で判定する。Project の executor でも名簿の外の定義の実行へイベントを送ると、204 で待機を再開できていた。外れていれば **403**（`RESOURCE_GRANT_DENIED`）。§3.9 と所属の節に書く。

**Version 1.47（2026-11-22）**: 不具合の修正。`POST …/events` と `POST …/nodes/{nodeId}/resume` で、並列分岐の子の待機への振り替え先の解決を、指定した実行への認可より前に行っていたのを後にする。同じテナントで Project に所属しない呼び出し元が、子 2 つが同じイベント名で待つ実行へ送ると、404 ではなく 422（`Ambiguous Wait delivery …`）が返り、実行の存在・内部の ID・子の待機の件数が見えていた。§3.9・§3.10 に認可と振り替えの順を明記する。認可を通る呼び出し元への応答は変えない。

**Version 1.46（2026-11-22）**: **破壊的な変更**。`GET /v1/admin/modules` の応答から `entryAssemblyPath` を外し、ロード失敗の `message` を例外の本文から固定の文に変える。テナントにサーバーのファイル配置を見せないため。Studio は `/admin/modules`（画面名は「アクションモジュール」）でこの一覧を見せる。画面はテナント管理者だけが使い、`POST /internal/modules/reload` は呼ばない。§4.1.4 の `sourceLabel` の説明を実装に合わせる（filesystem 由来は未設定ではなく `filesystem`）。

**Version 1.45（2026-11-20）**: 文書の修正（契約は変えない）。§3.8 のキャンセルを実装と [execution/wait-cancel.md](execution/wait-cancel.md) に合わせる。204 は work item を積んだ受理で、Engine への適用ではない。`cancelRequested` は受理時、`CANCELED` は Worker の適用後に立つ。Engine に実行が無くても Cancel は 422 にならない。§3.9 の「キャンセルと同様」も直す。

**Version 1.44（2026-11-19）**: 不具合の修正。ヘッダやペイロードが読めない形の崩れた Bearer トークン（例: `Bearer abc.def.ghi`）で、契約の 401（`UNAUTHORIZED`）ではなく 500 を返していたのを 401 にそろえる。JWT の読み取り失敗を検証失敗として扱っていなかったのが原因。契約は変えず、§4.1.2 に明記する。

**Version 1.43（2026-11-15）**: 不具合の修正。`POST …/events` で当てはまる待機が無い・複数あるとき、`POST …/nodes/{nodeId}/resume` で許可外のイベントを送ったときに、契約の 422（`VALIDATION_ERROR`）ではなく 500（`INTERNAL_ERROR`）を返していたのを 422 にそろえる。Engine の例外を原因として包んだ検証エラーを、エラーの写像が内側の例外の型で判定していたのが原因。契約は変えない。

**Version 1.42（2026-11-14）**: **破壊的な変更を含む。** 一覧 API を広げる。`GET /v1/executions` に `waiting` / `needsAttention`（待機中・要対応の絞り込み）と `startedFrom` / `startedTo`（開始日時の期間）、`sortBy=startedAt` を足し、各要素と単体 GET に `waiting` を足す。件数の読み取り `GET /v1/executions/counts` を足す。`GET /v1/definitions` の各要素に `lastExecution`（最後の実行）を足し、`sortBy=updatedAt` を足す。破壊的な変更は 2 つ: (1) 実行・定義の一覧で許可していない `sortBy` / `sortOrder`（大文字小文字を区別する）を 422 にする（これまでは黙って既定の順で返した）、(2) `GET /v1/definitions` の `sortOrder` を省略したときの順を、契約どおり `desc` にする（これまでの実装は `asc`）。移行期間は置かない。`executions` に `(tenant_id, started_at)` と `(definition_id, started_at)` の索引を足す。

**Version 1.41（2026-11-13）**: **破壊的な変更。** 実行ステータスを契約の値にそろえる。`POST /v1/executions` の 201、`GET /v1/executions` / `GET /v1/executions/{executionId}`、`/state` の `status` と、`/events` の `ExecutionStatusChanged` の `to` は、`Running` → `ACTIVE`、`Cancelled` → `CANCELED` のように契約の値になる。`GET /v1/executions?status=` は契約の値だけを受け、投影の値・`UNKNOWN`・それ以外は 422 にする（これまでは任意の文字列を受けて 0 件を返した）。移行期間は置かない。`statevia.action.builtin.workflow.invoke` の output の `status` も同じ値になる。ノードの状態、DB の `executions.status`、保存済みのデータは変えない。冪等キーで再生する応答は、保存時の本文をそのまま返す。

**Version 1.40（2026-11-12）**: Studio の画面の説明を画面の語にそろえる（run-as の欄は「実行するサービスアカウント」、実行リソース許可の画面は「操作できる定義」、通知 SMTP の画面は「通知メールの設定」）。HTTP の契約は変えない。

**Version 1.39（2026-11-09）**: 定義と Execution のパス引数の名前を `{id}` から `{definitionId}` / `{executionId}` に変える。URL の形と成否は変えない。OpenAPI の引数名とパスのキーが変わる。

**Version 1.38（2026-11-08）**: 定期実行の発火準備検査に run-as の `executions.write` を足す。持たない run-as の有効なスケジュールは保存できず、手動実行も Start の前に 422（`field=runAsPrincipalId`、`reason=missingExecutionsWrite`）で止まる。既存のスケジュールのデータは変えない。Studio はこの失敗に ServiceAccount の画面へのリンクを添える。

**Version 1.37（2026-11-06）**: Studio は `/schedules` で定期実行の一覧・作成・部分更新・削除・手動実行を行う。画面はテナント管理者だけが使う。HTTP の権限と所属の判定、成否は変えない。

**Version 1.36（2026-10-29）**: 定期実行を Project の所属に揃える。一覧と取得は定義の Project の所属と実行リソース許可で絞る。有効なスケジュールの保存と手動実行の前に発火準備検査（定義が未削除、run-as の有効性・所属・許可）を行い、run-as の所属不足は 422。無効化と削除は run-as と定義の状態で止めない。Project のメンバー候補に資格のない ServiceAccount を入れ、`kind` の `apiKey` を `serviceAccount` に変える。

**Version 1.35（2026-10-29）**: Studio はユーザーと ServiceAccount の実行リソース許可を画面で置換する。project は全 Project から追加・解除し、定義の候補は操作する管理者が所属する Project の定義に限る。HTTP の成否は変えない。

**Version 1.34（2026-10-27）**: Studio は `/admin/service-accounts` で ServiceAccount の一覧・作成・部分更新を行う。削除と API キー発行は画面に無い。HTTP の成否は変えない。

**Version 1.33（2026-10-26）**: `GET /v1/auth/me` に `permissions`（グループから展開した semantic permission key）を足す。Studio の表示制御用で、認可の評価は変えない。

**Version 1.32（2026-10-25）**: Project はテナント内の Principal 所属だけ。作成は `projects.create`、PATCH は `project.admin`、メンバーは `project.admin` または `tenant.admin`。定義の `projectId` は必須。実行リソース許可は閲覧・開始・再開・取消に効く。許可の置換は付与先 Principal が executor 以上で所属していない project を 422 で拒む。既存実行の Cancel・Resume・イベント送信は、定義の Project に executor 以上の所属を Live で要求する。Project の DELETE は無い。

**Version 1.31（2026-10-18）**: Studio は `/admin/notification-smtp` で通知 SMTP を全体置換・削除する。パスワードは再表示しない。疎通確認は無い。HTTP の成否は変えない。

**Version 1.30（2026-10-15）**: `GET` / `POST /v1/admin/action-bindings` と `PUT` / `DELETE /v1/admin/action-bindings/{name}`。テナント管理者のみ。シークレットの値は応答に出さない。契約外は 422（`VALIDATION_ERROR`）。

**Version 1.29（2026-10-10）**: `GET` / `PUT` / `DELETE /v1/admin/notification-smtp`。テナント管理者のみ。GET はパスワードを返さず、未設定は 200。契約外の資格情報は 422（`VALIDATION_ERROR`）。

**Version 1.28（2026-10-07）**: `GET /v1/executions` の `items` と `totalCount` は、`execution_branches.execution_id` に無いルートのみ。子 ID の単体 GET は変えない。

**Version 1.27（2026-09-30）**: `GET /v1/event-subscriptions` を追加。`executions.read`。一意な topic / key を最大 500 件。displayId / nodeId は返さない。

**Version 1.26（2026-09-29）**: 定期実行 API はシステム点検行を返さない。指定 ID は不在と同じ 404。

**Version 1.25（2026-09-29）**: User / ServiceAccount の実行リソース許可（管理 GET/PUT）と、Start・定期実行での `RESOURCE_GRANT_DENIED` を追加。

**Version 1.24（2026-09-27）**: 定期実行 `/v1/schedules` と、資格のない ServiceAccount の `/v1/admin/service-accounts`。スケジュールは `executions.read` / `executions.write`。未認証は他の Runtime API と同じく Middleware で 401。Studio UI は無い。

**Version 1.23（2026-09-09）**: `POST …/nodes/{nodeId}/resume` は投影がすでに終端なら 204（hydrate しない）。非終端で Engine 未ロードかつ checkpoint なしは従来どおり 422。

**Version 1.22（2026-09-05）**: 識別子・表示名を ASCII allowlist で検証する。定義名 100、イベント / resumeKey 64、topic / 非空 key 256。`X-Idempotency-Key` は印字可能 ASCII。パスワードと payload は対象外。既存行の GET は落とさない。

**Version 1.21（2026-09-03）**: `POST /v1/definitions/validate` を追加。catalog へ保存しない dry-run。権限は `definitions.write`。成功は 200（`valid` / `name`）。冪等ヘッダは使わない。

**Version 1.20（2026-09-03）**: JWT 署名鍵の起動検証は Service API のみ。専用 Worker / Scheduler は対象外。

**Version 1.19（2026-09-03）**: ログイン失敗ロックを PostgreSQL 共有表へ移す。5 回 / 15 分窓 / 15 分ロック。期限切れは定期削除。未知のユーザーはカウントしない。

**Version 1.18（2026-09-02）**: `/v1/actions` を Middleware の Principal 必須に含める。実在ユーザーのログイン失敗はテナント＋ユーザー単位で 10 回 / 15 分窓、15 分ロック（プロセス内メモリ、保持 4096 件）。未知のユーザーはカウントしない。

**Version 1.17（2026-09-01）**: エンドポイント一覧に auth / admin / Module reload を追加。SSE は Principal 必須。`project_id` は NOT NULL。Production / Staging の JWT 既定鍵拒否を現行として書く。

**Version 1.16（2026-09-01）**: `POST /v1/events` を契約表に追加。`executions.write` 不足は 403。queued Start の載荷済み再処理は no-op。開始済み Resume の未分類上限は `restartLost`（`Failed` にしない）。

**Version 1.14（2026-08-19）**: 新規・更新パスワードは 8〜128 文字・空白なし（記号可。大文字小文字の混在は必須にしない）。ログイン時の現行パスワードには適用しない。

**Version 1.13（2026-08-19）**: パスワード更新を専用 PUT として追加（本人 `PUT /v1/auth/me/password`、管理者 `PUT /v1/admin/users/{userId}/password`）。`PATCH /v1/admin/users/{userId}` には載せない。忘れたフローと JWT 即時失効は対象外。

**Version 1.11（2026-08-09）**: Nodes YAML のキャンバスキーを `name` に、Graph Definition を `nodeName` に、実行グラフ／View の状態名を `nodeName` に揃える。実行 View の短名 UUID は `nodeId`（旧 `executionNodeId` は廃止）。定義 YAML の `name` と実行 `nodeId` は別物。

**Version 1.10（2026-07-29）**: Wait 複数イベント。`POST …/nodes/{nodeId}/resume` が正本（`resumeKey` = イベント名 → Engine `ResumeWaitNode`）。`POST …/events` は単一 Wait・単一イベント時のみ互換シム（それ以外 422）。Read model に `allowedEvents`。OpenAPI 再エクスポートは follow-up（DTO 変更の機械可読反映）。

**Version 1.9（2026-07-20）**: HTTP 入力の形式検証を Data Annotations + `[ApiController]` 自動検証へ集約。ModelState 由来の 422 `error.details` は `{ field, message }` 配列を標準形状とする。ドメイン検証（YAML コンパイル等）はサービス層の `ApiValidationException` 経路を維持。

**Version 1.8（2026-05-28）**: Runtime API（`/v1/definitions` / `/v1/executions`）を **Principal 必須**に変更。JWT または API キー（`X-Api-Key`）で `ITenantContext.PrincipalId` を解決し、`X-Tenant-Id` 単独は 401。

**Version 1.7（2026-05-26）**: ExecutionSpace 命名統一（7a〜7d）。HTTP **`/v1/executions`**、永続 **`executions`** / **`execution_events`**、Engine **`IExecutionEngine.Start(..., input)`**、DTO **`ExecutionResponse`** / **`ExecutionViewDto`** に同期。旧 `/v1/executions` エイリアスなし。

**Version 1.6（2026-05-20）**: immutable 定義版（`definitions` / `definition_versions`）と実行時の `definitionVersionId` 固定を追記。`PUT /v1/definitions/{id}` は **版追加（publish）** として記述。Start リクエストに `definitionVersion` / `definitionVersionId` を追加。

**Version 1.5（2026-05-11）**: 実行グラフ JSON の **`edges[*].from` / `edges[*].to`**（実行ノード ID）と、`GET …/state` の **`ExecutionViewDto.nodes[*]`**（`executionNodeId` と `stateName` の分離、運用メタ・入出力）を契約本文に明記。

- **Base path**: `/v1`
- **Policy**: 終端の優先順位はエンジン内で保証
- **Style**: RESTful

## OpenAPI / Scalar（機械可読な契約）

| 項目 | 内容 |
| --- | --- |
| スキーマ・操作の正本 | Swashbuckle 生成の `/swagger/v1/swagger.json`、およびリポジトリ内 [`dotnet/service/api/openapi/core-api-v1.openapi.json`](../../dotnet/service/api/openapi/core-api-v1.openapi.json) |
| 閲覧 UI（Development） | Scalar — 例: `http://localhost:8080/scalar/v1`（`ASPNETCORE_URLS` に依存） |
| 本番 | OpenAPI / Scalar は **既定オフ**。Staging または `STATEVIA_ENABLE_API_DOCS=true` で有効化 |
| export | リポジトリルートから `.\scripts\export-core-api-openapi.ps1` |
| 本書の役割 | SSE・冪等・機微 IO・Read-model 注意など、OpenAPI に載せにくい運用叙述を維持 |

エンドポイント詳細は段階的に OpenAPI へ寄せる。以下 §2 以降の JSON 例は移行期の参考であり、差異がある場合は OpenAPI を優先する。

---

## 1.1 定義データモデル（truth / projection）

| 対象 | 役割 |
| --- | --- |
| `definition_versions` + `UNIQUE(definition_id, version)` | 定義版の **truth**（immutable） |
| `definitions.latest_version` | **投影**（非権威。省略時 Start の版解決にのみ使用） |
| `executions.definition_version_id` | 実行開始時に固定した版への FK（execution correctness） |

**禁止事項:**

- 既存 `definition_versions` 行の `source_yaml` / `compiled_json` を **上書きしない**（更新は新版 INSERT のみ）。
- publish トランザクションで **`latest_version` のみ先行コミット** しない（同一 ReadCommitted tx 内で version INSERT → latest 更新）。
- Start 時に **mutable な定義行**や **latest だけ**から `compiled_json` を取得しない（必ず解決した **version 行**の `compiled_json` を使用）。

**`definitions.project_id` は NOT NULL。** 認可 truth は呼び出し元 Principal の `project_accesses`（`reader` / `executor` / `publisher` / `admin`）。所属が無い Principal は未登録と同じ 404。`tenant.admin` でも所属行が無ければ定義と実行は読めない。Project は現在テナントの中だけ。他テナントへの付与はしない。`UNIQUE(tenant_id, slug)`。

定義の取得・一覧、実行の取得・一覧、publish、Start は現在テナントの所属で評価する。Reader 未満は 404（存在秘匿）。Reader のみの Start は 403（`PROJECT_ACCESS_DENIED`）。集合配送（`POST /v1/events`）は executor 以上、その候補（`GET /v1/event-subscriptions`）は reader 以上の所属がある Project の実行の購読だけを扱い、範囲の外は応答を変えずに除く（§3.11）。User と ServiceAccount は、所属のあと `principal_resource_grants` を見る（[security-runtime.md](platform/security-runtime.md)）。対象は定義と実行の閲覧、Start、Resume、イベント送信、集合配送とその候補、Cancel。publish、Project 設定、メンバー、Group は見ない。不一致は 403（`RESOURCE_GRANT_DENIED`）。行が無い種別は追加制限なし。project 行と definition 行の両方があるときは両方を満たすものだけ通る。一覧の件数も同じ条件で絞る。System と、並列分岐で作られる子の Start は見ない。Builtin `workflow.invoke` の子の開始は、親の実行の開始者で見る。許可は Snapshot に焼かない。

**publish トランザクション:** `ICoreTransactionExecutor.ExecuteReadCommittedAsync` の 1 コールバック内で `definition_versions` INSERT → `definitions.latest_version` 更新。

---

## 1. エンドポイント一覧

| メソッド | パス                      | 説明                          |
| -------- | ------------------------- | ----------------------------- |
| GET      | /v1/health                | 死活                          |
| POST     | /v1/auth/login            | パスワードログイン            |
| GET      | /v1/auth/me               | 現在 Principal                |
| PUT      | /v1/auth/me/password      | 本人パスワード更新            |
| *        | /v1/admin/*               | テナント管理者 API（§4.1.3）  |
| GET      | /v1/admin/modules         | Module load catalog           |
| POST     | /internal/modules/reload  | Module 再 scan                |
| GET      | /v1/projects              | 所属 Project 一覧             |
| POST     | /v1/projects              | Project 作成（作成者を admin） |
| GET      | /v1/projects/{projectId}  | 所属 Project の取得           |
| PATCH    | /v1/projects/{projectId}  | 表示名・説明・slug            |
| GET      | /v1/projects/{projectId}/members | メンバー一覧           |
| GET      | /v1/projects/{projectId}/member-candidates | 付与候補 |
| PUT      | /v1/projects/{projectId}/members/{principalId} | 付与またはロール変更 |
| DELETE   | /v1/projects/{projectId}/members/{principalId} | メンバー剥奪 |
| GET      | /v1/admin/projects        | テナント内の全 Project        |
| POST     | /v1/definitions           | 定義登録                      |
| POST     | /v1/definitions/validate  | 定義検証（永続化しない）      |
| PUT      | /v1/definitions/{definitionId}      | 定義更新（displayId または UUID） |
| DELETE   | /v1/definitions/{definitionId}      | 定義の catalog 論理削除       |
| POST     | /v1/definitions/{definitionId}/restore | 削除済み定義の復元         |
| GET      | /v1/definitions           | 定義一覧                      |
| GET      | /v1/definitions/{definitionId}      | 定義取得                      |
| GET      | /v1/definitions/schema/nodes | nodes 入力スキーマ取得     |
| GET      | /v1/actions/schema        | 登録 action 一覧（descriptor 概要） |
| GET      | /v1/actions/schema/index  | Playground 向け軽量 index |
| GET      | /v1/actions/schema/{actionId} | action の input/output schema + UI metadata |
| GET      | /v1/graphs/{graphId}      | Graph Definition（nodes/edges） |
| POST     | /v1/executions             | 実行開始                      |
| GET      | /v1/executions             | 実行一覧                      |
| GET      | /v1/executions/counts      | 実行の件数（状態ごと・待機中・要対応） |
| GET      | /v1/executions/{executionId}        | 実行取得                      |
| GET      | /v1/executions/{executionId}/graph  | 実行グラフ（JSON）取得        |
| GET      | /v1/executions/{executionId}/waits  | 未完了 Wait の再開キー一覧    |
| GET      | /v1/executions/{executionId}/state  | 状態ビュー（`atSeq` クエリ必須） |
| GET      | /v1/executions/{executionId}/events  | event_store タイムライン（`afterSeq`, `limit`） |
| GET      | /v1/executions/{executionId}/stream  | SSE（グラフ変化を `GraphUpdated` で送出） |
| POST     | /v1/executions/{executionId}/cancel | キャンセル                    |
| POST     | /v1/executions/{executionId}/events | イベント発行（Wait 再開の互換シム） |
| POST     | /v1/executions/{executionId}/nodes/{nodeId}/resume | Wait 再開の正本（body: `resumeKey` = イベント名） |
| POST     | /v1/events                | 集合配送（topic / key。`executions.write`） |
| GET      | /v1/event-subscriptions   | 集合配送の候補（一意な topic / key。`executions.read`） |
| GET      | /v1/schedules             | 定期実行一覧（`input` なし） |
| POST     | /v1/schedules             | 定期実行の作成 |
| GET      | /v1/schedules/{scheduleId} | 定期実行の取得（`input` あり） |
| PATCH    | /v1/schedules/{scheduleId} | 定期実行の部分更新 |
| DELETE   | /v1/schedules/{scheduleId} | 定期実行の論理削除 |
| POST     | /v1/schedules/{scheduleId}/run | 手動で 1 回 Start |

---

## 2. Definitions API

### 2.1 定義登録

**POST /v1/definitions** — リクエスト / 応答スキーマは OpenAPI の `CreateDefinitionRequest` / `DefinitionResponse`（`201 Created`）を参照。

- `name` / `yaml` / `projectId` 必須。`yaml` は UTF-8 で **262144 バイト（256KB）以内**。超過は **422**（`field=yaml`。Studio の上限と同値）。サイズが上限内でも、マップと配列のネストが **50 段**（ルートのマップを 1 段目と数える）を超える YAML と、YAML のエイリアス（`*name`）を含む YAML と、状態の `input` の論理キーが **256 文字**（ネスト map を `親.子` へ展開した後の長さ。[definition.md §1.6.1](definition.md#161-input-マップ形式複数ネストリテラル)）を超える YAML と、`input` の深さ（論理キーの段数と、値に書いた配列・map の段数の合計。同 §1.6.1）が **50 段**を超える YAML と、状態名・ノード名か `on` のキーが **256 文字**を超える YAML は **422**。リクエストボディ全体が 2MiB（2097152 バイト）を超えると、モデルバインド前に打ち切って **413**（`PAYLOAD_TOO_LARGE`）。2MiB は JSON エスケープで膨らんでも上限内の YAML が必ず収まる大きさ。`projectId` の省略と空 GUID は **422**（`field=projectId`）。`default` へは落とさない。未所属または当該テナントに無い Project は **404**。Publisher 未満は **403**（`PROJECT_ACCESS_DENIED`）。`name` は ASCII 識別子（1〜100。先頭英字）。検証・コンパイルして **初版（version=1）** を `definition_versions` に保存し、`definitions` 行を作成。新規行では `updatedAt` は `createdAt` と同一。`latestVersion` は `1`。不正時は 422（`error.details` に field/message を含む）。
- `error.details` に載せる検証エラーは **100 件**まで。超えると収集を打ち切り、末尾に `{ "code": "Validation.TooManyErrors", "field": "yaml", "message", "state": null }` を 1 件足す（合わせて 101 件）。決まりは [definition.md §4](definition.md#4-検証レベルstates-形式)。
- テナントの削除していない定義の件数がテナント上限 `tenant.definitions`（上書きが無ければ 2000）に達していると **422**（`TENANT_LIMIT_EXCEEDED`）。`error.details` は `{ "limitKey", "limit" }`。版は数えず、何も保存しない。`PUT /v1/definitions/{definitionId}`（版の追加）は件数では止めない。決まりは [actions/platform.md §4.3](actions/platform.md#43-テナント上限ソフトリミット)。

### 2.1.0 定義検証（dry-run）

**POST /v1/definitions/validate** — リクエストは OpenAPI の `ValidateDefinitionRequest`（`yaml` 必須、`name` 任意）。`yaml` のサイズ上限は create と同じ（UTF-8 で 262144 バイト以内。超過は **422**。ボディ 2MiB 超過は **413**）。ネストの深さ、エイリアス、`input` の論理キーの長さと `input` の深さ、状態名・ノード名と `on` のキーの長さの扱いも create と同じ。応答は `ValidateDefinitionResponse`（**200 OK**）。

- create / publish と同じ `ValidateAndCompile`（states / nodes）。`definitions` / `definition_versions` は増やさない。プロジェクト行も作らない。
- 権限は **`definitions.write`**。認証なしは **401**、権限不足は **403**（`PERMISSION_DENIED`）。
- 成功: `{ "valid": true, "name": "<実効名>" }`。compiled JSON は返さない。
- 実効名はリクエスト `name`（非空白）優先。省略時はコンパイル結果の `Name`。両方空なら **422**（`field: name`）。
- 構文・構造・到達不能・未登録 Action・input schema 違反は **422**（`VALIDATION_ERROR`）。`error.details` は create / publish と同形で、件数の上限も同じ。
- `X-Idempotency-Key` は使わない（永続化しない）。

### 2.1.1 定義 publish（版追加）

**PUT /v1/definitions/{definitionId}**

- `id`: displayId または UUID
- Request: `POST` と同形（`name`, `yaml` 必須）。`yaml` のサイズ上限、ネストの深さ、エイリアス、`input` の論理キーの長さと `input` の深さ、状態名・ノード名と `on` のキーの長さの扱いも `POST` と同じ（ボディ 2MiB 超過の 413 も同じ）
- 既存版は変更せず **新版を append** する（mutable 上書きではない）。
- Response: **200 OK**、`DefinitionResponse`（`latestVersion` が増加。`GET` と同様に **最新版**の `yaml` を含む）。
- 存在しない／他テナント: **404**。検証・コンパイル失敗: **422**（`POST` と同様の `error.details`）。
- 並行 publish で `UNIQUE(definition_id, version)` 競合: **422**（成功した版のみ truth）。

### 2.1.2 catalog 論理削除

**DELETE /v1/definitions/{definitionId}**

- `id`: displayId または UUID
- 成功: **204 No Content**（`definitions.deleted_at` を **UTC** で設定）。既に削除済みの場合も冪等 **204**。
- 存在しない／他テナント／削除済みの operational invisibility: **404**。
- `definition_versions`・既存 `executions` は物理削除しない。

### 2.1.3 catalog 復元

**POST /v1/definitions/{definitionId}/restore**

- 削除済み定義のみ対象。成功: **200 OK** + `DefinitionResponse`（`deletedAt` は含めない）。
- テナントの削除していない定義の件数がテナント上限 `tenant.definitions` に達している: **422**（`TENANT_LIMIT_EXCEEDED`）。作成と同じ応答で、定義は削除済みのまま残る。
- 未削除定義: **409**（`error.code`: `STATE_CONFLICT`）。
- 同一 project 内で active な別定義が同 slug を保持: **422**（`slug` フィールドに details）。
- 存在しない／他テナント: **404**。

**operational invisibility:** soft delete 後、単体 GET・一覧（既定）・新規 Start・`GET /v1/graphs/{graphId}` は **404**（存在秘匿。410 は不採用）。削除前に開始した execution の GET / events / graph snapshot は **200 維持**。

**Studio UI:** 定義一覧・詳細から論理削除を、一覧（`includeDeleted=true`）から復元を実行できる。操作手順は [guides/ui-user-guide.md](../guides/ui-user-guide.md) を参照。

**実装メモ（restore）:** `POST .../restore` は同一トランザクション内で追跡エンティティから応答を組み立てる。`SaveChanges` 前に `AsNoTracking` + `deleted_at IS NULL` で再取得すると、DB 上はまだ削除済みのため 404 になる。

### 2.2 定義一覧

**GET /v1/definitions**

- **`?limit=&offset=&name=&projectId=&sortBy=&sortOrder=&includeDeleted=`**（`limit` 必須）: 200 OK、`PagedResult<DefinitionResponse>`（`items`, `totalCount`, `offset`, `limit`, `hasMore`）。
  - 対象は呼び出し元が Reader 以上の Project。`projectId` を付けるとその Project だけ。未所属は 0 件。実行リソース許可の外も件数から外す
  - `name`: 名前の部分一致
  - `sortBy`: `createdAt` / `name` / `updatedAt`（未指定時は `createdAt`）。同じ値のときは定義 ID で順を決める
  - `sortOrder`: `asc` / `desc`（未指定時は `desc`）
  - `sortBy` / `sortOrder` は大文字小文字を区別する。空と空白だけは未指定と同じ
  - `limit`: 1〜500（必須）、`offset`: 0 以上（省略時 0）
  - `includeDeleted`: `true` のとき削除行を含む。各 item に **`deletedAt`**（UTC）のみ追加返却（通常 GET では出さない）
- 各 item は **`lastExecution`**（最後の実行）を常に持つ。実行が無ければ `null`。単体 GET（§2.3）には出さない
  - 最後の実行は、その定義のルートの実行（物理子 Execution を除く）のうち、全版を通して `startedAt` がいちばん新しいもの。同じ日時は実行 ID の大きいもの
  - 項目は `displayId`、`status`（§3.2.1 の契約の値）、`startedAt`、`updatedAt`、`waiting`（§3.2 と同じ判定）
  - 定義の件数によらず、ページの定義をまとめて 1 回で読む（N+1 にしない）
- `limit` 未指定・不正: **422**
- `sortBy` / `sortOrder` が許可値以外: **422**（`field=sortBy` / `sortOrder`、`message` に許可値）

**移行:** 一覧取得は `?limit=N&offset=M` を必須とする。全件が必要な場合は `limit=500` と `hasMore` を用いてページを繰り返す。

### 2.3 定義取得

**GET /v1/definitions/{definitionId}**

- `id`: displayId または UUID
- Response: 200 OK で 1 件（`displayId`, `resourceId`, `name`, `latestVersion`, `createdAt`, `updatedAt`, **`yaml`**（**最新版**の保存済みソース））。catalog 上削除済み・存在しない・他テナント・Project 未所属は **404**（operational invisibility）。所属でも実行リソース許可の外は **403**（`RESOURCE_GRANT_DENIED`）。

### 2.4 Graph Definition（構造）

**GET /v1/graphs/{graphId}**

- `graphId`: 定義の **displayId** または UUID（実装コメント上は display_id 解決）。
- **X-Tenant-Id**: 任意。省略時 `"default"`。
- Response: 200 OK、`GraphDefinitionResponse`（`graphId`, `nodes[]`, `edges[]` 等。詳細は実装の `GraphDefinitionResponse`）。
- 404: 定義が存在しない、catalog 上削除済み、他テナント、または Project 未所属（operational invisibility）。所属でも実行リソース許可の外は **403**（`RESOURCE_GRANT_DENIED`）。

### 2.5 nodes スキーマ取得

**GET /v1/definitions/schema/nodes**

- UI の補完/Lint 源泉として利用する入力スキーマを返す。
- Response: 200 OK

```json
{
  "schemaVersion": "1.0.0",
  "nodesVersion": 1,
  "schema": {}
}
```

### 2.6 Action Schema API

Builtin / Module action の **input/output JSON Schema** と **UI metadata** を返す。Playground の schema 駆動フォームと Edge `when.path` 補完の源泉。

**GET /v1/actions/schema**

- Response: 200 OK — `{ "items": [ { "actionId", "displayName", "version", "category?", "hasSchema" } ] }`

**GET /v1/actions/schema/index**

- Playground 向け軽量 index — `{ "items": [ { "actionId", "displayName", "version" } ] }`（publication 登録済みのみ）

**GET /v1/actions/schema/{actionId}**

- Response: 200 OK — `descriptor` / `schema`（`inputSchema`, `outputSchema`, `schemaVersion`）/ `uiMetadata` を分離 DTO で返す
- 404: 未登録 actionId、または publication 未登録

**認可**: Principal 必須（未認証は **401**）。加えて `definitions.read`（§4.1.2.1）。レスポンスに定義 YAML の機微値は含めない（schema 契約のみ。[io-log-masking.md](platform/io-log-masking.md)）。

**Compiler 連携**: 定義 publish 時、action 状態の `input` map は publication の `inputSchema` に対し検証される（422 `details` に `state`, `actionId`, `jsonPath` — 機微値は含めない）。ルートフラットに加え、ネスト `type: object` を再帰検証する（フェーズ F2）。`ship.address` ドットキーと `ship: { address: ... }` ネスト map は同等。正規化衝突は 422。

---

### 2.7 Project

Project は現在テナントの中だけで、定義を束ねる。他テナントの Principal へは付与しない。Project 本体の DELETE は無い。

| メソッド | パス | 認可 | 成功 |
| --- | --- | --- | --- |
| GET | `/v1/projects` | 呼び出し元の所属だけ | 200。`role` は storage 文字列 |
| POST | `/v1/projects` | `projects.create` | 201。作成者を同一トランザクションで `admin` にする |
| GET | `/v1/projects/{projectId}` | 所属 | 200。未所属は 404 |
| PATCH | `/v1/projects/{projectId}` | `project.admin` | 200。`displayName` / `description` / `slug` の指定項目だけ |
| GET | `/v1/projects/{projectId}/members` | `project.admin` または `tenant.admin` | 200 |
| GET | `/v1/projects/{projectId}/member-candidates` | 同上 | 200。同一テナントの有効なユーザーと ServiceAccount（API キーの有無は問わない） |
| PUT | `/v1/projects/{projectId}/members/{principalId}` | 同上 | 204。自己昇格を含む |
| DELETE | `/v1/projects/{projectId}/members/{principalId}` | 同上 | 204。未所属の対象は 404 |
| GET | `/v1/admin/projects` | `tenant.admin` | 200。未所属を含む。未所属の `role` は null |

- 作成本文は `slug`（1〜128）と `displayName`（1〜256）。`description` は任意。テナント内の slug 重複は **422**（`field=slug`）。
- 作成は、テナントの Project の件数がテナント上限 `tenant.projects`（上書きが無ければ 200）に達していると **422**（`TENANT_LIMIT_EXCEEDED`）。`error.details` は `{ "limitKey", "limit" }`。何も保存しない。決まりは [actions/platform.md §4.3](actions/platform.md#43-テナント上限ソフトリミット)。
- PATCH は `project.admin` だけ。`tenant.admin` でも未所属なら **404**。所属して admin でなければ **403**（`PROJECT_ACCESS_DENIED`）。
- ロールは `reader` / `executor` / `publisher` / `admin`。それ以外は **422**（`field=role`）。
- 他テナントの Principal、または存在しない Principal は **422**（`field=principalId`）。
- 最後の `admin` を外す、または `admin` 以外へ下げる操作は `tenant.admin` だけ。それ以外は **422**（`field=principalId`）。
- メンバー応答は `principalId`、`displayName`、`kind`（`user` / `serviceAccount` / `system`。ServiceAccount は API キーの有無で分けない）、`role`、`createdAt`。候補は `system` を含まない。`principalId` は付与 API の識別子。
- `tenant.admin` は未所属でもメンバーを付けられる。定義と実行の閲覧は所属が無いと **404** のまま。
- 新規ユーザー、新規 ServiceAccount、新規 API キーは、既存 Project のメンバーにはならない。定期実行の run-as にする ServiceAccount は、定義の Project に executor 以上で加える（§3.12）。

### 3.1 実行開始

**POST /v1/executions**

Request:

```json
{
  "definitionId": "string",
  "definitionVersion": 1,
  "definitionVersionId": "uuid",
  "input": {
    "foo": "bar"
  }
}
```

- `definitionId`: 定義の displayId または UUID（必須）
- `definitionVersion`: 版番号（任意）。省略時は `definitions.latest_version` を使用
- `definitionVersionId`: 版 UUID（任意）。**指定時は `definitionVersion` より優先**。他テナント・他定義の版は **404**
- **再現性:** 本番運用では `definitionVersion` または `definitionVersionId` の **明示を推奨**（latest 省略は開発・探索用途）
- `input`: 任意の JSON 値（省略可）。初期状態へ渡される
- Engine 投入は解決した **version 行の `compiled_json`**（同一版の `source_yaml` で executor を復元）
- HTTP 受理前に同じ Restore を行う。現行コンパイラで戻せない版（短名 Action、`name` 欠落など）は **422**。実行行・Start work item・`WorkflowStarted` を作らない
- 永続化: `executions.definition_version_id` に開始版を必ず保存（Start は ReadCommitted 1 tx: `executions` + snapshot + `event_store` + dedup）
- 同じ開始の work item を取り直したときは、保存済みのステップがあればそこから続け、無ければ最初から始める（[durability.md](../concepts/durability.md)）
- Response: 201 Created（Restore できた版の enqueue。成功パスの契約は変えない）。`status` は `ACTIVE`（§3.2.1）

```json
{
  "displayId": "string",
  "resourceId": "uuid",
  "status": "ACTIVE",
  "startedAt": "date-time"
}
```

- 定義未存在は 404。Restore 不能は 422。その他の検証エラーは既存の写像に従う。

### 3.2 実行一覧

**GET /v1/executions**

- **`?limit=&offset=&status=&name=&definitionId=&projectId=&waiting=&needsAttention=&startedFrom=&startedTo=&sortBy=&sortOrder=`**（`limit` 必須）: 200 OK、`PagedResult<ExecutionResponse>`。
  - 対象は呼び出し元が Reader 以上の Project に属する定義の実行。`projectId` を付けるとその Project だけ。未所属は 0 件。実行リソース許可の外も件数から外す
  - `status`: 実行ステータスの契約の値（`ACTIVE` / `COMPLETED` / `FAILED` / `CANCELED`。大文字小文字を区別する）。サーバーが内部の値に戻して `executions.status` 列と完全一致で絞る。空は絞り込まない
  - `name`: `display_id` の部分一致（`Guid` 形式入力時は `execution_id` 完全一致も許容）
  - `definitionId`: Definition の displayId または UUID
  - `waiting`: `true` は待機中の実行だけ、`false` は待機中でない実行だけ。省略は絞り込まない（§3.2.2）
  - `needsAttention`: `true` は要対応（待機中または `FAILED`）の実行だけ、`false` はそれ以外だけ。`FAILED` は期間で区切らない
  - `startedFrom` / `startedTo`: 開始日時の期間。`startedFrom` を含み、`startedTo` を含まない。ISO 8601 で `Z` かオフセット（`+09:00` など）が必須。どちらか一方だけでもよい
  - 条件はすべて AND で効く（`status=COMPLETED&waiting=true` は 0 件）
  - `sortBy`: `updatedAt` / `displayId` / `startedAt`（未指定時は `updatedAt`）。同じ値のときは最後に実行 ID で順を決める
  - `sortOrder`: `asc` / `desc`（未指定時は `desc`）
  - `sortBy` / `sortOrder` は大文字小文字を区別する。空と空白だけは未指定と同じ
  - `limit`: 1〜500（必須）、`offset`: 0 以上（省略時 0）
  - `items` / `totalCount` / `hasMore` は、`execution_branches.execution_id` に無いルート execution のみ。ネスト Fork の中間親も子 ID として除外する
- 各 item は **`waiting`**（真偽値。§3.2.2）を持つ
- `limit` 未指定・不正: **422**
- `status` が許可値以外（内部の値 `Running` / `Cancelled` など、`UNKNOWN`、小文字を含む）: **422**（`field=status`、`message=status must be one of ACTIVE, COMPLETED, FAILED, CANCELED`）
- `waiting` / `needsAttention` が `true` / `false` 以外: **422**（`field` は項目名）
- `startedFrom` / `startedTo` の形式が不正（タイムゾーンが無い、日時でない）: **422**。`startedFrom` が `startedTo` 以上: **422**（`field=startedFrom`）
- `sortBy` / `sortOrder` が許可値以外: **422**（`field=sortBy` / `sortOrder`、`message` に許可値）
- 子の displayId または UUID を指定した **GET /v1/executions/{executionId}** は、一覧に含まれなくても 200 で返す

#### 3.2.1 実行ステータスの値

HTTP の実行ステータスは次の契約の値だけを使う。DB の `executions.status`（内部の値）は変えず、応答を組み立てるときに変換する。ノードの状態（`ExecutionViewDto.nodes[*].status`）とは別の値の集合で、`FAILED` / `CANCELED` の綴りはそろえてある。

| 契約の値 | 内部の値（`executions.status`） | 意味 | `status` フィルタ |
| --- | --- | --- | --- |
| `ACTIVE` | `Running` | 終端していない | 受ける |
| `COMPLETED` | `Completed` | 正常に終わった | 受ける |
| `FAILED` | `Failed` | 失敗で終わった | 受ける |
| `CANCELED` | `Cancelled` | キャンセルで終わった | 受ける |
| `UNKNOWN` | 上記以外 | 内部の値が想定外で判定できない | 受けない（DB に書かれる値ではなく、絞ると必ず 0 件のため） |

使う場所: `ExecutionResponse.status`（一覧・取得・開始の 201）、`ExecutionViewDto.status`（§3.5）、タイムラインの `ExecutionStatusChanged` の `to`（§3.6。`ACTIVE` または `CANCELED`）。

#### 3.2.2 待機中と要対応

待機中と要対応は実行ステータスの値ではない。ステータスは §3.2.1 の値のまま増やさない。

- **待機中**（`waiting = true`）: 実行ステータスが `ACTIVE` で、自身または子孫の物理子 Execution（`execution_branches` でたどる）が、人や外部の入力を待つ Wait（`EventWait` / `CallbackWait`）を `execution_waits` に 1 つ以上持つ。期限で自動に再開する `DelayWait` だけの実行は待機中にしない
- **要対応**: 待機中、または `FAILED`。`FAILED` は期間で区切らない。期間は `startedFrom` / `startedTo` で指定する
- `waiting` は実行の記録（`execution_waits`）から読む。グラフ（§3.4）と Wait 一覧（§3.4.1。グラフのスナップショットが正本）は投影なので、`waiting` より少し遅れて変わることがある
- `POST /v1/executions` の 201 の `waiting` は常に `false`（開始直後は投影が無い）

#### 3.2.3 実行の件数

**GET /v1/executions/counts**

- **`?definitionId=&projectId=&name=&startedFrom=&startedTo=`**: 200 OK、`ExecutionCountsResponse`。権限は一覧と同じ `executions.read`
  - 範囲は一覧と同じ（Reader 以上の Project、実行リソース許可、ルートの実行だけ）。各クエリの意味も一覧と同じ
  - `status` / `waiting` / `needsAttention` は受けない（それらごとに数えて返すため）
- 応答の形:

```json
{
  "total": 128,
  "byStatus": { "ACTIVE": 5, "COMPLETED": 118, "FAILED": 5, "CANCELED": 0, "UNKNOWN": 0 },
  "waiting": 2,
  "needsAttention": 7
}
```

- `byStatus` の 5 つの和は `total` と等しい。`waiting` / `needsAttention` は §3.2.2 の判定
- 1 回の集計で数える。一覧とは別の呼び出しのため、間に書き込みがあれば一覧の `totalCount` と一致しないことがある
- 期間は開始日時で区切る。たとえば `startedFrom` を 24 時間前にした `byStatus.FAILED` は「直近 24 時間に始まって失敗した実行」で、それより前に始まって最近失敗した実行は入らない
- 解決できない `definitionId` はすべて 0 を返す
- `startedFrom` / `startedTo` の形式が不正、または `startedFrom` が `startedTo` 以上: **422**

### 3.3 実行取得

**GET /v1/executions/{executionId}**

- Response: 200 OK、**一覧と同一形の `ExecutionResponse`**（UI の ExecutionDTO と整合。`waiting` を含む）。404 は未存在または Project 未所属。実行リソース許可の外は **403**（`RESOURCE_GRANT_DENIED`）。
- **`graphUpToDate`**（真偽値）: グラフ（§3.4）が、実行の記録に追いついているか。
  - 終端の実行で `true` なら、この応答の後に読むグラフは最終のもの。`false` なら、グラフはあとで変わるので、読み直す。
  - 終端でない実行では、保存済みの最後のステップまでグラフに出ていれば `true`。Worker が動かしている間も同じで、次のステップが保存されると、投影が追いつくまで `false` に戻る。
  - 終端になった直後は、Worker が所有を手放して最後のグラフを書き終えるまで `false`。
  - 終端の実行では、合成して返す並列分岐の子孫もすべて終端になり、そのグラフも追いついてから `true` になる。終端でなければ、指定した実行のグラフだけを見る。
  - 一覧と `POST /v1/executions` の 201 では `null`。

### 3.4 実行グラフ取得

**GET /v1/executions/{executionId}/graph**

Response: 200 OK、Content-Type: application/json。`execution_graph_snapshots` に保存された **ExecutionGraph と同形の JSON** を返す。404 は未存在または Project 未所属。実行リソース許可の外は **403**（`RESOURCE_GRANT_DENIED`）。`execution_graph_snapshots` 行が無いときも 404。

- JSON キー命名は **camelCase**。
- トップレベルは **`nodes`**, **`edges`**（ExecutionGraph のシリアライズ形）。**HTTP** では `execution_graph_snapshots` の行が無い場合は **404**。エンジン API がメモリにインスタンスを持たないときは **`{}`** 文字列を返し得るが、それは in-process 観測用であり、Read API の正本ではない。
- **`nodes[*].nodeId`**: ランタイム実行ノード ID（opaque。新規は小文字 Hex 12、既存実行は 8 桁のまま混在しうる）。**定義**の `GET /v1/graphs/{graphId}` における **`nodes[*].nodeName`（状態名ベースのキャンバスキー）および定義 YAML の `name` とは別**。詳細は `docs/specifications/execution/execution-graph.md` §4。
- **`nodes[*].nodeName`**: 定義上の状態名（StateName と同値。旧キー `stateName` は用いない）。UI はマージ時に `nodeName` および実行エッジで対応付ける（`docs/specifications/execution/execution-graph.md` §7）。
- **`edges[*].from` / `edges[*].to`**: いずれも **`nodes[*].nodeId`** を指す。旧キー `fromNodeId` / `toNodeId` は用いない。
- **`edges[*].type`**: `EdgeType` の数値（`Next` 0 など）。`Join`（2）では合流元から Join 合成ノードへ **複数辺** が立ち得る。
- 条件遷移を評価したノードは `conditionRouting` を含む。
  - 主要キー: `fact`, `resolution`, `matchedCaseIndex`, `caseEvaluations`, `evaluationErrors`
  - `resolution` は `linear` / `matched_case` / `default_fallback` / `no_transition`
- `Failed` のノードは失敗理由 **`failure`**（`code` と `arguments`）を含み得る。公開コードの一覧と許可引数は `docs/specifications/execution/execution-graph.md` §4.1 を正とする。HTTP エラーレスポンスの `error.code` とは別の一覧である。
- ノードの **`input` / `output` / `occurrence` / `workerId` / `waitKey` / `canceledByExecution` / `nodeType`** などの詳細は `docs/specifications/execution/execution-graph.md` §4 を正とする。

グラフ JSON に含まれる `input` / `output` は機微情報になり得る。一覧 `GET /v1/executions` 等では既定で返さない。正本は [io-log-masking.md](platform/io-log-masking.md)。

### 3.4.1 未完了 Wait 一覧（再開キー）

**GET /v1/executions/{executionId}/waits**

- Response: 200 OK、`ExecutionWaitsResponse`（`{ "waits": [ … ] }`）。Wait が無いときは空配列。
- 404 は実行未存在、Project 未所属、または `GET …/graph` と同じく graph スナップショットが無いとき。実行リソース許可の外は **403**（`RESOURCE_GRANT_DENIED`）。グラフ取得と同じ判定を通る。
- 各要素は `nodeId`（実行グラフの opaque ID）、`nodeName`（定義上の状態名）、`allowedEvents`（文字列配列。null は出さない。0 件は `[]`）。
- 対象はスナップショット上の **WAITING かつ nodeType=Wait** のみ。完了済みや Task/Start は含めない。順序は graph `nodes` 配列順。
- Hosted 物理 Fork の親 ID では `GET …/graph` と同じ合成後グラフから射影する。子実行の Wait は子の `{executionId}` で取る。
- `waitKey` は応答に出さない（値は `allowedEvents` に含まれる）。
- 正本は graph スナップショット（Hosted 親は GET 時合成後）。`execution_waits` テーブルは読まない。
- `input` / `output` は返さない（[io-log-masking.md](platform/io-log-masking.md)）。
- 権限は `executions.read`。CLI は `statevia exec waits <id>`。`exec resume --node` / `--event` の入力取得に使う。

### 3.5 状態ビュー（UI）

**GET /v1/executions/{executionId}/state?atSeq={seq}**

- **atSeq**: 必須（long）。`event_store` のシーケンスに基づく状態ビュー（`ExecutionViewDto`）。リプレイ用途。
- Response: 200 OK。404 は未存在または Project 未所属。実行リソース許可の外は **403**（`RESOURCE_GRANT_DENIED`）。
- 現行実装は **スナップショット近似**であり、`atSeq` 時点の厳密な過去状態の完全再構成を保証するものではない（運用上の注意は UI 文言・将来の強化チケットに委ねる）。
- **`ExecutionViewDto`** は UI の `ExecutionView` に近い camelCase。`displayId`, `resourceId`, `graphId`, `status`, `startedAt`, `updatedAt`, `cancelRequested`, **`nodes`**。
- **`status`**: 実行ステータスの契約の値（§3.2.1）。
- **`ExecutionViewDto.nodes[*]`**（`ExecutionViewNodeDto`）の主なフィールド:
  - **`nodeId`**: 実行グラフの **`nodeId`** と一致する識別子（State への到達ごとの実行ノード。旧キー `executionNodeId` は用いない）。
  - **`nodeName`**: 定義上の状態名（**`nodeId` とは別**。旧キー `stateName` は用いない）。
  - **`nodeType`**, **`status`**, **`occurrence`**, **`workerId`**, **`waitKey`**, **`allowedEvents`**, **`canceledByExecution`**
  - **`waitKey`**: 単一イベント Wait の互換表示（任意）。複数イベント時は省略または `null`。
  - **`allowedEvents`**: Wait が受付可能なイベント名一覧（任意。UI の Resume 選択に利用）。
  - **`input`**, **`output`**: JSON 断片（存在しない場合は省略または `null`。外部ログではマスキングを推奨）。
  - **`conditionRouting`**: 実行グラフの `conditionRouting` を API が透過的に返したもの（UI 側で再評価しない）。
  - **`failure`**: 実行グラフの `failure`（`code` と `arguments`）。値が無いときは省略する。形の崩れた値は返さない（`docs/specifications/execution/execution-graph.md` §4.1）。

通常画面の実行ビューは **`GET /v1/executions/{executionId}`** と **`GET /v1/executions/{executionId}/graph`** を組み合わせて UI 側で `ExecutionView` を構築する。本エンドポイントは **シーケンス指定のビュー取得**に用いる。

### 3.6 イベントタイムライン（Read）

**GET /v1/executions/{executionId}/events**

- クエリ: **`afterSeq`**（既定 0）、**`limit`**（既定 500、上限は実装に従う）。
- Response: 200 OK、`ExecutionEventsResponseDto`（タイムライン行の列挙）。404 は未存在または Project 未所属。実行リソース許可の外は **403**（`RESOURCE_GRANT_DENIED`）。グラフ取得と同じ判定を通る。
- `type = ExecutionStatusChanged` の行の `to` は実行ステータスの契約の値（開始は `ACTIVE`、キャンセルは `CANCELED`。§3.2.1）。

### 3.7 SSE（グラフ変化の Push）

**GET /v1/executions/{executionId}/stream**

- Response: **`200`**、`Content-Type: text/event-stream`。本文は SSE の **`data:`** 行に JSON（`type: GraphUpdated`）。接続維持型。サーバは約 2 秒周期で確かめ、グラフが変わったとき、実行が終端になったとき、終端でグラフが追いついたときに `data:` を 1 件書く。終端でグラフが追いついたら閉じ、追いつかなくても、その接続で終端を見てから 2 分で閉じる。
- **必須**: Principal（JWT または `X-Api-Key`）と `X-Tenant-Id`。未認証は **401**。SSE も `/v1/executions` 配下のため Middleware の Principal 必須と同一。
- テナントは **`X-Tenant-Id`**（UI から `EventSource` でヘッダが付けられない場合は [ui-auth-tenant-config.md](../guides/ui-auth-tenant-config.md) のクエリ経由とプロキシ Cookie）。
- 詳細ペイロードは [data-integration.md](data-integration.md) §5.1 を正とする。
- 404: 実行未存在または Project 未所属。実行リソース許可の外は **403**（`RESOURCE_GRANT_DENIED`）。接続開始時に一度だけ判定する。

### 3.8 キャンセル

**POST /v1/executions/{executionId}/cancel**

- **X-Idempotency-Key**: 任意だが推奨。同一キー＋同一リクエストの再送は `command_dedup` により初回と同じ結果（通常 204）を返す。キーは `event_delivery_dedup` の `client_event_id` 導出にも使われる（[data-integration.md](data-integration.md) §3.3）。
- Response: 204 No Content。**受理のみ**で、Cancel の work item を積み、投影の `cancelRequested` を立てる。Engine への適用と終端（`status=CANCELED`、待機の解消）は Worker が行うので、204 の直後の `GET` は `cancelRequested=true` かつ未終端でよい。`WorkflowCancelled` の事実は 204 の時点では無い（[execution/wait-cancel.md](execution/wait-cancel.md)）。
- Start の直後など Engine がまだ実行を開始していない間の Cancel も 204 で受理する（422 にしない）。Worker が投影を `CANCELED` にし、残った Start work item は処理済みにする。
- mutation 認可のあと、実行の定義が属する Project に Live で executor 以上の所属を要求する。未所属は **404**、Reader は **403**（`PROJECT_ACCESS_DENIED`）。Owner でも開始時の所属では決めない。
- User と ServiceAccount は、所属のあと Live の実行リソース許可を見る。外れていれば **403**（`RESOURCE_GRANT_DENIED`）。Snapshot の許可キーでは決めない。

### 3.9 イベント発行（Write・互換シム）

**POST /v1/executions/{executionId}/events**

Request:

```json
{
  "name": "string"
}
```

- `name`: イベント名。必須。ASCII 識別子（1〜64）。不正時は 422。
- **用途**: Wait 再開の **互換シム**（正本は §3.10）。アクティブ Wait が **1 ノード**かつ許可イベントが **1 件**で、`name` がそのイベントと一致するときのみ成功。それ以外は **422**（[execution/wait-cancel.md](execution/wait-cancel.md)）。
- 並列分岐の子 execution に待機があるときは、`name` に当てはまる子の待機が **1 件**だけならその子へ振り替える。当てはまる待機が **0 件**（親にも子にも無い）または子で **複数**のときは **422**（`VALIDATION_ERROR`）。`message` は原因の説明（例: `PublishEvent requires exactly one active Wait node (found 0).`、`Ambiguous Wait delivery …`）。
- 振り替え先の解決は、指定した実行への認可（下記の mutation 認可、Project の所属、実行リソース許可）の **後** に行う。認可を通らない呼び出し元には、子の待機の件数によらず 404 / 403 を返し、上の 422 は返さない。振り替えた先の子でも同じ認可を行う。
- **X-Idempotency-Key**: 任意だが推奨。同じキーの再送は `command_dedup` で受け付け済みとして 204 を返し、もう一度積まない。
- 実行がすでに終端なら **204**（何もしない。§3.10 の遅い Resume と同じ）。
- Response: 204 No Content。204 は **受け付けた** ことを表す。照合を通った待機への再開を Worker へ積み、Engine での適用は Worker が行う。応答の直後には待機がまだ残って見えることがある。
- mutation 認可のあと、実行の定義が属する Project に Live で executor 以上の所属を要求する。未所属は **404**、Reader は **403**（`PROJECT_ACCESS_DENIED`）。Owner でも開始時の所属では決めない。
- User と ServiceAccount は、所属のあと Live の実行リソース許可を見る（§3.10 の再開と同じ）。外れていれば **403**（`RESOURCE_GRANT_DENIED`）。Snapshot の許可キーでは決めない。
- 照合は永続化した待機で行い、Engine を載せない。Worker は適用の直前に照合し直し、待機がもう無ければ何もせずに終える（[execution/wait-cancel.md](execution/wait-cancel.md)）。

### 3.10 ノード再開（Wait 正本）

**POST /v1/executions/{executionId}/nodes/{nodeId}/resume**

Request（JSON）:

```json
{
  "resumeKey": "string"
}
```

- **`resumeKey`**: 必須。Wait の **許可イベント名**（`allowedEvents` / `WaitEventRouteTable` のキー）。ASCII 識別子（1〜64）。空白のみ・非 ASCII は 422。
- **`nodeId`**: パス上の実行グラフノード ID（待機中 Wait）。
- 永続化した待機と照合し、許可外・非アクティブ・不明ノードは **422**。照合を通れば Worker へ積み、Engine の `ResumeWaitNode` は Worker が呼ぶ。
- mutation 認可のあと、実行の定義が属する Project に Live で executor 以上の所属を要求する。未所属は **404**、Reader は **403**（`PROJECT_ACCESS_DENIED`）。Owner でも開始時の所属では決めない。
- User と ServiceAccount は、所属のあと Live の実行リソース許可を見る。外れていれば **403**（`RESOURCE_GRANT_DENIED`）。終端より先に判定する。Snapshot の許可キーでは決めない。
- 並列分岐の子 execution の待機への振り替え（§3.9 と同じ）は、ここまでの認可の **後** に行う。振り替えた先の子でも同じ認可を行う。
- 実行がすでに終端（HTTP の `COMPLETED` / `FAILED` / `CANCELED`。投影の `Completed` / `Failed` / `Cancelled`）なら **204**（遅い Resume。hydrate しない）。
- **X-Idempotency-Key**: 任意だが推奨（§3.9 と同じく、同じキーの再送はもう一度積まない）。
- Response: 204 No Content。204 は **受け付けた** ことを表す（§3.9 と同じ）。404 は実行未存在。詳細は `docs/specifications/data-integration.md` §7。

### 3.11 集合配送（Subscribe）

**POST /v1/events**

Request:

```json
{
  "topic": "string",
  "key": "string",
  "payload": {}
}
```

- `topic`: 必須。ASCII 識別子（1〜256）。`key` 省略・空白は `""`。非空 `key` も ASCII 識別子（1〜256）。`payload` はこの段階では再開値に反映しない（文字種検査なし）。
- **必須**: Principal（JWT または `X-Api-Key`）と **`executions.write`**。不足は **403**（`PERMISSION_DENIED`）。Resume work item を積まない。
- 照合は現在テナントの購読だけ（他テナントへ Resume は乗らない）。
- 照合するのは、呼び出し元が購読の実行の定義の Project に executor 以上で所属し、User / ServiceAccount ならその定義が実行リソース許可に入る購読だけ。判定は Live（実行へのイベント送信・再開と同じ）。`tenant.admin` でも所属が無ければ範囲の外。並列分岐の子 execution の購読は、親と同じ定義で判定する。
- 範囲の外の購読は黙って除き、Resume work item を積まない。状態コードと本文は変えない（範囲の外に購読があるかを応答から読めないようにする）。除いた件数は運用者向けのログ（EventId 30501）に残す。
- Response: **204 No Content**（一致 0 件でも、範囲の外を除いても 204。成功パスは維持）。
- 詳細は [execution/wait-cancel.md](execution/wait-cancel.md)。

**GET /v1/event-subscriptions**

- **必須**: Principal と **`executions.read`**。不足は **403**（`PERMISSION_DENIED`）。未認証は **401**。
- 呼び出し元が閲覧できる実行（定義の Project に reader 以上で所属し、User / ServiceAccount なら実行リソース許可に入る実行）のアクティブ購読から、一意な `(topic, key)` を topic・key の昇順で最大 **500** 件返す。範囲で絞ってから上限を掛ける。範囲に入る Hosted 子実行の購読も含む。他テナントは含まない。所属が無ければ空配列。
- Response: **200**。`subscriptions` は `{ topic, key }` の配列。`key` が無い購読は `""`。displayId、nodeId、内部イベント名、payload は返さない。
- テナントが解決できないときは、権限確認のあと空配列（照合の意味論は変えない）。

### 3.12 定期実行スケジュール

定義版の YAML には埋め込まない。発火は既存の Start 受理（`POST /v1/executions` と同じ経路）で、新しい `execution_work_items.kind` は増やさない。外部 Cron から `POST /v1/executions` する運用も残る。run-as の ServiceAccount に実行リソース許可があれば、発火と手動実行の Start はその許可で絞る。

権限は専用キーを増やさない。一覧・取得は `executions.read` と、定義の Project で reader 以上の所属、かつ実行リソース許可の範囲。所属の無いスケジュールは一覧に出ず、取得は不在と同じ 404（`Schedule not found`）。許可の外は一覧に出ず、取得は 403（`RESOURCE_GRANT_DENIED`）。`tenant.admin` でも所属が無ければ見えない。作成・更新・削除・手動実行は `executions.write` と、定義の Project で executor（未登録は 404、Reader のみは 403 `PROJECT_ACCESS_DENIED`）。既存スケジュールの更新・削除・手動実行は、定義が論理削除されていてもその所属 Project で判定する。Principal が無いときは 401（`UNAUTHORIZED`）。他テナントと論理削除済みのスケジュールは 404。

**発火準備検査** — 有効なスケジュールを保存するとき（`enabled` が true の作成と、更新後に `enabled` が true の PATCH）と手動実行の前に、発火できる状態かを次の順で確かめる。満たさなければ保存も Start もしない。

1. 定義が論理削除されていない。満たさなければ 422（`field=definitionId`）。
2. run-as が同一テナントの有効な ServiceAccount。満たさなければ 422（`field=runAsPrincipalId`）。
3. run-as が `executions.write` を持つ。権限はグループから展開し、テナント管理者のグループなら全権限を持つ。満たさなければ 422（`field=runAsPrincipalId`、`reason=missingExecutionsWrite`）。発火の Start は run-as の権限を最初に見るため、持たない run-as では発火できない。応答に run-as の権限の一覧は載せない。
4. run-as が定義の Project で executor 以上のメンバー。満たさなければ 422（`field=runAsPrincipalId`）。発火の Start は run-as を呼び出し元にして所属を見るため、所属の無い run-as では発火できない。
5. run-as の実行リソース許可に定義が入る。満たさなければ **403**（`RESOURCE_GRANT_DENIED`）。呼び出し側の許可では決めない。

`reason` は 3 の失敗にだけ付く機械向けの値で、run-as の 422 のうち直す場所が違うものを分ける。

無効なスケジュール（`enabled` が false）の作成と更新、および削除では発火準備検査をしない。権限や所属や許可が外れたスケジュール、定義が論理削除されたスケジュールも、無効化と削除はできる。有効なままの更新は、名前だけの変更でも検査に落ちる。保存後に権限・所属・許可・ServiceAccount・定義が変わることはあるため、検査は発火を保証しない。発火時の Start が改めて評価する。

システムがテナントごとに持つ点検行（`schedules.job_key` あり）は、一覧・取得・更新・削除・手動実行の対象にしない。ID を指定しても不在と同じ 404（`Schedule not found`）。作成リクエストに `job_key` は無く、成功レスポンスの形は変わらない。run を返す API を足す場合も、テナントから見える親（`job_key` が NULL）の run だけを返す。

**POST /v1/schedules** — 201。`name`（ASCII ラベル 1〜128）、`definitionId`、`cronExpression`（5 フィールド）、`timeZone`（IANA。省略して UTC にしない）、`runAsPrincipalId` が必須。`definitionVersion` / `definitionVersionId` は任意（省略時は発火時点の latest）。`overlapPolicy` は `skip`（既定）または `allow`。`queue` は 422。`input` は任意。`enabled` 省略時 true。`nextFireAt` は UTC。定義 YAML は変わらない。ServiceAccount は自動発行しない。`runAsPrincipalId` は同一テナントの有効な ServiceAccount のみ（User や無効は 422、`field=runAsPrincipalId`）。`enabled` が true なら発火準備検査を行う。テナント内の未削除名が重複すると 422。不明な cron / タイムゾーンは 422。存在しない定義・版と、論理削除済みの定義は 404。テナントの削除していない定期実行の件数（無効を含み、システムの定期実行を除く）がテナント上限 `tenant.schedules`（上書きが無ければ 500）に達していると 422（`TENANT_LIMIT_EXCEEDED`、`error.details` は `{ "limitKey", "limit" }`）。更新・削除・手動実行は件数では止めない。決まりは [actions/platform.md §4.3](actions/platform.md#43-テナント上限ソフトリミット)。

**GET /v1/schedules** — 200。呼び出し元が閲覧できるスケジュールだけ（上記）。`input` は含めない。

**GET /v1/schedules/{scheduleId}** — 200。`input` を含む。所属の無いスケジュールは 404、許可の外は 403。

**PATCH /v1/schedules/{scheduleId}** — 200。指定した項目だけ更新する。cron かタイムゾーンを変えると `nextFireAt` を計算し直す。更新後のスケジュールが有効なら発火準備検査を行う。無効にする更新と、無効なスケジュールの更新では行わない。`definitionId` を変えるときは、移し先の定義が未削除で、呼び出し元がその Project でも executor 以上であること（満たさなければ 404 / 403）。版を固定したスケジュール（`definitionVersionId` が null でない）の `definitionId` を別の定義へ変えるときは、同じ本文で `definitionVersion` か `definitionVersionId` を指定する。省略すると 422（`field=definitionVersion`）で、何も保存しない。固定した版は元の定義に属し、移し先では Start できないため持ち越さない。固定を外して latest に戻す指定は無い。版を固定していないスケジュールは、版を省略して定義を変えても latest のまま。`definitionVersion` / `definitionVersionId` は、`definitionId` を省略したときは現在の定義の版として解決する（無い版は 404）。`runAsPrincipalId` を指定したときは、有効・無効にかかわらず有効な ServiceAccount であること（422）。

**DELETE /v1/schedules/{scheduleId}** — 204。論理削除。以降は発火しない。run-as と定義の状態では止めない。

**POST /v1/schedules/{scheduleId}/run** — 201 で `ExecutionResponse`。`X-Idempotency-Key` は任意（印字可能 ASCII）。cron 枠とは別の冪等キー。`nextFireAt` は進めない。`enabled=false` は 422（`field=enabled`）。続けて発火準備検査を行い、満たさなければ実行も `schedule_runs` の記録も作らない。前の実行が残っていても overlap skip は適用しない。

発火（Dispatcher）:

- `enabled` かつ `nextFireAt <= now` の行を claim する（1 回あたり最大 64）。run-as の ServiceAccount をテナント文脈に載せて Start する。
- 成功した実行の Owner（`startedByPrincipalId`）は run-as。作成者ではない。`WorkflowStarted` の `actorKind` は `scheduler`、`actorId` はスケジュール ID。
- 同一 cron 枠の再 poll は 1 実行に畳む。`schedule_runs.outcome` は `started` / `skipped_overlap` / `failed`。
- overlap `skip` で同一スケジュール由来の非終端実行がある枠は Start せず `skipped_overlap` を残し、次枠へ進む。`allow` は前が Running でも Start する。
- 保存枠の次枠もすでに now 以下なら、その枠は Start しない（途中枠は埋めない）。`nextFireAt` は now の次枠。
- ServiceAccount 無効、テナントが Active でない、run-as の `executions.write` が外れている、または実行リソース許可が外れているときは Start しない。`failed` を残し、スケジュールは enabled のまま次枠へ進む。権限不足の `errorCode` は `PERMISSION_DENIED`、許可不足の `errorCode` は `RESOURCE_GRANT_DENIED`。定義が削除済みで Start できないときも、実行は作らず `failed` を残して次枠へ進む。
- 手動実行は `manual=true`、`scheduledFireAt` は null。
- `job_key` がある行は Start しない。実行も work item も増やさない。成功時の `schedule_runs.outcome` は `completed` で、`summary_json` は件数だけを持つ。この run はテナント API に出さない。

資格のない ServiceAccount の作成は §4.1.3。ジョブ作成では発行しない。

Studio の画面は `/schedules`（一覧）、`/schedules/new`（作成）、`/schedules/{scheduleId}`（編集）。

- 画面を使えるのはテナント管理者だけ。run-as の候補を `GET /v1/admin/service-accounts`（管理者専用）から取るため。`executions.write` だけを持つ利用者は HTTP を使う。上記の HTTP の権限と所属の判定はそのまま効くので、テナント管理者でも所属の無い Project の定義のスケジュールは画面に出ない。
- 一覧は `GET /v1/schedules` だけを使い、`input` を出さない。`input` は編集画面で単票を読んだときだけフォームに出す。
- run-as の候補は有効な ServiceAccount で、定義の Project のメンバーには絞らない。所属が足りないときは保存時の 422（`field=runAsPrincipalId`）を run-as の欄（画面の「実行するサービスアカウント」）に出し、Project のメンバーを管理する画面（`/admin/projects`）へのリンクを添える。
- run-as の候補は権限でも絞らない。権限が足りないときは 422（`reason=missingExecutionsWrite`）を同じ欄に出し、サービスアカウントの画面（`/admin/service-accounts`）へのリンクを添える。手動実行の失敗にも同じ文言とリンクを出す。
- タイムゾーンが空のときは送らない（UTC で埋めない）。`queue` と版 UUID は画面に出さない。
- 手動実行は確認後に 1 回だけ送り、無効なスケジュールには出さない。

---

## 4. 共通

### 4.1 ヘッダ

- **Content-Type**: application/json（Body がある場合）
- **Authorization**: `Bearer <JWT>`（ログイン後）。Runtime API（`/v1/definitions` / `/v1/executions` / `/v1/schedules` / `/v1/events` / `/v1/actions`）では Principal 必須。
- **X-Api-Key**: API キー認証。`api_keys`（prefix + hash）照合で Principal を解決する。
- **X-Tenant-Id**: 移行専用。JWT あり時は **`tenant_key` と一致必須**。不一致は **403**（`TENANT_HEADER_MISMATCH`）。Runtime API では単独指定を許可せず **401**。
- **X-Idempotency-Key**: 任意。`POST /v1/executions` では `definitionId + input` を含むリクエストハッシュで冪等キーを分離する（同一キーでも input が異なれば別リクエスト扱い）。

### 4.1.1 認証 API（初版）

**POST /v1/auth/login**

Request:

```json
{
  "tenantKey": "default",
  "username": "user",
  "password": "string"
}
```

- Response: 200 OK、`{ "accessToken", "expiresAt", "tenantId", "tenantKey", "principalId" }`
- 失敗: 401（資格情報不正またはロック中）、403（テナント停止）。`username` は 1〜64 文字。英数字で始まり終わり、途中のみハイフン・アンダースコア・ドット可。違反は 422。
- ログインの `password` は非空白のみ（既存ハッシュ互換。新規・更新時の 8〜128 文字ポリシーは適用しない）
- 同一 `tenantKey` + `username` で、**実在するユーザー**の失敗が 15 分以内に **5 回**に達すると **15 分間**ロックする。ロック中も応答は同じ 401。存在しないユーザーはカウントしない
- 回数は PostgreSQL の共有表に保存する（再起動後も残り、複数 API で共有する）。成功ログインでその主体の記録を削除する。窓外の失敗と期限切れ行は定期削除する。ロック表の読み取り失敗は **5xx**（ログインを通さない）

**GET /v1/auth/me**

- **Authorization** 必須。
- Response: 200 OK、`{ "tenantId", "tenantKey", "principalId", "username", "email", "isTenantAdmin", "permissions" }`（`email` は任意連絡先で null 可）
- `permissions` は所属グループから展開した semantic permission key の昇順配列（§4.1.2.1 と同じ Live 展開）。`isTenantAdmin` が true なら catalog の全キー。Project ロールは含まない（`GET /v1/projects` の `role`）。
- `permissions` は画面の表示制御用。各 API は呼び出し時に改めて評価するため、これを根拠に許可しない。

**PUT /v1/auth/me/password**

- **Authorization** 必須。人間ユーザー JWT のみ（API キーは 401）。
- Request: `{ "currentPassword": "string", "newPassword": "string" }`（`currentPassword` は必須・非空白。`newPassword` は 8〜128 文字・空白なし。記号可。短すぎ・空白は 422）
- 成功: **204**（応答ボディなし）
- 失敗: 現行パスワード不一致・無効ユーザー・非ユーザーはいずれも **401** `UNAUTHORIZED`（区別しない）。テナント停止はログインと同様 **403**
- 確認用パスワードはサーバーへ送らない（UI のみ）
- パスワード更新後も **既存 JWT は期限まで有効**（即時失効しない）
- メールトークンによる「忘れた」再設定は提供しない

### 4.1.3 テナント管理者 API（初版）

いずれも **JWT 必須**かつ **`is_tenant_admin` の Principal のみ**（403 `FORBIDDEN`）。パスプレフィックス: `/v1/admin`。

| メソッド | パス | 概要 |
| --- | --- | --- |
| GET | `/permissions` | 権限カタログ（`permission_definitions`） |
| GET | `/users` | ユーザー一覧 |
| POST | `/users` | ユーザー作成（`username` 1〜64 文字・先頭末尾は英数字、`password` は 8〜128 文字・空白なし（記号可。文字種制限なし）、`email?` 最大 256、`displayName?` は ASCII ラベル最大 256、`isTenantAdmin`, `groupIds?`） |
| PATCH | `/users/{userId}` | 有効化/無効化・管理者フラグ（`isActive?`, `isTenantAdmin?`）。パスワードは含めない |
| PUT | `/users/{userId}/password` | パスワード上書き（`newPassword` は 8〜128 文字・空白なし。記号可。現行パスワード不要。無効ユーザーも可。対象なし 404。成功 204） |
| GET | `/groups` | グループ一覧 |
| POST | `/groups` | グループ作成（`name` は ASCII ラベル最大 128） |
| GET | `/groups/{groupId}` | グループ詳細（メンバー・権限キー・`serviceAccountIds`） |
| PUT | `/groups/{groupId}/members` | メンバー置換（`userIds`） |
| PUT | `/groups/{groupId}/permissions` | 権限置換（`permissionKeys`。`tenant.admin` は不可） |
| GET | `/api-keys` | API キー一覧（平文なし。`keyPrefix` / `allowedScopes` / `expiresAt` / `lastUsedAt`） |
| POST | `/api-keys` | API キー発行（`name` は ASCII ラベル最大 128, `allowedScopes`, `expiresAt?`）。`allowedScopes` は catalog の assignable key（`tenant.admin` 除外。`modules.reload` / `modules.read` を含む）。応答の `plainKey` は **一度だけ** |
| DELETE | `/api-keys/{apiKeyId}` | API キー失効（紐づく Principal を無効化） |
| GET | `/modules` | Action Module の load catalog 一覧（`AdminModuleListItemDto[]`）。テナント管理者 JWT **または** `modules.read` |
| GET | `/service-accounts` | ServiceAccount 一覧（平文キーなし。`hasApiKey`） |
| POST | `/service-accounts` | 資格のない ServiceAccount 作成（`name` は ASCII ラベル最大 128、`groupIds` は 1 件以上）。API キーは発行しない。201 |
| GET | `/service-accounts/{serviceAccountId}` | ServiceAccount 詳細 |
| PATCH | `/service-accounts/{serviceAccountId}` | `isActive?` / `displayName?` / `groupIds?`（指定時は 1 件以上の置換）。無効化すると Principal が inactive。紐づくスケジュールは自動では止めない |
| GET | `/projects` | テナント内の全 Project。未所属の `role` は null。定義の閲覧は開かない |
| GET | `/users/{userId}/resource-grants` | User の実行リソース許可（`projectIds` / `definitionIds`） |
| PUT | `/users/{userId}/resource-grants` | User の実行リソース許可を置換 |
| GET | `/service-accounts/{serviceAccountId}/resource-grants` | ServiceAccount の実行リソース許可 |
| PUT | `/service-accounts/{serviceAccountId}/resource-grants` | ServiceAccount の実行リソース許可を置換 |
| GET | `/notification-smtp` | 自テナントの通知 SMTP。`configured`、`host`、`port`、`user`、`defaultFrom`、`passwordConfigured`。パスワードは項目ごと返さない。未設定は 200 で `configured=false`、接続項目は null |
| PUT | `/notification-smtp` | 自テナントの通知 SMTP を全体置換（`host` 1〜255、`port` 1〜65535、`user?` 最大 256、`password?`、`defaultFrom?` 最大 256）。ユーザーが空ならパスワードも空。ユーザーがあるときパスワードは UTF-8 で 1〜1024 バイト。成功は GET と同じ形。契約外は **422**（`VALIDATION_ERROR`）。パスワードは応答に出ない |
| DELETE | `/notification-smtp` | 自テナントの通知 SMTP を削除。行が無くても **204** |
| GET | `/action-bindings` | 自テナントの変数とシークレット。`name`、`kind`（`variable` / `secret`）、`allowedActionIds`、`updatedAt`。変数だけ `value`。シークレットは `valueConfigured: true` で `value` は出さない |
| POST | `/action-bindings` | 作成（`name`、`kind`、`value`、`allowedActionIds`）。名前はテナント内で一意。許可 actionId は canonical 形式で 1〜8 個。値は空白のみ不可、UTF-8 で 1〜4096 バイト。合計 64 件まで。成功は GET の 1 要素。契約外と名前の重複は **422**（`VALIDATION_ERROR`）。値はエラーに出さない |
| PUT | `/action-bindings/{name}` | 許可一覧を全体置換。変数は `value` 必須。シークレットは `value` を省略すると暗号文を維持し、送ると置換する。名前と種別の変更は **422**。行が無いときも **422** |
| DELETE | `/action-bindings/{name}` | 行を削除。行が無くても **204** |
| GET | `/audit-records` | 自テナントの監査記録を `seq` の降順にページング一覧（`PagedResult`）。`limit` 必須（1〜500）、`offset`。絞り込みは `operation`（繰り返しで複数、どれかに一致）、`actorId`、`targetKind`、`targetId`、`projectId`、`correlationId`、`occurredFrom`（含む）/ `occurredTo`（含まない）。条件は AND。下の「監査記録の一覧」 |

Studio の `/admin/notification-smtp`（画面名は「通知メールの設定」）は、通知 SMTP の GET / PUT / DELETE で全体置換と削除を行う。パスワードは画面の初期値にも保存後の再表示にも出さない。未入力のパスワードで前回値は残さない。疎通確認の操作は無い。

Studio の `/admin/service-accounts` は、ServiceAccount の一覧・作成・詳細の部分更新を行う。作成は `name` と `groupIds` だけを送り、API キーの入力は置かない。詳細の `PATCH` は変えた項目だけを送り、空の `groupIds` は送らない。止めるときは無効化する（紐づくスケジュールは自動では止まらない）。削除の操作は無い（API にも無い）。API キーの発行と失効は `/admin/api-keys` で行う。

Studio の `/admin/users/{userId}/resource-grants` と `/admin/service-accounts/{serviceAccountId}/resource-grants` は、実行リソース許可の GET と PUT で両種別をまとめて置換する（画面名は「操作できる定義」）。入口はユーザー一覧の各行とサービスアカウントの詳細である。保存は常に `projectIds` と `definitionIds` の両方を送り、project 32 件・定義 128 件を超える選択は送らない。付いていた種別を空にするときは、所属の範囲で追加制限が無くなることを確認してから送る。

- **project**: 候補は `GET /v1/admin/projects`（テナント内の全 Project）で、名前で追加・解除する。付与先 Principal の所属では絞らない。executor 以上で所属していない project は保存時の **422** で分かり、既存の許可は残る。
- **定義**: 候補は `GET /v1/definitions` の 1 ページ（最大 500 件、名前順）で、Project ごとにまとめて選ぶ。一覧は操作する管理者自身の所属と許可で絞られるため、管理者が所属していない Project の定義は候補に出ない。500 件を超えるときは候補が欠けていることを画面に出す。
- **候補に無い付与済み ID**: GUID のまま表示し、保存の本文から落とさない。候補を読めないときは保存させない。
- project と定義の両方を付けると、両方を満たす定義だけが許可される。選んだ project の外にある定義には画面で注意を出すが、送信は止めない。

**監査記録の一覧（`GET /v1/admin/audit-records`）:**

- 各要素は `auditRecordId`、`seq`、`occurredAt`（UTC）、`actorKind`、`actorId`、`actorDisplayName`、`correlationId`、`operation`、`targetKind`、`targetId`、`targetDisplayName`、`projectId`、`payload`、`schemaVersion`。項目の意味は [platform/audit-trail.md](platform/audit-trail.md) §4。
- `actorDisplayName` は**読んだ時点**の操作者の名前。`user` と `service_account` は Principal の表示名（削除・無効でも返す）、`scheduler` は定期実行の名前。見つからないときと、それ以外の種類では null。
- `targetDisplayName` は**読んだ時点**の対象の名前。対象の種類ごとの ID（`user` はユーザー ID、`service_account` は ServiceAccount ID で、Principal ID ではない）から、ユーザー・グループ・API キー・サービスアカウント・アクションバインディング・Project・定期実行・定義の名前を引く。対象が消えたとき、`notification_smtp`、`targetId` が無いときは null。
- `payload` は保存した JSON をそのまま返す（文字列に包まない）。秘密は書くときに除いている。
- `operation` は閉じた一覧（audit-trail.md §4.3）の値だけを受ける。一覧に無い値、`limit` の欠落・範囲外、負の `offset`、列の最大長（`actorId` / `targetId` / `correlationId` 256、`targetKind` 64）を超える値、`Z` かオフセットの無い日時、`occurredFrom` が `occurredTo` 以上のときは **422**（`VALIDATION_ERROR`）。
- 他テナントの ID で絞っても他テナントの記録は返らない（0 件）。テナントはクエリで受けない。
- 並びは `seq` の降順だけ。`seq` はコミット順と一致しないため、同時に書かれた記録がページの境目で一瞬欠けることがある。
- 読み取りは監査しない（一覧を読んでも監査記録は増えない）。

Studio の `/admin/audit-records`（画面名は「監査記録」）は、この一覧を読む。条件とページは URL のクエリに写す。操作は画面では 1 つを選ぶ。操作者はユーザーとサービスアカウントの名前から選ぶ（`GET /v1/admin/users` と `/service-accounts` の Principal ID）。一覧は操作者の種類・名前・ID と、対象の種類・名前・ID を出し、各 ID の横のボタンでその操作者・対象に絞る。1 件の詳細は行の下に開き、`payload` の `changes` を項目ごとの前後、`changedFields` を値を残さない項目の名前、それ以外を JSON で出す。

管理者パスワード更新の成功も **204**（応答ボディなし）。平文・ハッシュはログに出さない。更新後も **既存 JWT は期限まで有効**。

**実行リソース許可の置換:** 本文は `{ "projectIds": [], "definitionIds": [] }`。両方必須。省略は **422**（`VALIDATION_ERROR`）。空配列はその種別の行を消す。重複 ID は 1 件に畳む。空 GUID は **422**。他テナントの主体・project・定義、および未知 ID は **404**。付与先の Principal が executor 以上で所属していない project や、その project に属する定義は **422** で、既存の許可は残る。操作する管理者自身の所属は問わない。1 Principal あたり project 32 件、definition 128 件まで。超過は **422**。この件数は既定で、テナント上限（`principal.grants.projects`、`principal.grants.definitions`）の上書きがあるテナントはその件数で数える（[actions/platform.md §4.3](actions/platform.md#43-テナント上限ソフトリミット)）。上限を下げても保存済みの許可は消さない。評価の意味は [security-runtime.md](platform/security-runtime.md)。閲覧・開始・再開・取消がこの集合を見る。

JWT クレーム: `tenant_id`（内部 UUID）、`tenant_key`、`principal_id` / `sub`。詳細は `docs/specifications/platform/security-runtime.md`。

### 4.1.4 内部向け Module API（運用）

テナント管理者 JWT、またはスコープ **`modules.reload`** の API キー（403 `PERMISSION_DENIED` / `FORBIDDEN`）。HTTP からの module 配置は想定しない（filesystem 信頼境界）。reload は **CLI install 後の明示反映**用。

| メソッド | パス | 概要 |
| --- | --- | --- |
| POST | `/internal/modules/reload` | `ModuleHost` へ discover / load を再実行（204） |

reload が読むのは、呼び出し元テナントのディレクトリ（`{modulesRoot}/{tenantKey}/`）にある Module である。全体で共有するリモートの取得元（OCI・S3・Git）は、起動時と同じく default テナントのものとして扱い、default テナントが呼んだときだけ読む。ほかのテナントが呼んでも 204 を返すが、リモートの Module の所有テナントとロードの記録は変わらない。`Statevia:Modules:OwnerTenantId` を設定した構成でも、リモートを読むのは default テナントが呼んだときだけである。

Response（`GET /v1/admin/modules` の 1 件。呼び出し元テナントの Module に限る）: `moduleId`, `name`, `version`, `status`, `sha256`, `sourceLabel?`, `loadedAtUtc`, `message?`。`sha256` は Module の全ファイル（署名ファイルとファイル一覧を除く）のパスと SHA-256 から計算した値で、どのファイルが変わっても変わる。ファイルを読めなかったときは空文字。サーバーのファイル配置（modules ルートや Module ディレクトリの絶対パス）は返さない。`message` はロード結果ごとの固定の文で、例外の本文やパスを含まない（失敗は `Failed to load module assembly ({例外の型名})`、`module.yaml` の違反は `module.yaml was rejected ({理由の種類})` など）。絶対パスと例外は Service API のログに残る。`sourceLabel` は取得元 Source を示し、filesystem 由来は `filesystem`、OCI・S3・Git 由来は各 Source の参照のラベル（OCI は `oci:{registry}/{repository}:{reference}`）。`CompositeModuleSource` が複数 Source を集約する。省略は Source がラベルを付けなかったときだけ。

Studio の `/admin/modules`（画面名は「アクションモジュール」）は、この一覧の全項目を読み取りで出す。画面を使えるのはテナント管理者だけで、`modules.read` だけを持つ利用者は HTTP を使う。画面は reload しない（`POST /internal/modules/reload` のボタンは無く、「一覧を読み直す」は GET を取り直すだけ）。reload は CLI の `statevia module install` のあとに行う。

### 4.1.2 Runtime API の認証要件

- **保護対象（Middleware で Principal 必須）**: `/v1/definitions`、`/v1/executions`、`/v1/projects`、`/v1/schedules`、`/v1/events`、`/v1/event-subscriptions`、`/v1/graphs`、`/v1/actions`、`/v1/admin`、`/internal/modules`、`/v1/auth/me` 配下。
- **必須**: Principal が解決済みであること（JWT または `X-Api-Key`）。
- **拒否**: `X-Tenant-Id` のみ（Bearer / API キーなし）は **401**（`UNAUTHORIZED`）。
- **拒否**: 検証に失敗した Bearer トークンは Principal を解決しない。署名・発行者・対象者・有効期限の不一致に加え、ヘッダやペイロードが読めない形の崩れたトークンも同じ扱いで、API キーも無ければ **401**（`UNAUTHORIZED`）。500 にはしない。
- **除外パス**: `/v1/auth/login`、`/v1/health`、`/swagger/*`、`/scalar/*`。
- **JWT 署名鍵**: Service API のみ。Production / Staging では開発既定値および 32 文字未満の `Auth:Jwt:SigningKey` で起動しない（[environment-variables.md](../reference/environment-variables.md)）。Development の開発既定値は可。ログに鍵値は出さない。専用 Worker / Scheduler は JWT を発行せず、この検証の対象外。

### 4.1.2.1 Runtime API の global permission 認可

Principal 解決後、サービス層で **semantic permission key** を評価する（project 認可 `project_accesses` と併用）。

| 操作 | permission key |
| --- | --- |
| GET `/v1/definitions*`、`/v1/graphs/*`、`/v1/definitions/schema/nodes`、`/v1/actions/schema*` | `definitions.read` |
| POST/PUT `/v1/definitions`、`POST /v1/definitions/validate` | `definitions.write` |
| POST `/v1/projects` | `projects.create` |
| GET `/v1/executions*`（一覧・詳細・graph・waits・state・events・stream）、GET `/v1/schedules*`、GET `/v1/event-subscriptions` | `executions.read` |
| POST start / cancel / publish / resume、**`POST /v1/events`**、スケジュールの作成・更新・削除・手動実行 | `executions.write` |

- **JWT**: グループ権限を Live 展開（`ExpandPrincipalPermissionKeysAsync`）。`is_tenant_admin` は全 catalog key を持つ。
- **API キー**: `effective = 展開許可 ∩ allowed_scopes` の交差結果のみ（`ITenantContext.EffectivePermissionKeys`）。
- **不足時**: **403**（`PERMISSION_DENIED`）。

### 4.2 JSON 命名ポリシー（実装準拠）

- Service API が返す JSON は原則 **camelCase** を採用する。
- `GET /v1/executions/{executionId}/graph`（ExecutionGraph JSON）と、定義コンパイル由来のデバッグ JSON（`compiledJson`）は camelCase で統一済み。

### 4.3 ステータスコード

| 状況               | HTTP |
| ------------------ | ---- |
| 成功（作成）       | 201  |
| 成功（取得・一覧） | 200  |
| 成功（No Content） | 204  |
| 入力不正           | 422（`error.code = VALIDATION_ERROR`。`error.details` は field/message 配列を標準とする） |
| 存在しない         | 404  |
| 冪等キー再利用（別リクエスト本文） | 409 。`error.code` は `IDEMPOTENCY_KEY_CONFLICT`（`POST /v1/executions` のみ） |
| コマンド適用不可（例: Engine に実行が無い） | 422 。`ArgumentException` / `ApiValidationException` がマッピングされる（`ApiValidationException` は `details` 付き） |
| 認証失敗・資格情報不正 | 401 。`error.code` は `UNAUTHORIZED` 等 |
| テナント停止・ヘッダ不一致 | 403 。`TENANT_SUSPENDED` / `TENANT_ARCHIVED` / `TENANT_HEADER_MISMATCH` |
| 権限不足 | 403 。`PERMISSION_DENIED` |

### 4.4 検証レイヤー分担

| レイヤー | 責務 | 代表例 |
| --- | --- | --- |
| Data Annotations + `[ApiController]` | **形式検証**（必須・範囲・空白のみ拒否・UTF-8 バイト上限）。失敗時はアクション未実行で 422 | `limit` 1–500、`name` 非空白、`LoginRequest` |
| サービス層 | **ドメイン検証**（YAML コンパイル、Engine 不在、slug 競合等） | `ApiValidationException` → `ApiExceptionFilter` |
| ミドルウェア | 認証・テナント境界 | JWT / API キー、`X-Tenant-Id` |

ModelState 由来の 422 `error.details` 標準形状:

```json
[
  { "field": "name", "message": "Definition name is required." },
  { "field": "yaml", "message": "Definition YAML is required." }
]
```

調べ物: [error-codes.md](../reference/error-codes.md) · [permission-keys.md](../reference/permission-keys.md)

---

## 5. UI からのアクセス

UI は `/api/core/*` 経由で Service API にプロキシする。  
例: `/api/core/executions/xxx` → Service API の `/v1/executions/xxx`（route のマッピングは UI 側で実施）。
