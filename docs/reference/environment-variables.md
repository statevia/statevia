# 環境変数・設定キー（抜粋）

| 項目 | 値 |
| --- | --- |
| 種別 | Reference |
| Version | 1.26 |
| 更新日 | 2026-12-31 |

---

**Version 1.26（2026-12-31）**: `MaxConsecutiveRestores`（ノードが新しく完了しないまま、続けて復元してよい回数。既定 10）を足した。`MaxAttempts` に達した実行が `Failed` になることを書いた。

**Version 1.25（2026-12-31）**: `EnableInProcessCommandDedupPurge`（API 内での、期限切れの冪等キーの記録の削除。既定 On）を足した。

**Version 1.24（2026-12-30）**: リモートの Module Source のキャッシュの場所（`CacheRoot`）を足した。

**Version 1.23（2026-12-27）**: `Statevia:Runtime:Worker:ActionParallelism`（Action の並列枠。既定 4）を足した。

**Version 1.22（2026-12-20）**: `ExecutionProjectionQueue` から、投影の再試行の項目（`MaxRetryAttempts`・`RetryBaseDelayMs`・`RetryMaxDelayMs`）を消した。投影の失敗は、30 秒ごとの追いつきがやり直す。

**Version 1.21（2026-12-19）**: `DrainTimeout` に足すプロセスの停止の猶予を 30 秒から 50 秒に直した。

**Version 1.20（2026-12-11）**: `Statevia:Runtime:Worker:DrainTimeout`（Worker の停止で、処理中の実行を待つ上限時間。既定 5 分）。

**Version 1.19（2026-12-08）**: `LimitCeiling` に、テナント内の作成件数の天井 `TenantProjects`、`TenantDefinitions`、`TenantSchedules` を足した。

**Version 1.18（2026-12-07）**: `Statevia:ExecutionPolicy:LimitCeiling:*`（テナント上限のデプロイ天井）。`Sandbox` の 3 キーはデプロイ既定で、テナントごとに上書きできる。Scheduler も `Sandbox` の既定と天井を起動時に検証する。

**Version 1.17（2026-10-14）**: `Statevia:ActionHost:Endpoints`。複数プロセスの絶対 URI。`BaseUrl` との併記は起動失敗。値は起動エラーに出さない。

**Version 1.16（2026-10-13）**: Action Host は禁止した環境変数で起動せず、許可リスト外は起動時に消す。compose の Action Host modules は読み取り専用。

**Version 1.15（2026-10-12）**: 専用 Worker の Production / Staging でも `STATEVIA_SECRETS_KEY` が起動必須。Scheduler と Action Host は必須ではない。

**Version 1.14（2026-10-10）**: Service API の Production / Staging では `STATEVIA_SECRETS_KEY`（または `Statevia:Secrets:EncryptionKey`）が起動必須。専用 Worker、Scheduler、Action Host はこの変更では起動必須にしない。

**Version 1.13（2026-10-08）**: `STATEVIA_SECRETS_KEY` / `Statevia:Secrets:EncryptionKey`。起動には不要。Production / Staging では保護 API の呼び出し時に検証する。

**Version 1.12（2026-09-27）**: `EnableInProcessScheduleDispatcher`（API 内の定期実行 Dispatcher。既定 On）。

Service API / UI / Module の主要な環境変数と `appsettings` キー。**調べ物**用。Normative 契約は各 Specification を正とする。

## インフラ

| 名前 | サービス | 説明 |
| --- | --- | --- |
| `DATABASE_URL` | Service API | PostgreSQL 接続文字列 |
| `ASPNETCORE_URLS` | Service API | バインド URL（例: `http://0.0.0.0:8080`） |
| `SERVICE_API_INTERNAL_BASE` | ui | UI → Service API プロキシ先 |

## UI（Studio）

| 名前 | 説明 |
| --- | --- |
| `SERVICE_API_AUTH_TOKEN` | 開発用。Cookie が無いときサーバー側プロキシが Bearer を付けるバイパス。`NODE_ENV=production` では無視する |
| `NEXT_PUBLIC_AUTH_TOKEN` | 開発用。クライアントが `Authorization` に載せる。ブラウザに露出する。`NODE_ENV=production` では無視する |
| `NODE_ENV` | Next.js の実行環境。`production` のとき上記 2 つの開発トークンは使わない |

開発時の設定手順は [ui-auth-tenant-config.md](../guides/ui-auth-tenant-config.md)。

## 運用・デバッグ

| 名前 | 説明 |
| --- | --- |
| `STATEVIA_ENABLE_API_DOCS` | 本番で OpenAPI / Scalar を有効化 |
| `STATEVIA_LOG_HTTP_BODIES` | HTTP 本文ログ（機密に注意） |
| `SENTRY_DSN` | 任意。想定外例外のエラー監視（Sentry 互換）。未設定・空なら SDK を初期化せず送信しない。受信側は製品 compose に含めない |
| `Logging:LogLevel:Microsoft.EntityFrameworkCore` | 既定 `Warning`。EF の SQL 本文は出さない。失敗したコマンドは Error のまま |
| `Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command` | Development のみ `Information`（SQL 本文）。本番で一時確認するときは `Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command=Information`。遅いクエリは PostgreSQL 側で分析する |
| `STATEVIA_MODULES_PATH` | Action Module ルート（未設定時は設定ファイル）。Action Host が起動時に残す Statevia の名前はこの 1 つだけである |

## Action / 実行ポリシー（appsettings）

| キー | 説明 | 不正時 |
| --- | --- | --- |
| `Statevia:ActionHost:BaseUrl` | OutOfProcess 用 Action Host 1 件（絶対 http(s) URI）。`Endpoints` が空のときのプール | 非空で不正 URI → **起動失敗**。未設定かつ `Endpoints` も空 → 実行時 `ActionHostNotConfigured` |
| `Statevia:ActionHost:Endpoints` | OutOfProcess 用 Action Host の絶対 http(s) URI 一覧。`BaseUrl` と同時には設定しない | 併記、または非空で不正 URI → **起動失敗**（値は出さない）。空きが期限までに無い実行は `ActionHostBusy` |
| `Statevia:Modules:Signing:*` | 署名検証・TrustLevel | （本表では検証対象外） |
| `Statevia:Modules:Oci:*` | OCI Module Source | 未設定時はソース無効 |
| `Statevia:Modules:S3:*` | S3 Module Source（`Enabled` / `Artifacts` 等） | 未設定時はソース無効 |
| `Statevia:Modules:Git:*` | Git Module Source（`Enabled` / `Artifacts` 等。HTTP archive・GitHub / GitLab） | 未設定時はソース無効 |
| `Statevia:Modules:Oci:CacheRoot` / `S3:CacheRoot` / `Git:CacheRoot` | 取得した Module を展開するディレクトリ。未設定時は `{ContentRoot}` の下の `oci-modules-cache` / `s3-modules-cache` / `git-modules-cache`。Service API と Worker の各プロセス（レプリカを含む）で別の場所にする。共有すると、読み込んだ Module のファイルをほかのプロセスが消すことがある | 共有しても起動時には検出しない |
| `Statevia:ExecutionPolicy:*` | 実行モード下限・テナント Policy | 下表 Docker / Sandbox 制約を参照 |
| `Statevia:ExecutionPolicy:Sandbox:ContainerProvider` | Container Mode のランタイム（例: `docker`） | `Image` 未設定でも**起動は継続**（実行時 fail-safe） |
| `Statevia:ExecutionPolicy:Sandbox:TimeoutSeconds` | 実行タイムアウト秒（設定時 10〜3600）。デプロイ既定で、テナント上限 `sandbox.timeoutSeconds` で上書きできる | 範囲外、または天井キーを超える → **起動失敗** |
| `Statevia:ExecutionPolicy:Sandbox:MemoryLimitMiB` | メモリ上限 MiB（設定時 64〜8192）。デプロイ既定で、テナント上限 `sandbox.memoryMiB` で上書きできる | 範囲外、または天井キーを超える → **起動失敗** |
| `Statevia:ExecutionPolicy:Sandbox:CpuLimit` | CPU 上限（コア数換算、設定時 0.25〜8.0）。デプロイ既定で、テナント上限 `sandbox.cpu` で上書きできる | 範囲外、または天井キーを超える → **起動失敗** |
| `Statevia:ExecutionPolicy:Sandbox:Docker:Image` | 起動する Action Host 相当イメージ | 未設定 → 実行時 `SandboxRuntimeUnavailable`（起動は成功） |
| `Statevia:ExecutionPolicy:Sandbox:Docker:DefaultTimeoutSeconds` | 既定タイムアウト秒（10〜3600） | 範囲外 → **起動失敗**。`Sandbox:TimeoutSeconds` が無く、天井キー `LimitCeiling:TimeoutSeconds` を超えるときも **起動失敗** |
| `Statevia:ExecutionPolicy:Sandbox:Docker:GrpcPort` | コンテナ内 gRPC ポート（1024〜65535） | 範囲外 → **起動失敗** |
| `Statevia:ExecutionPolicy:Sandbox:Docker:NetworkMode` | Docker NetworkMode（`none` 不可。空白は `bridge`＋Warning） | `none` → **起動失敗** |
| `Statevia:ExecutionPolicy:LimitCeiling:MemoryLimitMiB` | テナント上限 `sandbox.memoryMiB` のデプロイ天井（設定時 64〜8192）。未設定は `Sandbox:MemoryLimitMiB`、それも無ければ 8192。`Sandbox:MemoryLimitMiB` が無いときは、この値が上書きの無いテナントの既定にもなる | 範囲外 → **起動失敗** |
| `Statevia:ExecutionPolicy:LimitCeiling:CpuLimit` | テナント上限 `sandbox.cpu` のデプロイ天井（設定時 0.25〜8.0、小数第 2 位まで）。未設定は `Sandbox:CpuLimit`、それも無ければ 8.0。`Sandbox:CpuLimit` が無いときは、この値が上書きの無いテナントの既定にもなる | 範囲外・小数第 3 位以下 → **起動失敗** |
| `Statevia:ExecutionPolicy:LimitCeiling:TimeoutSeconds` | テナント上限 `sandbox.timeoutSeconds` のデプロイ天井（設定時 10〜3600）。未設定は `Sandbox:TimeoutSeconds`、それも無ければ 3600 | 範囲外 → **起動失敗** |
| `Statevia:ExecutionPolicy:LimitCeiling:PrincipalGrantProjects` | テナント上限 `principal.grants.projects` のデプロイ天井（設定時 1〜32）。未設定は 32 | 範囲外 → **起動失敗** |
| `Statevia:ExecutionPolicy:LimitCeiling:PrincipalGrantDefinitions` | テナント上限 `principal.grants.definitions` のデプロイ天井（設定時 1〜128）。未設定は 128 | 範囲外 → **起動失敗** |
| `Statevia:ExecutionPolicy:LimitCeiling:TenantProjects` | テナント上限 `tenant.projects` のデプロイ天井（設定時 1〜1000）。未設定は 1000。既定の 200 より小さくすると、上書きの無いテナントの上限もこの値になる | 範囲外 → **起動失敗** |
| `Statevia:ExecutionPolicy:LimitCeiling:TenantDefinitions` | テナント上限 `tenant.definitions` のデプロイ天井（設定時 1〜10000）。未設定は 10000。既定の 2000 より小さくすると、上書きの無いテナントの上限もこの値になる | 範囲外 → **起動失敗** |
| `Statevia:ExecutionPolicy:LimitCeiling:TenantSchedules` | テナント上限 `tenant.schedules` のデプロイ天井（設定時 1〜2000）。未設定は 2000。既定の 500 より小さくすると、上書きの無いテナントの上限もこの値になる | 範囲外 → **起動失敗** |
| `Auth:Jwt:SigningKey` | JWT 署名シークレット（**Service API のみ**。専用 Worker / Scheduler は読まない） | 空 → **起動失敗**。Production / Staging では開発既定値および 32 文字未満も **起動失敗**（メッセージに鍵値は出さない）。Development の開発既定値は可 |
| `STATEVIA_SECRETS_KEY` | テナント秘密のマスター鍵（標準 Base64 の 32 バイト）。非空白なら `Statevia:Secrets:EncryptionKey` より優先する。Scheduler と Action Host はこの鍵を起動時に要求しない。Action Host では空白以外の値があると起動失敗する | **Service API** と **専用 Worker** の Production / Staging では未設定・開発用鍵・32 バイト以外 → **起動失敗**（メッセージに鍵値は出さない）。Development の未設定は起動する。Action Host は値があるだけで起動失敗する |
| `Statevia:Secrets:EncryptionKey` | `STATEVIA_SECRETS_KEY` が無いときに使うマスター鍵 | 上と同じ。Service API の Production / Staging では起動必須 |
| `Auth:Jwt:AccessTokenLifetimeMinutes` | トークン有効期間（分、≥1） | 範囲外 → **起動失敗** |
| `ExecutionProjectionQueue:*` | 投影キュー。`MaxGlobalQueueSize`（待ち行列の上限、≥1。既定 16384）と `ProjectionFlushDebounceMs`（同じ実行をまとめる時間、0〜250 ms。既定 50） | 範囲外 → **起動失敗** |
| `EventDelivery:Retry:*` | イベント配送リトライ | 範囲外・`MaxDelayMs < BaseDelayMs` → **起動失敗** |
| `Statevia:Runtime:EnableInProcess*` | API 内 Worker / DelayWait Scheduler / OwnershipRecovery / ScheduleDispatcher / CommandDedupPurge（期限切れの冪等キーの記録の削除）の On/Off。専用 scheduler プロセスはフラグでは止まらない | 既定 On。分離 compose は API 側を false |
| `Statevia:Runtime:Worker:MaxConcurrency` | Start / Resume のプロセス内同時件数（1〜64、コード既定 1。分離 compose 未設定時 16） | 範囲外 → **起動失敗** |
| `Statevia:Runtime:Worker:ActionParallelism` | Action の並列枠。1 プロセスで同時に呼ぶ Action の数（1〜64、既定 4）。`MaxConcurrency` とは別の値で、待機中の実行は枠を使わない。Worker を動かさないプロセスでは効かないが、範囲の検証は行う | 範囲外 → **起動失敗** |
| `Statevia:Runtime:Worker:CancelConcurrency` | Cancel 独立ループの同時件数（1〜8、既定 1） | 範囲外 → **起動失敗** |
| `Statevia:Runtime:Worker:NoProgressTimeout` | 非 Wait Running が無い無進捗の上限（30 秒〜24 時間、既定 10 分） | 範囲外 → **起動失敗** |
| `Statevia:Runtime:Worker:DrainTimeout` | Worker の停止で、処理中の実行が待機か終端に達するのを待つ上限時間（0〜1 時間、既定 5 分。0 は待たずに打ち切る）。プロセスの停止の猶予は、この値に 50 秒を足した長さまで自動で延びる。コンテナの実行環境の猶予は別に延ばす（[Worker を安全に止める](../guides/operations-docker.md#worker-を安全に止める)） | 範囲外 → **起動失敗** |
| `Statevia:Runtime:Worker:MaxAttempts` | work item の claim 試行上限（1〜1000、既定 20）。達した実行は `Failed` になる。所有獲得失敗は対象外 | 範囲外 → **起動失敗** |
| `Statevia:Runtime:Worker:MaxConsecutiveRestores` | ノードが新しく完了しないまま、続けて復元してよい回数（1〜1000、既定 10）。超える実行は `Failed` になる（[durability.md](../concepts/durability.md#続けられない実行の扱い)） | 範囲外 → **起動失敗** |

`Sandbox` の 3 キーと `LimitCeiling` は、Service API・Worker・Scheduler とブートストラップ CLI が同じ値を読む前提である。テナント上限の決まりは [actions/platform.md §4.3](../specifications/actions/platform.md#43-テナント上限ソフトリミット)。

検証方針（起動失敗 / 警告＋既定値 / 機能無効）の規約は [`docs/development-guidelines.md`](../development-guidelines.md) §4.1（Options 検証）を参照。

Action Host のプロセス環境では、`DATABASE_URL`、`STATEVIA_SECRETS_KEY`、`Statevia__Secrets__EncryptionKey`、`STATEVIA_SMTP_HOST`、`STATEVIA_SMTP_PORT`、`STATEVIA_SMTP_USER`、`STATEVIA_SMTP_PASSWORD`、`STATEVIA_SMTP_FROM`、`STATEVIA_NOTIFICATION_SMTP_SOURCE`、`STATEVIA_BOOTSTRAP_PASSWORD`、`Auth__Jwt__SigningKey` に空白以外の値があると起動しない。メッセージに値は出ない。許可リスト外のその他は Module ロード前に消える。compose の `action-host` は `./modules` を読み取り専用でマウントし、`service-api` は読み書きのままである。Container は `ModulesHostPath` があるとき実行テナントのディレクトリだけを読み取り専用で渡し、環境変数は `ASPNETCORE_URLS` と `STATEVIA_MODULES_PATH` だけである。

詳細: [actions/platform.md](../specifications/actions/platform.md)、[operations-docker.md](../guides/operations-docker.md)、[action-host.md](../guides/action-host.md)。

OpenAPI: [api-openapi.md](api-openapi.md)。
