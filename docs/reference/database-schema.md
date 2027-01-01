# スキーマ定義

| 項目 | 値 |
| --- | --- |
| 種別 | Reference |
| Version | 1.42 |
| 更新日 | 2027-01-01 |

**Version 1.42（2027-01-01）**: `executions` に `graph_hash` を足した（マイグレーション `AddExecutionGraphHash`）。Checkpoint の形式の版は 4 になった（ノードの `attempt` を `occurrence` に改名）。

**Version 1.41（2027-01-01）**: `execution_graph_snapshots.owner_generation` を消した（マイグレーション `DropGraphSnapshotOwnerGeneration`）。グラフは保存済みの Checkpoint だけから作り、書くかは保存の連番だけで決める。

**Version 1.40（2026-12-31）**: `execution_runtime_checkpoints` に `restore_count` を足し、`checkpoint_seq` を Engine が付けた番号に合わせた（マイグレーション `AlignCheckpointSeqWithEngine`）。`executions.restart_lost` を削除した（マイグレーション `DropExecutionRestartLost`）。

**Version 1.39（2026-12-31）**: `command_dedup` に `expires_at` の索引を足した（マイグレーション `AddCommandDedupExpiresAtIndex`）。期限切れの記録を定期的に消すようにした。列は変えていない。

**Version 1.38（2026-12-31）**: `command_dedup` に `idempotency_key` の索引を足した（マイグレーション `AddCommandDedupIdempotencyKeyIndex`）。同じ表に、実行の中の Action（`workflow.invoke`・`event.publish`）の冪等キーも記録する。列は変えていない。

**Version 1.37（2026-12-22）**: 書き手も読み手も無くなった `execution_cursors` を削除した（マイグレーション `DropExecutionCursors`）。Down は空のテーブルを作り直すだけ。古い版の Service API・Worker が残っているうちに当てない。

**Version 1.36（2026-12-21）**: `execution_waits` を Checkpoint の待機から作るようにした。`execution_cursors` への書き込みをやめた。終端でない実行の `execution_runtime_checkpoints` の行は消さない。列は変えていない。

**Version 1.35（2026-12-20）**: `execution_graph_snapshots.projected_seq`・`owner_generation` を書くようにした。列は変えていない。

**Version 1.34（2026-12-20）**: 投影の遅れと、グラフを書いた持ち主を見分ける列を足した。`execution_runtime_checkpoints.checkpoint_seq`（保存の連番）と、`execution_graph_snapshots.projected_seq`・`owner_generation`（マイグレーション `AddProjectionSequenceColumns`）。保存の連番は Checkpoint の中身を保存するたびに 1 増える。グラフの 2 列はまだ書かない（既定値 0 のまま）。

**Version 1.33（2026-12-19）**: `execution_runtime_checkpoints` の行の寿命を書いた。終端の実行の所有を手放すときは行を消す。修正の前に終端の実行に残った、持ち主の無い行を 1 回だけ消した（マイグレーション `DeleteTerminalExecutionCheckpoints`）。スキーマとインデックスの変更は無い。

**Version 1.32（2026-12-08）**: `tenant_limit_overrides` のキーに、テナント内の作成件数の 3 つ（`tenant.projects`、`tenant.definitions`、`tenant.schedules`）が加わった。件数は作成のたびに `projects`・`definitions`・`schedules` を数える。スキーマとインデックスの変更は無い。

**Version 1.31（2026-12-07）**: `tenant_limit_overrides` を読み書きする処理を書いた。書くのはブートストラップ CLI の `limit set` / `limit unset` だけで、Service API・Worker・Scheduler は 30 秒ごとに全テナント分を読む。スキーマの変更は無い。

**Version 1.30（2026-12-06）**: テナント上限（ソフトリミット）のテナント上書き `tenant_limit_overrides` を追加した（マイグレーション `AddTenantLimitOverrides`）。読み書きする処理はまだ無い。

**Version 1.29（2026-12-04）**: 管理操作の監査記録 `audit_records` を追加した（マイグレーション `AddAuditRecords`）。`execution_work_items` に受理したときの Actor と相関 ID の列を足した（`AddExecutionWorkItemAuditOrigin`）。`event_store` の Actor と相関 ID の説明を実装に合わせた。

**Version 1.28（2026-12-04）**: 書き込みの無かった監査用テーブル `execution_events` を削除した（マイグレーション `DropExecutionEvents`）。実行の監査イベントの正本は `event_store`。

**Version 1.27（2026-11-14）**: `executions` に `(tenant_id, started_at)` と `(definition_id, started_at)` の索引を足した（マイグレーション `AddExecutionStartedAtIndexes`）。FK 用の `IX_executions_tenant_id` は `(tenant_id, started_at)` に置き換わる。

**Version 1.26（2026-11-10）**: `permission_definitions.permission_key` の例を、実装の形式（`executions.read`）に直した。

**Version 1.25（2026-10-25）**: `projects.tenant_id` と `project_accesses.principal_id`。`visibility` とオーナー一括 Admin は現行スキーマに無い。`principal_resource_grants` は閲覧・開始・再開・取消に使う。

**Version 1.24（2026-09-29）**: `schedules.job_key` と `schedule_runs.summary_json` を追加。点検行は定義と run-as を持たない。`schedule_runs.outcome` に `completed` を追加。

**Version 1.23（2026-09-29）**: `principal_resource_grants` を追加（User / ServiceAccount の Start 用オプトイン）。

**Version 1.22（2026-09-27）**: `schedules` / `schedule_runs` を追加（定期実行。定義 YAML には埋め込まない）。

**Version 1.21（2026-09-02）**: `login_failure_locks` / `login_failure_attempts` を追加（ログイン失敗ロック。JWT 前の tenant_key 点取得。QueryFilter なし）。

**Version 1.20（2026-08-18）**: `users.username` を varchar(64)（英数字・ハイフン・アンダースコア・ドット）、`users.email` を varchar(256) に制限。

**Version 1.19（2026-08-17）**: `users.username` を追加（ログイン識別子、テナント内一意）。`email` は任意連絡先（NULL 可、非 NULL のみテナント内一意）。

**Version 1.18（2026-08-10）**: `execution_branches.fork_node_id` の役割を明確化（並列エピソードの相関キー。定義名／Join `nodeId` ではない）。

**Version 1.17（2026-08-07）**: `execution_branches` に `states_json` / `vars_json` を追加（Join 後の親 Context マージ用）。

**Version 1.16（2026-08-06）**: `execution_branches` 追加（Hosted Fork 物理子の親子リンク正本。`fork_node_id` は実行ノード ID、`join_state` / `branch_state` は定義の状態名空間）。

**Version 1.7（2026-05-27）**: `execution_cursors` / `execution_waits` 追加（operational projection / EventWait durable wait）。

**Version 1.15（2026-08-03）**: `execution_runtime_checkpoints` に所有・fencing 列（`owner_worker_id` / `lease_until` / `owner_generation`）。`execution_work_items.kind` を Start / Resume / Cancel に統一（TimerFire 廃止。Delay は Resume event）。

**Version 1.14（2026-08-01）**: `execution_wait_subscriptions` 子テーブルを追加。`execution_waits` から `correlation_key` / `topic` を削除（購読は子行の厳密一致）。

**Version 1.13（2026-07-31）**: DelayWait の Resume イベント名を `statevia.event.delay.completed` に固定（`ExecutionWaitEventNames.DelayCompleted`）。プラットフォーム予約名前空間は `statevia.event.*`。

**Version 1.12（2026-07-30）**: `execution_runtime_checkpoints` を追記（再開可能なランタイム状態の文書ストア。Application 契約は `IExecutionCheckpointStore` / `ExecutionCheckpointDocument`）。

**Version 1.11（2026-07-30）**: `execution_work_items`（lease 付き永続ワークキュー）を追加。`execution_waits` に `correlation_key` / `topic` を追加（1.14 で子テーブルへ移行）。

**Version 1.10（2026-07-29）**: `execution_waits` — `resume_token` 削除、`allowed_events jsonb` 追加（1 Wait = 1 行。Resume 削除キーは `node_id`）。

**Version 1.9（2026-07-08）**: `definitions.deleted_at`（catalog 論理削除）と `UNIQUE(project_id, slug) WHERE deleted_at IS NULL` を追記。HTTP 契約は [`specifications/api-http.md`](../specifications/api-http.md) §2.1.2〜2.1.3 を参照。

**Version 1.5（2026-05-25）**: `projects.is_public` を削除。discoverability は `visibility` のみ（公開カタログ API 未着手のため占位カラムを整理）。

**Version 1.4（2026-05-25）**: `projects` / `project_accesses` を追記。`definitions.project_id` を NOT NULL 化し `UNIQUE(project_id, slug)` に変更。project 認可 truth と discoverability（`visibility`）の分離を明記。HTTP 契約は [`specifications/api-http.md`](../specifications/api-http.md) §1.1 を参照。

**Version 1.3（2026-05-21）**: ランタイムセキュリティ境界（`tenants` / `principals` / `users` / `groups` / `api_keys` 等）を追記。Platform テーブルの PK は `<table>.<entity>_id` 命名（例: `tenants.tenant_id`, `users.user_id`）。詳細は [`security-runtime.md`](../specifications/platform/security-runtime.md) を参照。

**Version 1.2（2026-05-20）**: immutable 定義版（`definitions` / `definition_versions`）と `executions.definition_version_id` を追記。`command_dedup` / `event_delivery_dedup` を一覧に含める。truth / projection の役割分担を明記。HTTP 契約は [`specifications/api-http.md`](../specifications/api-http.md) §1.1 を参照。

**Version 1.1（2026-05-05）**: `workflow_definitions` に `tenant_id`・`updated_at` を追記（EF マイグレーション実装に準拠）。

---

Service API（C#）の EF Core マイグレーションで管理する PostgreSQL スキーマ。  
実装: `dotnet/infrastructure/Statevia.Infrastructure.Persistence/` および `Migrations/`。

**書き込み経路（2026-05-20 時点）:** 定義の新規作成・publish は **`definitions` + `definition_versions` のみ**。`workflow_definitions` は移行期のレガシーテーブル（バックフィル元）として残存し、**新規 INSERT は行わない**。

**テナント識別子（2026-05-21 以降）:**

| 識別子 | 型 | 用途 |
| --- | --- | --- |
| `tenants.tenant_id` | uuid | 内部 FK・JWT クレーム `tenant_id`・セキュリティ系テーブルの `tenant_id` FK |
| `tenant_key` | varchar(64) | SDK / CLI / `X-Tenant-Id`（HTTP 契約）。実行系 FK には使わない。ログイン失敗ロックは JWT 前のためこのキーで点取得する |

実行系テーブル（`definitions` / `executions` / `event_delivery_dedup` / レガシー `workflow_definitions`）の `tenant_id` は **`uuid` + FK → `tenants.tenant_id`**（マイグレーション `ExecutionTenantIdUuidFk`）。

---

## 1. テーブル一覧

| テーブル | 空間 | 役割 |
| --- | --- | --- |
| display_ids | 横断 | 表示用 ID（10 桁）⇔ UUID の対応（definition / execution 共通） |
| projects | KnowledgeSpace | テナント内で定義を束ねる project |
| project_accesses | KnowledgeSpace | **Principal 所属の認可 truth**（`reader` / `executor` / `publisher` / `admin`） |
| definitions | KnowledgeSpace | 論理定義メタ（slug・最新版番号の投影） |
| definition_versions | KnowledgeSpace | **immutable 定義版の truth**（YAML + compiled JSON） |
| workflow_definitions | （レガシー） | 旧 mutable 定義（移行前データ。参照専用） |
| executions | ExecutionSpace | 実行インスタンスの projection（状態・版固定・キャンセル要求） |
| event_store | ExecutionSpace | イベントソース（append-only、execution 単位で seq 付与） |
| execution_graph_snapshots | ExecutionSpace | 実行グラフのスナップショット（projection） |
| execution_waits | ExecutionSpace | durable wait（EventWait / CallbackWait / DelayWait）の永続化 |
| execution_wait_subscriptions | ExecutionSpace | Wait の subscribe 購読行（topic / correlation 厳密一致） |
| execution_branches | ExecutionSpace | Fork 物理子の親子リンク正本（親 Join 集約用） |
| execution_runtime_checkpoints | ExecutionSpace | 再開可能なランタイム状態の文書ストア（現行 Postgres 物理テーブル。契約は `IExecutionCheckpointStore`）。Worker 所有・fencing 列を含む |
| execution_work_items | ExecutionSpace | Start / Resume / Cancel を配送する lease 付き耐久キュー |
| schedules | ExecutionSpace | 定義の定期 Start と、テナント API に出さない点検行。論理削除あり |
| schedule_runs | ExecutionSpace | 枠または手動実行の結果（started / skipped_overlap / failed / completed） |
| command_dedup | 信頼性 | コマンド冪等（Start 等の `X-Idempotency-Key`）と、実行の中の Action（子の開始・`event.publish`）の重複の抑止 |
| event_delivery_dedup | 信頼性 | イベント配送冪等（Publish / Cancel の client event id） |
| tenants | Platform | テナントの truth（内部 UUID・外部 `tenant_key`・ライフサイクル） |
| permission_definitions | Platform | グローバル権限定義（キー・表示ラベル） |
| principals | Platform | 実行主体（User / ServiceAccount / System の共通行） |
| principal_resource_grants | Platform | User / ServiceAccount の Start 用オプトイン（project / definition） |
| users | Platform | 人間ユーザー（ユーザー名・任意メール・パスワードハッシュ・管理者フラグ） |
| user_principals | Platform | User ↔ Principal の 1:1 対応 |
| groups | Platform | テナント内グループ（権限付与の単位） |
| group_permissions | Platform | グループに付与された権限キー |
| user_group_members | Platform | ユーザーとグループの所属 |
| service_accounts | Platform | サービスアカウント（Principal への subtype 行） |
| api_keys | Platform | API キー（平文は保存せず prefix + hash） |
| login_failure_locks | Platform | ログイン失敗ロック（テナントキー＋ユーザー名。`locked_until` が null なら未ロック） |
| login_failure_attempts | Platform | 窓内のログイン失敗時刻（親行は `login_failure_locks`。CASCADE DELETE） |
| audit_records | Platform | 管理操作の監査記録（append-only。業務の変更と同じトランザクションで書く） |
| tenant_limit_overrides | Platform | テナント上限（ソフトリミット）のテナント上書き。上書きのあるキーだけを持つ |

### 1.1 truth / projection（定義・実行）

| 対象 | 役割 |
| --- | --- |
| `definition_versions` + `UNIQUE(definition_id, version)` | 定義版の **truth** |
| `definitions.latest_version` | **投影**（非権威） |
| `project_accesses` | project 認可の **truth**（呼び出し元 Principal の `reader` / `executor` / `publisher` / `admin`） |
| `executions.definition_version_id` | 開始時に固定した版（execution correctness） |
| `event_store` / `execution_graph_snapshots` | 実行履歴・グラフの durable 正（既存方針） |
| `execution_waits` | **durable wait** のみ（初版: EventWait）。実行の記録。Checkpoint の待機から作る |

### 1.2 Platform テーブルと QueryFilter

| 対象 | 役割 |
| --- | --- |
| `tenants` | テナントの **truth**（`lifecycle` は `LifecycleTransitionPolicy` で遷移制御） |
| `principals` | Actor 行の **truth**（論理削除は `deleted_at` / `is_active`） |
| `principal_resource_grants` | 閲覧・開始・再開・取消のオプトイン許可。種別が空ならその種別の追加制限なし。resource への物理 FK は無い |
| 実行系 `tenant_id` uuid | **`tenants.tenant_id` FK**（HasQueryFilter は内部 UUID で fail-closed） |
| セキュリティ系 `tenant_id` uuid | **`tenants.tenant_id` 参照**（HasQueryFilter は内部 UUID で一致） |
| `IgnoreQueryFilters()` | **`IPlatformDataAccess`（Platform 専用層）のみ**許容 |
| `login_failure_locks` / `login_failure_attempts` | ログイン失敗ロック。JWT 前の `tenant_key` 点取得。**HasQueryFilter なし** |
| `audit_records` | 管理操作の監査記録の **truth**。HasQueryFilter でテナントを絞る。UPDATE / DELETE / TRUNCATE はトリガーで拒否 |
| `tenant_limit_overrides` | テナント上限のテナント上書きの **truth**。HasQueryFilter でテナントを絞る |

---

## 2. テーブル定義

### 2.1 display_ids

表示用 ID（英数字 10 桁）と UUID の対応。kind で definition / execution を区別。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| kind | varchar(32) | PK, NOT NULL | `definition` または `execution` |
| resource_id | uuid | PK, NOT NULL | 実体の UUID（definition_id / execution_id） |
| display_id | varchar(10) | NOT NULL, UNIQUE | 表示・URL 用の短い ID |
| created_at | timestamptz | NOT NULL | 作成日時 |

### 2.2 projects

定義の所属単位。現在テナントの中だけ。定義作成は `projectId` 必須で、省略時に `default` へは落とさない。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| project_id | uuid | PK, NOT NULL | project の一意識別子 |
| tenant_id | uuid | FK → tenants, NOT NULL | 所属テナント（内部 UUID） |
| slug | varchar(128) | NOT NULL | テナント内 slug |
| display_name | varchar(256) | NOT NULL | 表示名 |
| description | text | NULL | 説明（任意） |
| created_at | timestamptz | NOT NULL | 作成日時 |

**インデックス:** `UNIQUE(tenant_id, slug)`

### 2.3 project_accesses

project の **認可 truth**。付与先は同一テナントの Principal。行が無い Principal は未所属。オーナー一括の Admin は無い。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| project_id | uuid | PK, FK → projects, NOT NULL | 対象 project |
| principal_id | uuid | PK, FK → principals, NOT NULL | 付与先 Principal |
| role | varchar(32) | NOT NULL | `reader` / `executor` / `publisher` / `admin` |
| created_at | timestamptz | NOT NULL | 付与日時 |

**インデックス:** `PRIMARY KEY (project_id, principal_id)`

**role の意味（昇順 = 権限強度）:**

| role | 許可操作（概要） |
| --- | --- |
| reader | 定義と実行の取得・一覧 |
| executor | reader + 実行 Start |
| publisher | executor + 定義の作成と publish |
| admin | publisher + Project の PATCH とメンバー管理 |

### 2.4 definitions

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| definition_id | uuid | PK, NOT NULL | 定義の一意識別子 |
| tenant_id | uuid | FK → tenants, NOT NULL | オーナーテナント（内部 UUID） |
| project_id | uuid | FK → projects, NOT NULL | 所属 project |
| slug | varchar(128) | NOT NULL | project 内 slug |
| name | varchar(512) | NOT NULL | 表示名（API の `name`） |
| latest_version | int | NOT NULL | 最新版番号（**投影**。truth は `definition_versions`） |
| created_at | timestamptz | NOT NULL | 作成日時 |
| updated_at | timestamptz | NOT NULL | 最終 publish 日時 |
| deleted_at | timestamptz | NULL | catalog 論理削除日時（UTC）。NULL = Active |

**インデックス:** `UNIQUE(project_id, slug) WHERE deleted_at IS NULL`（restore 時 slug 競合の最終防衛）

**認可:** 取得・publish は呼び出し元 Principal の `project_accesses` で評価する。`definitions` は現在テナントの HasQueryFilter。

### 2.5 definition_versions

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| definition_version_id | uuid | PK, NOT NULL | 版行の一意識別子 |
| definition_id | uuid | FK → definitions, NOT NULL | 親定義 |
| version | int | NOT NULL | 版番号（定義内で 1 始まり） |
| source_yaml | text | NOT NULL | 当該版の YAML（immutable） |
| compiled_json | text | NOT NULL | 当該版のコンパイル済み JSON（Engine 投入の正） |
| created_at | timestamptz | NOT NULL | 版作成日時 |

**インデックス:** `UNIQUE(definition_id, version)`

**publish 順序:** 同一 DB トランザクション内で **version INSERT → `definitions.latest_version` 更新**（投影逆転禁止）。

### 2.6 workflow_definitions（レガシー）

移行前の mutable 定義。`AddDefinitionVersions` マイグレーションで `definitions` / `definition_versions`（version=1）へバックフィル済み。**新規書き込み対象外。**

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| definition_id | uuid | PK, NOT NULL | 定義の一意識別子 |
| tenant_id | uuid | FK → tenants, NOT NULL | テナント（内部 UUID） |
| name | varchar(512) | NOT NULL | 定義名 |
| source_yaml | text | NOT NULL | 元の YAML |
| compiled_json | text | NOT NULL | コンパイル済み JSON |
| created_at | timestamptz | NOT NULL | 作成日時 |
| updated_at | timestamptz | NOT NULL | 最終更新日時 |

### 2.7 executions（projection）

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| execution_id | uuid | PK, NOT NULL | 実行インスタンスの一意識別子 |
| tenant_id | uuid | FK → tenants, NOT NULL | テナント（内部 UUID） |
| definition_id | uuid | NOT NULL | 参照元定義（論理 FK） |
| definition_version_id | uuid | FK → definition_versions, NOT NULL | **開始時に固定した版** |
| graph_hash | varchar(64) | NOT NULL, 既定 空文字 | 受け付けたときの定義の要約（GraphHash）。並列分岐の子は親と同じ値。最初の開始で固定した版のコンパイル結果と、復元ではそれに加えて Checkpoint と比べる。空は、この列を足す前に受け付けた実行 |
| status | varchar(64) | NOT NULL | Running / Completed / Cancelled / Failed 等 |
| started_at | timestamptz | NOT NULL | 開始日時 |
| updated_at | timestamptz | NOT NULL | 最終更新日時 |
| cancel_requested | boolean | NOT NULL | キャンセル要求有無 |
| security_snapshot_json | text | NULL | Start 時点の `ExecutionSecuritySnapshot` JSON（E4 · 認可用 BLOB。新規 Start は NOT NULL）。検索・集計は別投影テーブル想定（`jsonb` 非採用） |

索引:

| 索引 | 列 | 用途 |
| --- | --- | --- |
| `IX_executions_tenant_id_started_at` | `(tenant_id, started_at)` | 実行の一覧の `sortBy=startedAt` と開始日時の期間の絞り込み（`GET /v1/executions`、`GET /v1/executions/counts`） |
| `IX_executions_definition_id_started_at` | `(definition_id, started_at)` | 定義の一覧の最後の実行の選択（`GET /v1/definitions` の `lastExecution`） |

### 2.8 event_store（イベントソース）

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| execution_id | uuid | PK, NOT NULL | 実行 ID |
| seq | bigint | PK, NOT NULL | 同一 execution 内の連番（API が付与） |
| event_id | uuid | NOT NULL, UNIQUE | イベントの一意 ID |
| type | varchar(128) | NOT NULL | イベント種別 |
| occurred_at | timestamptz | NOT NULL | 発生日時 |
| actor_kind | varchar(32) | NULL | Actor の種類（user / service_account / system / scheduler）。external は予約 |
| actor_id | varchar(256) | NULL | Actor の ID（user / service_account は Principal ID、scheduler はスケジュール ID、system は空） |
| correlation_id | varchar(256) | NULL | 相関 ID（HTTP の要求で起きたときはその TraceId。HTTP の外の経路は空） |
| causation_id | uuid | NULL | 原因イベント ID（いまは書かない） |
| schema_version | int | NOT NULL | ペイロードスキーマ版 |
| payload_json | text | NULL | ペイロード（JSON） |
| created_at | timestamptz | NOT NULL | 登録日時 |

### 2.10 execution_graph_snapshots

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| execution_id | uuid | PK, NOT NULL | 実行 ID |
| graph_json | text | NOT NULL | ExecutionGraph の JSON |
| updated_at | timestamptz | NOT NULL | 更新日時 |
| projected_seq | bigint | NOT NULL, 既定 0 | このグラフに反映済みの保存の連番（`execution_runtime_checkpoints.checkpoint_seq`）。これより新しい保存のグラフだけを書き、小さくはしない |

### 2.10.2 execution_waits

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| execution_id | uuid | PK, FK → executions, NOT NULL | 実行 ID |
| node_id | varchar(64) | PK, NOT NULL | 待機中 Wait ノード ID（Resume 成功時の削除キー） |
| wait_kind | varchar(32) | NOT NULL | EventWait / CallbackWait / DelayWait |
| allowed_events | jsonb | NOT NULL | 許可イベント名配列（EventWait は WaitEventRouteTable 由来。DelayWait は `statevia.event.delay.completed` のみ。Subscribe は `statevia.event.subscribe.{index}`） |
| expires_at | timestamptz | NULL | 期限（EventWait は null。DelayWait は必須） |
| created_at | timestamptz | NOT NULL | 作成日時 |

**主キー:** `(execution_id, node_id)`（1 Wait ノード = 1 行）。旧 `(execution_id, resume_token)` インデックスは廃止。集合配送の購読条件は子テーブル `execution_wait_subscriptions`。

### 2.10.2a execution_wait_subscriptions

Wait の `subscribe` 購読（1 Wait ノードあたり 0 件以上）。`POST /v1/events` の照合対象。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| subscription_id | uuid | PK, NOT NULL | 購読行 ID |
| execution_id | uuid | FK → execution_waits, NOT NULL | 実行 ID |
| node_id | varchar(64) | FK → execution_waits, NOT NULL | Wait ノード ID |
| topic | varchar(256) | NOT NULL | 購読トピック |
| correlation_key | varchar(256) | NOT NULL | 正規化済み key（未指定は空文字） |
| resume_event_name | varchar(256) | NOT NULL | Resume に渡す内部イベント名 |
| created_at | timestamptz | NOT NULL | 作成日時 |

**外部キー:** `(execution_id, node_id)` → `execution_waits` ON DELETE CASCADE。**インデックス:** `(topic, correlation_key)`。照合は両列の厳密一致（NULL 比較なし）。

### 2.10.2c execution_branches

Hosted Runtime が Fork を物理子 execution に展開したときの親子リンク正本。Join 充足判定・合成グラフの材料。振る舞い契約（展開リトライ、予約 Resume、兄弟参照不可、GET 時合成）は [fork-join.md](../specifications/execution/fork-join.md)。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| parent_execution_id | uuid | PK, FK → executions, NOT NULL | 親（ネスト時は親役）execution |
| fork_node_id | varchar(64) | PK, NOT NULL | 当該並列エピソードの相関キー（親グラフ上の Fork 到達 `nodeId`。定義名／Join `nodeId` ではない） |
| branch_state | varchar(256) | PK, NOT NULL | 分岐先頭状態名 |
| execution_id | uuid | UNIQUE, FK → executions, NOT NULL | 子 execution |
| join_state | varchar(256) | NOT NULL | Join 状態名 |
| status | varchar(64) | NOT NULL | Running / Completed / Failed / Cancelled |
| output_json | jsonb | NULL | 終端 output 退避（任意） |
| states_json | jsonb | NULL | 子終端時点の `states`（Join 後の親 Context マージ用。任意） |
| vars_json | jsonb | NULL | 子終端時点の `vars`（Join 後の親 Context マージ用。任意） |
| created_at | timestamptz | NOT NULL | 作成日時 |
| updated_at | timestamptz | NOT NULL | 更新日時 |

**主キー:** `(parent_execution_id, fork_node_id, branch_state)`。**一意:** `execution_id`。両 FK は `executions` へ ON DELETE CASCADE。

### 2.10.2b execution_runtime_checkpoints

再開可能なランタイム状態の **文書ストア**（キー = `execution_id`）。Application は `IExecutionCheckpointStore` / `ExecutionCheckpointDocument` 経由でのみ扱い、物理テーブル名や RDB 行モデルに依存しない。現行実装は本テーブルへの Postgres アダプタ。実行中の Worker 所有と fencing も本文書に載せる。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| execution_id | uuid | PK, FK → executions, NOT NULL | 文書キー（実行 ID） |
| checkpoint_json | text / jsonb | NOT NULL | Engine `ExecutionRuntimeCheckpoint` の JSON |
| schema_version | integer | NOT NULL | 文書スキーマ版 |
| updated_at | timestamptz | NOT NULL | 更新日時 |
| owner_worker_id | varchar(128) | NULL | 実行中の Worker ID。Wait 中 / 未所有は NULL |
| lease_until | timestamptz | NULL | 所有 lease の UTC 期限（recovery 検知用） |
| owner_generation | bigint | NOT NULL | fencing token。所有獲得のたびに +1 |
| checkpoint_seq | bigint | NOT NULL, 既定 0 | 保存の連番。Engine が Checkpoint に入れた番号（`checkpointSeq`）を写す。所有の獲得・lease の延長・所有の解放では変えない。0 は、所有の獲得が作っただけで、まだ何も保存していないことを表す |
| restore_count | integer | NOT NULL, 既定 0 | 復元の連続回数。ノードが新しく完了しないまま続けて Restore した回数で、完了を保存すると 0 に戻る |

**インデックス:** `lease_until`（期限切れ所有スキャン）。ステップ完了・heartbeat 更新は `owner_generation` 一致条件付き。

**行の寿命:** 終端になった実行の行には、最後のグラフを作るための終端の Checkpoint が残り、投影がグラフを書いた同じトランザクションで消す。開始前の Cancel や合流の失敗のように、Engine の終端を通らずに終端を書くトランザクションは、その場で消す。終端でない実行の行は消さない。終端の実行の work item が所有を取って何もせずに手放すときも、世代が一致し、中身を保存していない行（連番 0）なら消す。終端でない実行で所有を手放すときは、`owner_worker_id` と `lease_until` だけを NULL にして行を残す。

### 2.10.3 execution_work_items

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| work_item_id | uuid | PK, NOT NULL | ワーク項目 ID |
| execution_id | uuid | FK → executions, NOT NULL | 対象実行 |
| kind | varchar(32) | NOT NULL | Start / Resume / Cancel |
| payload | jsonb | NOT NULL | 種別ごとの入力（Resume は mode が event または recovery） |
| available_at | timestamptz | NOT NULL | 処理可能日時 |
| lease_owner | varchar(128) | NULL | 処理権を取得した worker |
| lease_until | timestamptz | NULL | lease 期限 |
| attempts | integer | NOT NULL | claim 回数 |
| created_at | timestamptz | NOT NULL | 作成日時 |
| actor_kind | varchar(32) | NULL | 受理したときの Actor の種類。Worker が監査イベントに引き継ぐ。空なら system |
| actor_id | varchar(256) | NULL | 受理したときの Actor の ID |
| correlation_id | varchar(256) | NULL | 受理したときの相関 ID（TraceId） |

**インデックス:** `(available_at, lease_until)`。claim は `FOR UPDATE SKIP LOCKED` で競合を避ける。

### 2.10.4 schedules

定義に埋め込まない定期 Start。発火は既存の Start work item（`kind=Start`）を積む。`job_key` がある行は点検専用で、Start しない。テナント向け API は `job_key IS NULL` の行だけを返す。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| schedule_id | uuid | PK, NOT NULL | スケジュール ID |
| tenant_id | uuid | FK → tenants, NOT NULL | テナント |
| job_key | varchar(64) | NULL | 点検キー。テナントの定期 Start は NULL。非 NULL は `stuck-execution-report` のみ |
| definition_id | uuid | NULL | 対象定義。点検行は NULL |
| definition_version_id | uuid | NULL | 固定する版。NULL は発火時点の latest。点検行は NULL |
| run_as_principal_id | uuid | NULL | 実行 Owner にする ServiceAccount の Principal。点検行は NULL |
| created_by_principal_id | uuid | NOT NULL | 作成者。実行 Owner ではない。点検行はゼロ UUID |
| name | varchar(128) | NOT NULL | テナント内の表示名。点検行は名前一意の対象外 |
| cron_expression | varchar(128) | NOT NULL | 5 フィールド cron |
| time_zone | varchar(64) | NOT NULL | IANA タイムゾーン |
| overlap_policy | varchar(16) | NOT NULL | `skip` または `allow` |
| input_json | text | NULL | Start に渡す input。一覧 API には出さない |
| enabled | boolean | NOT NULL | false の行は claim しない |
| deleted_at | timestamptz | NULL | 論理削除。非 NULL は発火しない |
| next_fire_at | timestamptz | NOT NULL | 次枠（UTC） |
| created_at | timestamptz | NOT NULL | 作成日時 |
| updated_at | timestamptz | NOT NULL | 更新日時 |

**インデックス:** `(enabled, deleted_at, next_fire_at)`（due claim）。`UNIQUE (tenant_id, name) WHERE job_key IS NULL AND deleted_at IS NULL`。`UNIQUE (tenant_id, job_key) WHERE job_key IS NOT NULL AND deleted_at IS NULL`。`tenant_id`。

**チェック:** テナント行は `job_key` が NULL かつ `definition_id` と `run_as_principal_id` が NOT NULL。点検行は `job_key` が非 NULL かつ `definition_id`、`run_as_principal_id`、`input_json` が NULL。`job_key` は NULL または `stuck-execution-report`。

欠発（保存枠の次枠も now 以下）は行を増やさず `next_fire_at` だけ進める。点検行も同じ。

### 2.10.5 schedule_runs

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| schedule_run_id | uuid | PK, NOT NULL | 実行記録 ID |
| schedule_id | uuid | FK → schedules, NOT NULL | 親スケジュール（削除時 CASCADE） |
| tenant_id | uuid | FK → tenants, NOT NULL | テナント |
| scheduled_fire_at | timestamptz | NULL | cron 枠。手動実行は NULL |
| manual | boolean | NOT NULL | 手動実行なら true |
| outcome | varchar(32) | NOT NULL | `started` / `skipped_overlap` / `failed` / `completed` |
| execution_id | uuid | NULL | Start できた実行。失敗・skip・点検の `completed` は NULL |
| error_code | varchar(64) | NULL | 失敗時のコード |
| summary_json | text | NULL | 点検成功時の件数。テナントの Start 結果では NULL |
| created_at | timestamptz | NOT NULL | 記録日時 |

**インデックス:** `UNIQUE (schedule_id, scheduled_fire_at) WHERE scheduled_fire_at IS NOT NULL`（同一 cron 枠は 1 行）。`tenant_id`。

### 2.11 command_dedup

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| dedup_key | text | PK, NOT NULL | 冪等キー（テナント・エンドポイント・idempotency key 等の合成） |
| endpoint | text | NOT NULL | HTTP メソッド + パス。実行の中の Action は `POST /internal/workflow-action`・`POST /internal/event-publish` |
| idempotency_key | text | NOT NULL, INDEX | `X-Idempotency-Key`。実行の中の Action は、Action の冪等キー（`v1:…`） |
| request_hash | text | NULL | リクエスト本文のハッシュ。実行の中の Action では null（本文は比べない） |
| status_code | int | NULL | キャッシュした HTTP ステータス |
| response_body | text | NULL | キャッシュしたレスポンス本文 |
| created_at | timestamptz | NOT NULL | 作成日時 |
| expires_at | timestamptz | NOT NULL, INDEX | 有効期限。過ぎた記録は無効として扱い、定期的に消す（[data-integration.md の「Idempotency-Key の保持期間」](../specifications/data-integration.md#idempotency-key-の保持期間)） |

### 2.12 event_delivery_dedup

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| tenant_id | uuid | PK, FK → tenants, NOT NULL | テナント（内部 UUID） |
| execution_id | uuid | PK, NOT NULL | 実行 ID |
| client_event_id | uuid | PK, NOT NULL | クライアント発行イベント ID |
| batch_id | uuid | NULL | バッチ ID |
| status | varchar(32) | NOT NULL | RECEIVED / APPLIED 等 |
| accepted_at | timestamptz | NOT NULL | 受付日時 |
| applied_at | timestamptz | NULL | 適用日時 |
| error_code | varchar(128) | NULL | エラーコード |
| updated_at | timestamptz | NOT NULL | 更新日時 |

**インデックス:** `(tenant_id, execution_id, batch_id)`

### 2.13 tenants

テナントの truth。初回マイグレーションで `tenant_key = default` の行をシードする。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| tenant_id | uuid | PK, NOT NULL | 内部テナント ID（不変） |
| tenant_key | varchar(64) | NOT NULL, UNIQUE | 外部向けキー（`X-Tenant-Id` / JWT。immutable） |
| display_name | varchar(256) | NOT NULL | 表示名 |
| lifecycle | varchar(32) | NOT NULL | `Active` / `Suspended` / `Archived` |
| created_at | timestamptz | NOT NULL | 作成日時 |
| updated_at | timestamptz | NOT NULL | 更新日時 |

**インデックス:** `UNIQUE(tenant_key)`

**シード:** `tenant_id = 00000000-0000-4000-8000-000000000001`, `tenant_key = default`, `lifecycle = Active`

### 2.14 permission_definitions

グローバル権限定義。テナント横断の権限キー辞書。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| permission_definition_id | uuid | PK, NOT NULL | 行 ID |
| permission_key | varchar(128) | NOT NULL, UNIQUE | 権限キー（例: `executions.read`） |
| display_label | varchar(256) | NOT NULL | 表示ラベル |
| display_key | varchar(128) | NULL | UI 表示用キー |
| owner_type | varchar(64) | NULL | 所有者種別 |
| owner_key | varchar(128) | NULL | 所有者キー |
| is_system | boolean | NOT NULL | システム予約か |
| is_deprecated | boolean | NOT NULL | 非推奨か |
| created_at | timestamptz | NOT NULL | 作成日時 |

**インデックス:** `UNIQUE(permission_key)`

### 2.15 principals

実行主体の共通行。User / ServiceAccount / System を `principal_type` で区別する。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| principal_id | uuid | PK, NOT NULL | Principal ID |
| tenant_id | uuid | NOT NULL | 所属テナント（論理 FK → `tenants.tenant_id`） |
| principal_scope | varchar(32) | NOT NULL | `Tenant` / `Platform` |
| principal_type | varchar(32) | NOT NULL | `User` / `ServiceAccount` / `System` |
| display_name | varchar(256) | NOT NULL | 表示名 |
| is_system | boolean | NOT NULL | システム予約か |
| is_active | boolean | NOT NULL | 有効か |
| disabled_at | timestamptz | NULL | 無効化日時 |
| deleted_at | timestamptz | NULL | 論理削除日時 |
| created_at | timestamptz | NOT NULL | 作成日時 |
| updated_at | timestamptz | NOT NULL | 更新日時 |

### 2.16 users

人間ユーザー。ログイン識別子は **`username`**（テナント内一意）。許可は英大文字・小文字・数字と、途中のみのハイフン・アンダースコア・ドット。先頭・末尾の記号は不可。`email` は任意の連絡先であり、認証には使わない。パスワードは **平文を保存せず** `password_hash` のみ保持する。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| user_id | uuid | PK, NOT NULL | ユーザー ID |
| tenant_id | uuid | NOT NULL | 所属テナント（論理 FK → `tenants.tenant_id`） |
| username | varchar(64) | NOT NULL | ログインユーザー名（テナント内一意。英数字で始まり終わる。途中のみ `-` `_` `.`） |
| email | varchar(256) | NULL | 任意の連絡先メール（非 NULL のみテナント内一意） |
| password_hash | text | NOT NULL | パスワードハッシュ |
| is_tenant_admin | boolean | NOT NULL | テナント管理者か |
| is_platform_admin | boolean | NOT NULL | プラットフォーム管理者か |
| is_active | boolean | NOT NULL | 有効か |
| disabled_at | timestamptz | NULL | 無効化日時 |
| created_at | timestamptz | NOT NULL | 作成日時 |
| updated_at | timestamptz | NOT NULL | 更新日時 |

**インデックス:** `UNIQUE(tenant_id, username)`、`UNIQUE(tenant_id, email) WHERE email IS NOT NULL`

### 2.17 user_principals

User と Principal の 1:1 対応。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| principal_id | uuid | PK, NOT NULL | Principal ID（論理 FK → `principals.principal_id`） |
| user_id | uuid | NOT NULL | ユーザー ID（論理 FK → `users.user_id`） |

### 2.18 groups

テナント内グループ。権限付与の単位。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| group_id | uuid | PK, NOT NULL | グループ ID |
| tenant_id | uuid | NOT NULL | 所属テナント（論理 FK → `tenants.tenant_id`） |
| name | varchar(128) | NOT NULL | グループ名（テナント内一意） |
| is_system | boolean | NOT NULL | システム予約か |
| created_at | timestamptz | NOT NULL | 作成日時 |
| updated_at | timestamptz | NOT NULL | 更新日時 |

**インデックス:** `UNIQUE(tenant_id, name)`

### 2.19 group_permissions

グループに付与された権限キー。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| group_id | uuid | PK, NOT NULL | グループ ID（論理 FK → `groups.group_id`） |
| permission_key | varchar(128) | PK, NOT NULL | 権限キー（論理 FK → `permission_definitions.permission_key`） |

### 2.20 user_group_members

ユーザーとグループの多対多所属。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| user_id | uuid | PK, NOT NULL | ユーザー ID（論理 FK → `users.user_id`） |
| group_id | uuid | PK, NOT NULL | グループ ID（論理 FK → `groups.group_id`） |

### 2.20a service_account_group_members

サービスアカウントとグループの多対多所属（API キー等の非人間主体の権限展開用）。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| service_account_id | uuid | PK, NOT NULL | サービスアカウント ID（論理 FK → `service_accounts.service_account_id`） |
| group_id | uuid | PK, NOT NULL | グループ ID（論理 FK → `groups.group_id`） |

### 2.21 service_accounts

サービスアカウント。Principal 行と 1:1 で対応する subtype 行。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| service_account_id | uuid | PK, NOT NULL | サービスアカウント ID |
| tenant_id | uuid | NOT NULL | 所属テナント（論理 FK → `tenants.tenant_id`） |
| principal_id | uuid | NOT NULL | Principal ID（論理 FK → `principals.principal_id`） |
| name | varchar(128) | NOT NULL | 表示名 |
| created_at | timestamptz | NOT NULL | 作成日時 |

### 2.22 api_keys

API キー。**平文キーは保存しない**。lookup 用に `key_prefix` と `key_hash` のみ保持する。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| api_key_id | uuid | PK, NOT NULL | API キー行 ID |
| tenant_id | uuid | NOT NULL | 所属テナント（論理 FK → `tenants.tenant_id`） |
| principal_id | uuid | NOT NULL | 発行主体（論理 FK → `principals.principal_id`） |
| key_prefix | varchar(16) | NOT NULL | 表示・lookup 用 prefix（先頭数文字） |
| key_hash | varchar(128) | NOT NULL | 保存用ハッシュ（SHA-256 Base64 等） |
| allowed_scopes_json | text | NOT NULL | 許可スコープ（JSON 配列。交差のみ適用） |
| expires_at | timestamptz | NULL | 有効期限 |
| last_used_at | timestamptz | NULL | 最終利用日時 |
| created_at | timestamptz | NOT NULL | 作成日時 |

**インデックス:** `(tenant_id, key_prefix)`

### 2.23 login_failure_locks

公開ログインの失敗ロック。キーは JWT 前のテナントキー＋ユーザー名。未知主体の行は作らない。`users` への FK は置かない。`tenants.tenant_key` への FK は置かない（ログインキーとの一致を優先）。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| tenant_key | varchar(64) | PK, NOT NULL | ログイン要求のテナントキー |
| username | varchar(64) | PK, NOT NULL | ログイン要求のユーザー名（1〜64。既存契約） |
| locked_until | timestamptz | NULL | ロック期限。null なら未ロック |

**インデックス:** `(locked_until)`

### 2.24 login_failure_attempts

窓内の失敗時刻。親は `login_failure_locks`。親削除で CASCADE DELETE。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| attempt_id | uuid | PK, NOT NULL | 失敗行 ID |
| tenant_key | varchar(64) | FK → login_failure_locks, NOT NULL | 親のテナントキー |
| username | varchar(64) | FK → login_failure_locks, NOT NULL | 親のユーザー名 |
| failed_at | timestamptz | NOT NULL | 失敗時刻 |

**インデックス:** `(tenant_key, username, failed_at)`

### 2.25 principal_resource_grants

User と ServiceAccount の閲覧・開始・再開・取消を絞るオプトイン。行が無い種別は、その種別の追加制限が無い。project の行と definition の行が両方あるときは両方を満たす定義だけが通る。System には付けない。resource への物理 FK は置かない（削除済み定義の行が残っても Start は 404。Resume と Cancel は所属 project を解決して評価する）。置換は種別をまたいで行を作り直す。`created_at` は置換時刻。Snapshot には焼かない。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| principal_id | uuid | PK, FK → principals, NOT NULL | 対象 Principal。親削除で CASCADE |
| resource_kind | varchar(32) | PK, NOT NULL | `project` または `definition`（CHECK） |
| resource_id | uuid | PK, NOT NULL | project または論理定義の ID。物理 FK は無い |
| tenant_id | uuid | FK → tenants, NOT NULL | 所属テナント。RESTRICT。HasQueryFilter |
| created_at | timestamptz | NOT NULL | 置換時刻 |

**インデックス:** `PRIMARY KEY (principal_id, resource_kind, resource_id)`、`INDEX (tenant_id)`

**CHECK:** `resource_kind IN ('project', 'definition')`

### 2.26 audit_records

管理操作の監査記録。業務の変更と同じトランザクションで 1 操作 1 行を書く。append-only で、UPDATE / DELETE / TRUNCATE はトリガー（`trg_audit_records_append_only`、`trg_audit_records_no_truncate`）が拒否する。保持期間は決めておらず、消さない。操作名と payload の契約は [audit-trail.md](../specifications/platform/audit-trail.md) §4。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| audit_record_id | uuid | PK, NOT NULL | 監査記録 ID |
| tenant_id | uuid | FK → tenants, NOT NULL | 操作したテナント。RESTRICT。HasQueryFilter |
| seq | bigint | NOT NULL, UNIQUE, IDENTITY | 全体で単調増加する連番。コミット順とは一致しない |
| occurred_at | timestamptz | NOT NULL | 記録した日時 |
| actor_kind | varchar(32) | NOT NULL | Actor の種類（user / service_account / system / scheduler） |
| actor_id | varchar(256) | NULL | Actor の ID |
| correlation_id | varchar(256) | NULL | 相関 ID（HTTP の TraceId） |
| operation | varchar(128) | NOT NULL | 操作名（例: `api_key.issued`） |
| target_kind | varchar(64) | NOT NULL | 対象の種類（例: `api_key`） |
| target_id | varchar(256) | NULL | 対象の ID。テナントに 1 つの設定は空 |
| project_id | uuid | NULL | Project・定義・定期実行の操作のときの Project ID。物理 FK は無い |
| payload_json | jsonb | NULL | 変わった項目（秘密の項目は名前だけ） |
| schema_version | int | NOT NULL | payload の版 |

**インデックス:** `UNIQUE (seq)`、`INDEX (tenant_id, seq)`

### 2.27 tenant_limit_overrides

テナント上限（ソフトリミット）のテナント上書き。上書きのあるキーだけを持ち、行が無いキーはデプロイ既定に戻る。キーはコードの閉じたカタログ（`principal.grants.projects`、`principal.grants.definitions`、`sandbox.memoryMiB`、`sandbox.cpu`、`sandbox.timeoutSeconds`、`tenant.projects`、`tenant.definitions`、`tenant.schedules`）で、キーの名前と値の範囲は書き込む側が検証する。DB はキーの名前も値の範囲も検査しない。更新者の列は置かない。

書くのはブートストラップ CLI の `limit set` / `limit unset` だけで、HTTP API からは読み書きできない。`numeric(10,2)` は小数第 3 位以下を拒否せず丸めるので、型と範囲は CLI が書く前に確かめる。Service API・Worker・Scheduler は、全テナントの上書きを 30 秒ごとに 1 クエリで読み、プロセス内に持つ（`IPlatformDataAccess` 経由）。キーの意味と実効値の決まりは [actions/platform.md §4.3](../specifications/actions/platform.md#43-テナント上限ソフトリミット)。

| カラム | 型 | 制約 | 説明 |
| --- | --- | --- | --- |
| tenant_id | uuid | PK, FK → tenants, NOT NULL | 上書きを持つテナント。RESTRICT。HasQueryFilter |
| limit_key | varchar(64) | PK, NOT NULL | カタログのキー |
| value_numeric | numeric(10,2) | NOT NULL | 上書きの値。小数第 2 位まで。整数のキーは小数部が 0 の値だけ |
| updated_at | timestamptz | NOT NULL | 最終更新時刻 |

**インデックス:** `PRIMARY KEY (tenant_id, limit_key)`

---

## 3. ER 図

```mermaid
erDiagram
  display_ids ||--o{ definitions : "kind=definition"
  display_ids ||--o{ executions : "kind=execution"
  projects ||--o{ definitions : "project_id"
  definitions ||--o{ definition_versions : "definition_id"
  definition_versions ||--o{ executions : "definition_version_id"
  definitions ||--o{ executions : "definition_id"
  executions ||--o{ event_store : "execution_id"
  executions ||--o| execution_graph_snapshots : "execution_id"

  projects {
    uuid project_id PK
    uuid tenant_id FK
    string slug
    string display_name
    text description
    timestamptz created_at
  }

  definitions {
    uuid definition_id PK
    string tenant_id
    uuid project_id FK
    string slug
    string name
    int latest_version
    timestamptz created_at
    timestamptz updated_at
    timestamptz deleted_at
  }

  definition_versions {
    uuid definition_version_id PK
    uuid definition_id FK
    int version
    text source_yaml
    text compiled_json
    timestamptz created_at
  }

  display_ids {
    string kind PK
    uuid resource_id PK
    string display_id UK
    timestamptz created_at
  }

  executions {
    uuid execution_id PK
    string tenant_id
    uuid definition_id
    uuid definition_version_id FK
    string graph_hash
    string status
    timestamptz started_at
    timestamptz updated_at
    boolean cancel_requested
    text security_snapshot_json
  }

  event_store {
    uuid execution_id PK
    bigint seq PK
    uuid event_id UK
    string type
    timestamptz occurred_at
    text payload_json
    timestamptz created_at
  }

  execution_graph_snapshots {
    uuid execution_id PK
    text graph_json
    timestamptz updated_at
    bigint projected_seq
  }
```

- **display_ids**: `resource_id` は `definitions.definition_id` または `executions.execution_id` に対応（kind で区別）。
- **definitions.project_id** → **projects.project_id**（定義の所属 project。認可 truth は `project_accesses` — §3.2 参照）。
- **definitions.deleted_at**: catalog 論理削除（NULL = Active）。
- **executions.definition_version_id** → **definition_versions.definition_version_id**（実行開始時の版固定）。
- **executions.definition_id** → **definitions.definition_id**（論理参照。版の正は `definition_version_id`）。
- **event_store** / **execution_graph_snapshots** → **executions.execution_id**。
- **durable 実行系**（waits / checkpoints / work_items）は §3.3 を参照。
- **workflow_definitions** は図から省略（レガシー。バックフィル後は `definitions` / `definition_versions` が正）。

### 3.1 Platform（テナント・Principal・認可）

```mermaid
erDiagram
  tenants ||--o{ principals : "tenant_id"
  tenants ||--o{ users : "tenant_id"
  tenants ||--o{ groups : "tenant_id"
  tenants ||--o{ service_accounts : "tenant_id"
  tenants ||--o{ api_keys : "tenant_id"
  tenants ||--o{ login_failure_locks : "tenant_key"
  login_failure_locks ||--o{ login_failure_attempts : "subject"
  principals ||--o| user_principals : "principal_id"
  users ||--o| user_principals : "user_id"
  users ||--o{ user_group_members : "user_id"
  groups ||--o{ user_group_members : "group_id"
  groups ||--o{ group_permissions : "group_id"
  permission_definitions ||--o{ group_permissions : "permission_key"
  principals ||--o| service_accounts : "principal_id"
  principals ||--o{ api_keys : "principal_id"

  tenants {
    uuid tenant_id PK
    string tenant_key UK
    string display_name
    string lifecycle
    timestamptz created_at
    timestamptz updated_at
  }

  permission_definitions {
    uuid permission_definition_id PK
    string permission_key UK
    string display_label
    boolean is_system
    boolean is_deprecated
    timestamptz created_at
  }

  principals {
    uuid principal_id PK
    uuid tenant_id
    string principal_scope
    string principal_type
    string display_name
    boolean is_active
    timestamptz deleted_at
    timestamptz created_at
    timestamptz updated_at
  }

  users {
    uuid user_id PK
    uuid tenant_id
    string username
    string email
    text password_hash
    boolean is_tenant_admin
    boolean is_active
    timestamptz created_at
    timestamptz updated_at
  }

  user_principals {
    uuid principal_id PK
    uuid user_id
  }

  groups {
    uuid group_id PK
    uuid tenant_id
    string name
    boolean is_system
    timestamptz created_at
    timestamptz updated_at
  }

  group_permissions {
    uuid group_id PK
    string permission_key PK
  }

  user_group_members {
    uuid user_id PK
    uuid group_id PK
  }

  service_accounts {
    uuid service_account_id PK
    uuid tenant_id
    uuid principal_id
    string name
    timestamptz created_at
  }

  api_keys {
    uuid api_key_id PK
    uuid tenant_id
    uuid principal_id
    string key_prefix
    string key_hash
    text allowed_scopes_json
    timestamptz expires_at
    timestamptz created_at
  }

  login_failure_locks {
    string tenant_key PK
    string username PK
    timestamptz locked_until
  }

  login_failure_attempts {
    uuid attempt_id PK
    string tenant_key FK
    string username FK
    timestamptz failed_at
  }
```

- **tenants.tenant_key** は外部向け不変キー。実行系 FK は `tenants.tenant_id`。ログイン失敗ロックは JWT 前のため `tenant_key` で点取得する（`tenants` への DB FK は置かない）。
- **principals** は User / ServiceAccount / System の共通親行。**論理削除**は `deleted_at` / `is_active` で表現する。
- **principal_resource_grants** は User / ServiceAccount の閲覧・開始・再開・取消のオプトイン。resource への物理 FK は無い。
- **user_principals** は User 型 Principal との 1:1 対応。
- **group_permissions.permission_key** → **permission_definitions.permission_key**（グローバル権限辞書）。
- **api_keys** は平文を保存せず **key_prefix + key_hash** のみ保持する。
- **audit_records.tenant_id** → **tenants.tenant_id**。図からは省略。`project_id` は物理 FK を持たない。
- **tenant_limit_overrides.tenant_id** → **tenants.tenant_id**。図からは省略。

### 3.2 KnowledgeSpace（project・定義）

```mermaid
erDiagram
  tenants ||--o{ projects : "tenant_id"
  principals ||--o{ project_accesses : "principal_id"
  projects ||--o{ project_accesses : "project_id"
  projects ||--o{ definitions : "project_id"
  definitions ||--o{ definition_versions : "definition_id"

  tenants {
    uuid tenant_id PK
    string tenant_key UK
    string display_name
    string lifecycle
  }

  projects {
    uuid project_id PK
    uuid tenant_id FK
    string slug
    string display_name
    text description
    timestamptz created_at
  }

  project_accesses {
    uuid project_id PK
    uuid principal_id PK
    string role
    timestamptz created_at
  }

  definitions {
    uuid definition_id PK
    string tenant_id
    uuid project_id FK
    string slug
    string name
    int latest_version
    timestamptz created_at
    timestamptz updated_at
    timestamptz deleted_at
  }

  definition_versions {
    uuid definition_version_id PK
    uuid definition_id FK
    int version
    text source_yaml
    text compiled_json
    timestamptz created_at
  }
```

- **projects.tenant_id** → **tenants.tenant_id**。所属行が無い Principal は未所属。
- **project_accesses** は **認可 truth**（`reader` / `executor` / `publisher` / `admin`）。付与先は同一テナントの Principal。複合 PK は `(project_id, principal_id)`。
- **definitions** の slug 一意性は **project 内**（`UNIQUE(project_id, slug) WHERE deleted_at IS NULL`）。`definitions.tenant_id` は内部 UUID。

### 3.3 ExecutionSpace（durable）

durable wait・ランタイム checkpoint（所有・fencing）・ワークキュー。§3 の投影系（`event_store` 等）とは別に描く。

```mermaid
erDiagram
  executions ||--o{ execution_waits : "execution_id"
  executions ||--o| execution_runtime_checkpoints : "execution_id"
  executions ||--o{ execution_work_items : "execution_id"
  executions ||--o{ event_delivery_dedup : "execution_id"
  execution_waits ||--o{ execution_wait_subscriptions : "execution_id_node_id"

  executions {
    uuid execution_id PK
    uuid tenant_id FK
    string status
  }

  execution_waits {
    uuid execution_id PK
    string node_id PK
    string wait_kind
    jsonb allowed_events
    timestamptz expires_at
    timestamptz created_at
  }

  execution_wait_subscriptions {
    uuid subscription_id PK
    uuid execution_id FK
    string node_id FK
    string topic
    string correlation_key
    string resume_event_name
    timestamptz created_at
  }

  execution_runtime_checkpoints {
    uuid execution_id PK
    text checkpoint_json
    int schema_version
    timestamptz updated_at
    string owner_worker_id
    timestamptz lease_until
    bigint owner_generation
    bigint checkpoint_seq
    int restore_count
  }

  execution_work_items {
    uuid work_item_id PK
    uuid execution_id FK
    string kind
    jsonb payload
    timestamptz available_at
    string lease_owner
    timestamptz lease_until
    int attempts
    timestamptz created_at
  }

  event_delivery_dedup {
    uuid tenant_id PK
    uuid execution_id PK
    uuid client_event_id PK
    uuid batch_id
    string status
    timestamptz created_at
  }
```

- **execution_waits**: 1 Wait ノード = 1 行。複合 PK `(execution_id, node_id)`。
- **execution_wait_subscriptions**: `(execution_id, node_id)` → `execution_waits` ON DELETE CASCADE。照合は `(topic, correlation_key)` 厳密一致。
- **execution_runtime_checkpoints**: 文書キー = `execution_id`。`owner_worker_id` / `lease_until` / `owner_generation` で Worker 所有と fencing。Wait 中・未所有は所有者 NULL。
- **execution_work_items**: `kind` は Start / Resume / Cancel。Resume の `payload.mode` は `event` または `recovery`。claim 用 lease は本テーブル側（checkpoint 所有とは別）。定期実行も Start を積む（専用 kind は無い）。
- **event_delivery_dedup**: Publish / Cancel 配送冪等。複合 PK `(tenant_id, execution_id, client_event_id)`。

### 3.4 定期実行

```mermaid
erDiagram
  tenants ||--o{ schedules : "tenant_id"
  schedules ||--o{ schedule_runs : "schedule_id"
  schedule_runs }o--o| executions : "execution_id"

  schedules {
    uuid schedule_id PK
    uuid tenant_id FK
    string job_key
    uuid definition_id
    uuid run_as_principal_id
    timestamptz next_fire_at
    timestamptz deleted_at
  }

  schedule_runs {
    uuid schedule_run_id PK
    uuid schedule_id FK
    timestamptz scheduled_fire_at
    boolean manual
    string outcome
    uuid execution_id
    string summary_json
  }
```

- **schedules.run_as_principal_id** はテナントスケジュールの実行 Owner。作成者列とは別。点検行は NULL。
- **schedule_runs.execution_id** は Start できたときだけ。失敗・overlap skip・点検の `completed`・手動以外の欠発では実行行が無い（欠発は run 行も無い）。
- **schedule_runs.summary_json** は点検が `completed` のときだけ。キーは `stuckExecutionCount` と `failedScheduleRunCount`。

---

## 4. インデックス（主要）

| テーブル | インデックス | 種別 |
| --- | --- | --- |
| display_ids | display_id | UNIQUE |
| projects | (tenant_id, slug) | UNIQUE |
| project_accesses | (project_id, principal_id) | PRIMARY KEY |
| principal_resource_grants | (principal_id, resource_kind, resource_id) | PRIMARY KEY |
| principal_resource_grants | tenant_id | INDEX |
| definitions | (project_id, slug) WHERE deleted_at IS NULL | UNIQUE |
| definition_versions | (definition_id, version) | UNIQUE |
| event_store | event_id | UNIQUE |
| executions | definition_version_id | INDEX（FK） |
| execution_wait_subscriptions | (topic, correlation_key) | INDEX |
| execution_runtime_checkpoints | lease_until | INDEX |
| execution_work_items | (available_at, lease_until) | INDEX |
| schedules | (tenant_id, name) WHERE job_key IS NULL AND deleted_at IS NULL | UNIQUE |
| schedules | (tenant_id, job_key) WHERE job_key IS NOT NULL AND deleted_at IS NULL | UNIQUE |
| schedules | (enabled, deleted_at, next_fire_at) | INDEX |
| schedule_runs | (schedule_id, scheduled_fire_at) WHERE scheduled_fire_at IS NOT NULL | UNIQUE |
| event_delivery_dedup | (tenant_id, execution_id, batch_id) | INDEX |
| tenants | tenant_key | UNIQUE |
| permission_definitions | permission_key | UNIQUE |
| users | (tenant_id, username) | UNIQUE |
| users | (tenant_id, email) WHERE email IS NOT NULL | UNIQUE |
| groups | (tenant_id, name) | UNIQUE |
| api_keys | (tenant_id, key_prefix) | INDEX |
| audit_records | seq | UNIQUE |
| audit_records | (tenant_id, seq) | INDEX |

---

## 5. マイグレーション

| マイグレーション | 内容 |
| --- | --- |
| `20260516043215_InitialCreate` | 初期スキーマ（`workflow_definitions`、event_store、dedup 等） |
| `20260520135348_AddDefinitionVersions` | `definitions` / `definition_versions` 追加、`executions.definition_version_id` 追加とバックフィル（当時は `workflows` 列名） |
| `20260521150030_AddRuntimeSecurityBoundary` | Platform テーブル（`tenants` / `principals` / `users` / `groups` / `api_keys` 等）追加、`default` テナントシード |
| `20260524215737_AddProjectsAndProjectAccesses` | `projects` / `project_accesses` 追加、テナントごと `slug=default` project バックフィル、`definitions.project_id` NOT NULL 化、`UNIQUE(project_id, slug)` へ変更 |
| `20260524232340_RemoveProjectIsPublic` | `projects.is_public` 削除（discoverability は `visibility` のみ） |
| `20260526114350_RenameWorkflowsToExecutions` | `workflows` → `executions`、関連 FK 列 `workflow_id` → `execution_id`、`display_ids.kind` を `execution` に更新 |
| `20260526145448_RenameWorkflowEventsToExecutionEvents` | `workflow_events` → `execution_events`、PK 列 `workflow_event_id` → `execution_event_id` |
| `20260607143608_ExecutionTenantIdUuidFk` | 実行系 `tenant_id` を uuid FK（`tenants.tenant_id`）へ統一 |
| `20260608093652_AddExecutionSecuritySnapshot` | `executions.security_snapshot_json` 追加（E4） |
| `20260729152815_AddExecutionRuntimeCheckpoints` | `execution_runtime_checkpoints`（ランタイムチェックポイント文書）を追加 |
| `20260729153444_AddExecutionWorkItemsAndWaitRouting` | `execution_work_items` と `execution_waits` の topic / correlation routing 列を追加 |
| `20260801112928_AddExecutionWaitSubscriptions` | `execution_wait_subscriptions` 追加、`execution_waits` の routing 列削除 |
| `20260802173232_AddExecutionCheckpointOwnership` | `execution_runtime_checkpoints` に `owner_worker_id` / `lease_until` / `owner_generation` と `lease_until` インデックスを追加 |
| `20260817140816_AddUserUsername` | `users.username` 追加（varchar(64)）と既存 `email` からのバックフィル。`email` を NULL 可の varchar(256) にし、非 NULL のみテナント内一意 |
| `20260918172216_AddExecutionSchedules` | `schedules` / `schedule_runs` を追加 |
| `20260927160709_AddPrincipalResourceGrants` | `principal_resource_grants` を追加 |
| `20260929071454_AddSystemScheduleJobKey` | `schedules.job_key`、定義と run-as の NULL 許可、点検用チェックと部分一意、`schedule_runs.summary_json` |
| `20261020131054_ProjectPrincipalAccesses` | `projects.owner_tenant_id` を `tenant_id` に改名。`visibility` を削除。`project_accesses` の付与先を `principal_id` にし、PK を `(project_id, principal_id)` にする |
| `20261022121947_BackfillDefaultProjectAdmins` | 既存 `slug=default` のユーザーと API キーを admin で一度だけ載せる。再実行では既存メンバーを上書きしない |
| `20261113153830_AddExecutionStartedAtIndexes` | `executions` に `(tenant_id, started_at)` と `(definition_id, started_at)` の索引を追加 |
| `20261130160006_AddAuditRecords` | `audit_records` を追加。append-only のトリガー |
| `20261201155527_AddExecutionWorkItemAuditOrigin` | `execution_work_items` に `actor_kind` / `actor_id` / `correlation_id` を追加 |
| `20261203153506_DropExecutionEvents` | 書き込みの無かった `execution_events` を削除。Down は空のテーブルを作り直すだけ |
| `20261206035310_AddTenantLimitOverrides` | `tenant_limit_overrides` を追加 |
| `20261219105407_DeleteTerminalExecutionCheckpoints` | 終端の実行に残った、持ち主の無い `execution_runtime_checkpoints` の行を消す（データだけ。Down では戻さない） |
| `20261219160311_AddProjectionSequenceColumns` | `execution_runtime_checkpoints.checkpoint_seq` と、`execution_graph_snapshots.projected_seq`・`owner_generation` を足す（いずれも bigint、既定 0） |
| `20261222113300_DropExecutionCursors` | 書き手も読み手も無くなった `execution_cursors` を削除。Down は空のテーブルを作り直すだけ。Service API と Worker をすべてこの版に入れ替えてから当てる（古い版は終端の記録で `execution_cursors` の行を消すので、表が無いと終端を記録できない） |
| `20261231005404_AddCommandDedupIdempotencyKeyIndex` | `command_dedup.idempotency_key` に索引を足す |
| `20261231103104_AddCommandDedupExpiresAtIndex` | `command_dedup.expires_at` に索引を足す（期限切れの記録の削除で使う） |
| `20261231111645_AlignCheckpointSeqWithEngine` | `execution_runtime_checkpoints.restore_count` を足し、`checkpoint_seq` を Checkpoint の中の番号に合わせる |
| `20261231121855_DropExecutionRestartLost` | `executions.restart_lost` を削除。Service API と Worker をすべてこの版に入れ替えてから当てる（古い版はこの列を読み書きする） |
| `20270101024545_DropGraphSnapshotOwnerGeneration` | `execution_graph_snapshots.owner_generation` を削除。Service API と Worker をすべてこの版に入れ替えてから当てる（古い版はこの列を読み書きする） |
| `20270101042110_AddExecutionGraphHash` | `executions.graph_hash` を足す。新しい版の Service API と Worker を起動する前に当てる（新しい版はこの列を読み書きする） |

適用: `cd dotnet/service/api && dotnet ef database update --project Statevia.Service.Api`

**既存 DB への注意:** テーブルが手動作成済みで `InitialCreate` が失敗する場合は、マイグレーション履歴（`__EFMigrationsHistory`）と実スキーマの整合を確認してから適用する。未適用分のみ実行するか、クリーン DB で検証する。

スキーマの追加・変更は EF Core マイグレーションで行う。契約・運用叙述は [`specifications/api-http.md`](../specifications/api-http.md) および [`specifications/data-integration.md`](../specifications/data-integration.md) を参照。
