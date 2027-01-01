# 運用: Docker Compose

| 項目 | 値 |
| --- | --- |
| 種別 | Guide |
| Version | 1.29 |
| 更新日 | 2027-01-01 |
| 関連 | [getting-started.md](getting-started.md), [action-host.md](action-host.md), [capacity-load-testing.md](capacity-load-testing.md), [operations-logging.md](operations-logging.md), [environment-variables.md](../reference/environment-variables.md) |

---

**Version 1.29（2027-01-01）**: Checkpoint の形式の版が 4 になった。終わっていない実行をすべて終わらせてから更新する手順は変わらない。

**Version 1.28（2026-12-31）**: Checkpoint の形式の版が 3 になった。終わらせずに更新した実行の扱いと、列を消すマイグレーションの当て方を書いた。

**Version 1.27（2026-12-31）**: 期限切れの冪等キーの記録の削除を、Scheduler（分けない構成では Service API）が行うことを書いた。

**Version 1.26（2026-12-30）**: リモートの取得元からの Module の取得に、1 件ごとの期限（5 分）が付いたことを書いた。

**Version 1.25（2026-12-30）**: リモートの取得元の Module を reload で読み直すのは、`default` テナントで呼んだときだけであることを書いた。

**Version 1.24（2026-12-30）**: Module に `module.yaml` が必須になった。置き換えた Module は再起動で反映する。

**Version 1.23（2026-12-27）**: Checkpoint の形式が変わる版へ更新する手順と、Action の並列枠の変え方を書いた。

**Version 1.22（2026-12-22）**: 表を消すマイグレーションを当てる順番を書いた。

**Version 1.21（2026-12-19）**: 停止の猶予に足す後片付けの時間を 30 秒から 50 秒に直した。

**Version 1.20（2026-12-11）**: Worker を安全に止める手順（ドレインと停止の猶予）を追加。

**Version 1.19（2026-11-22）**: Action Module の load 状態を Studio の `/admin/modules`（テナント管理者）でも確かめられることを追記。reload は CLI のまま。

**Version 1.18（2026-11-01）**: Service API / Worker をホストの VS Code で動かし、ほかをコンテナのままにするデバッグ手順と `compose/debug-host-api.yml` を追加。

**Version 1.17（2026-10-31）**: Action Module のソース（`dotnet/modules/`）と、実行時の modules ルート（リポジトリルートの `modules/`）の分担を追記。

**Version 1.16（2026-10-31）**: 重ね合わせファイルを `compose/` へ移した（`compose/split-runtime.yml` / `compose/logging.yml` / `compose/logging-split.yml`）。`.env` の `COMPOSE_FILE` で重ねるファイルを固定する手順を追加。

**Version 1.15（2026-10-14）**: 台数を増やさないコンテナは `container_name` でレプリカ番号を付けない。`worker` は `--scale` のため付けない。

**Version 1.14（2026-09-27）**: 分離 scheduler が定期実行の claim と Start enqueue を担う。API 側 `EnableInProcessScheduleDispatcher` は overlay で false。

**Version 1.13（2026-09-18）**: 分離 compose の Worker `MaxConcurrency` 未設定時を 16 にする（API 内既定 1 は据え置き）。

**Version 1.12（2026-09-16）**: ログ収集の詳細を [operations-logging.md](operations-logging.md) へ移し、本書は起動コマンドの要約に留める。

**Version 1.10（2026-09-16）**: logging overlay の Grafana を 13.2.1 にする（日本語 UI は 12.0 以降。11.6 には `ja-JP` が無い）。

**Version 1.9（2026-09-16）**: logging overlay の Grafana 既定 UI を日本語（`ja-JP`）にする。

**Version 1.8（2026-09-15）**: logging overlay の Grafana に ops ログ用ダッシュボードを追加（件数・HTTP 完了・LogLevel・本文。既定 6 時間）。

リポジトリ直下の `docker-compose.yml` で **PostgreSQL 16**・**Service API（C#）**・**UI（Next.js）**・**Action Host** を起動できます。

## 前提

- Docker / Docker Compose が利用できること
- リポジトリルートに **`.env`** があること（初回は `cp .env.example .env`）。`POSTGRES_*` は compose の `postgres` / `service-api` で共有する
- 初回は **EF Core マイグレーション**で DB スキーマを作成する（`service-api` コンテナ起動前または起動後にホストから実行する運用が一般的）
- 既存の DB を更新するとき、表や列を消すマイグレーション（例: `DropExecutionCursors`、`DropExecutionRestartLost`）は、Service API と Worker をすべて新しい版に入れ替えてから当てる。古い版が残っていると、消した表や列を使う処理が失敗する
- 反対に、列を足すマイグレーション（例: `AddExecutionGraphHash`）は、新しい版の Service API と Worker を起動する前に当てる。先に起動すると、まだ無い列を読み書きする処理が失敗する

## 起動

```bash
cp .env.example .env   # 初回のみ
docker compose up -d postgres
# マイグレーション（ホストから。DB ホスト名は localhost）
set -a && source .env && set +a
export DATABASE_URL="postgres://${POSTGRES_USER}:${POSTGRES_PASSWORD}@localhost:${POSTGRES_PORT}/${POSTGRES_DB}"
cd dotnet/service/api && dotnet ef database update --project Statevia.Service.Api
docker compose up -d
```

- **PostgreSQL**: `localhost:5432`（ユーザー/DB: `statevia` / `statevia`）
- **Service API**: `http://localhost:8080`（`DATABASE_URL` は compose 内で `POSTGRES_*` から組み立て。ホストからの `ef` は `.env` または手元の URL）
- **Action Host**（gRPC）: ホストからは `http://localhost:5001` と `http://localhost:5002`。compose は `Statevia__ActionHost__Endpoints__0=http://action-host-1:5001` と `Endpoints__1=http://action-host-2:5001` を Service API / Worker に渡し、`BaseUrl` は空にする。OutOfProcess 実行に使う。
- **UI**: `http://localhost:3000`（`SERVICE_API_INTERNAL_BASE=http://service-api:8080`）

## ランタイム分離（任意: Worker / Scheduler）

既定の compose では **Worker / DelayWait Scheduler / Ownership Recovery / 定期実行 Dispatcher / 期限切れの冪等キーの記録の削除は Service API プロセス内**で動作します（`Statevia:Runtime:EnableInProcess*` 既定 `true`。Dispatcher は `EnableInProcessScheduleDispatcher`）。API 内ワーカーで `MaxConcurrency` を 1 より大きくすると、実行負荷が API プロセスに乗ります。

プロセスを分ける場合は、override ファイル `compose/split-runtime.yml` を追加します。これだけで次の両方が同時に効きます。

1. `service-api` の `Statevia__Runtime__EnableInProcess*` を `false` にする
2. `scheduler` / `worker` コンテナを起動する

```bash
docker compose -f docker-compose.yml -f compose/split-runtime.yml up -d
```

| サービス | 役割 |
| -------- | ---- |
| scheduler | 期限切れ DelayWait の排他 claim+Resume enqueue、checkpoint 所有 recovery、期限到来スケジュールの claim と Start enqueue、期限切れの冪等キーの記録（`command_dedup`）の削除。Engine と Action Host は動かさない。実行本体は worker |
| worker | `execution_work_items` の claim と Start / Resume / Cancel / recovery 実行 |

分離 overlay は API の `EnableInProcessScheduleDispatcher` も `false` にします。API 内 Dispatcher を true のまま scheduler コンテナを足すと、同じ枠を二重に claim し得ます。専用 scheduler プロセスは当該フラグでは止まらず、DelayWait・OwnershipRecovery・スケジュール発火・期限切れの冪等キーの記録の削除を常時担当します。外部 Cron から `POST /v1/executions` する運用は残ります。Studio にスケジュール画面はありません。

`worker` には `container_name` が無いので、台数は `--scale worker=N` で増やせます。それ以外のサービスは名前を固定し、Compose が付ける末尾のレプリカ番号は付きません。プロセス内スロットと Cancel ループは環境変数です（未設定時は 16 と 1。許容範囲は [environment-variables.md](../reference/environment-variables.md)）。

スロットは未設定時 16 です。変えるときだけ `STATEVIA_WORKER_MAX_CONCURRENCY` を付けます。

```bash
docker compose -f docker-compose.yml -f compose/split-runtime.yml \
  up -d --scale worker=2 --force-recreate worker
```

1 台の Worker が同時に呼ぶ Action の数（Action の並列枠）は、既定で 4 です。時間のかかる Action が多いときは、`worker` の `environment` に `Statevia__Runtime__Worker__ActionParallelism` を足して広げます。`.env` からは変えられません。目安は [service-capacity.md](../reference/service-capacity.md#action-の並列枠と完了レート) です。

### Worker を安全に止める

Worker は停止の合図（SIGTERM）を受けると、処理中の実行を待機か終端まで進めてから止まります（ドレイン。動きは [durability.md](../concepts/durability.md#計画的な停止ドレイン)）。この時間を確保できるように、コンテナの実行環境が強制終了するまでの猶予を設定してください。

| 設定 | 既定 | 決め方 |
| --- | --- | --- |
| `Statevia__Runtime__Worker__DrainTimeout` | 5 分 | いちばん長い Action にかかる時間より長くする。上限は 1 時間 |
| コンテナの停止の猶予 | compose では 6 分（`stop_grace_period`） | `DrainTimeout` に、後片付けの 50 秒と余裕を足す |

- compose では `worker` と `service-api`（既定の構成では Worker を内蔵する）の `stop_grace_period` を 6 分にしてあります。`DrainTimeout` を延ばすときは、こちらも延ばします。
- **Kubernetes では、Pod の `terminationGracePeriodSeconds` が既定の 30 秒のままでは足りません。** 既定の `DrainTimeout` なら 360 以上にします。
- 猶予が足りないと、ドレインの途中で強制終了されます。途中だった実行は `FAILED` になるか、最後の待機からやり直しになります。分岐の合流の後だった実行は、`ACTIVE` のまま残ります。
- 止めている間もほかの処理を進めるには、Worker を 2 台以上にします。1 台だけだと、止めている間は新しい実行も、分岐の子も始まりません。

止めるときは `docker stop`、`docker compose stop`、`docker compose up -d`（作り直し）を使います。`docker kill` と `docker compose kill` は、待たずに強制終了します。

止まり方は Worker のログで確かめます。

| EventId | 意味 | 対応 |
| --- | --- | --- |
| `70011` | ドレインを始めた。`InFlightCount` は処理中の work item の件数 | 不要 |
| `70012` | 上限時間の内に終わった | 不要 |
| `70013`（Warning） | 上限時間を過ぎ、実行を打ち切った。`ExecutionIds` が対象 | その実行が `FAILED` になっていないか、`ACTIVE` のまま進まなくなっていないかを確かめる（[途中で止まった実行の扱い](../concepts/durability.md#途中で止まった実行の扱い)）。繰り返すなら `DrainTimeout` と停止の猶予を延ばす |
| `70014`（Warning） | 打ち切った実行を手放せなかった | 不要（lease が切れた後にほかの Worker が引き継ぐ） |

### 分離をやめる

通常の `docker compose up -d` では `scheduler` / `worker` は定義されず、API 内 HostedService のままです。分離をやめるときは次のように戻します。

```bash
docker compose -f docker-compose.yml -f compose/split-runtime.yml down
docker compose up -d
```

## Checkpoint の形式が変わる版へ更新する

Checkpoint（実行を続きから再開するための記録）の形式の版は、2026-12 に 1 から 2、続けて 2 から 3、2027-01 に 3 から 4 へ変わりました。新しい Worker は古い版を読めず、変換する仕組みもありません。**版 3 以前の Checkpoint を書く版から更新するときは、先に、終わっていない実行をすべて終わらせてください。**

終わらせずに更新すると、待機などで止まっていた実行は、再開したときに失敗理由 `execution.restore_failed` で `Failed` になります。キャンセルすれば `Cancelled` になります。

1. 新しい実行が始まらないようにする。定期実行を無効にし、外部からの開始も止める。
2. 古い版のまま、動いている実行が終わるのを待つ。待機中の実行は、再開するかキャンセルする。
3. 残りが 0 件になったことを、全テナントについて DB で確かめる。

   ```sql
   SELECT count(*) FROM executions WHERE status NOT IN ('Completed', 'Failed', 'Cancelled');
   ```

   続けて、最後のグラフがすべて書き終わったことも確かめる。0 件になるまで、古い版を動かしたまま待つ。残したまま更新すると、その実行のグラフは最後まで反映されない。

   ```sql
   SELECT count(*) FROM execution_runtime_checkpoints WHERE checkpoint_seq > 0;
   ```

4. Service API と Worker をすべて止め、列を足すマイグレーションを当ててから、新しい版で起動する。古い Worker と新しい Worker を同時に動かさない。
5. 止めた定期実行を有効に戻す。

実行を残さなくてよい開発環境では、代わりに DB を作り直せます。定義・ユーザー・監査記録も含めて、DB のデータはすべて消えます。

## ログ収集例（任意: Fluent Bit / Loki / Grafana）

既定の `docker compose up -d` ではログ基盤は起動しません。手順・Org 写像・JSON パス・保持は [operations-logging.md](operations-logging.md) です。契約は [logging-operations.md](../specifications/platform/logging-operations.md) です。

```bash
docker compose -f docker-compose.yml -f compose/logging.yml up -d
```

Grafana は `http://localhost:3001`。データソースは `statevia-ops`（オペレータ Org）。ランタイム分離と同時なら `compose/logging-split.yml` も並べます。fluentd ドライバが不通なら `STATEVIA_FLUENTD_ADDRESS=host.docker.internal:24224`。

## 重ねるファイルを `.env` で固定する（任意）

重ね合わせるファイルは `compose/` にあります。ランタイム分離とログ収集を両方使う 4 ファイル重ねは次のとおりです。

```bash
docker compose -f docker-compose.yml -f compose/split-runtime.yml \
  -f compose/logging.yml -f compose/logging-split.yml up -d --build
```

毎回 `-f` を並べる代わりに、手元の `.env` に `COMPOSE_FILE` を書くと、`docker compose up -d --build` だけで同じファイルを重ねます。区切りは Windows では `;`、macOS / Linux では `:` です（`.env.example` に例があります）。

```dotenv
# Windows
COMPOSE_FILE=docker-compose.yml;compose/split-runtime.yml;compose/logging.yml;compose/logging-split.yml
```

`compose/` の中のファイルの相対パス（`./dotnet`、`./modules`、`./compose/logging/...`）は、最初に指定する `docker-compose.yml` の場所（リポジトリルート）を基準に解決されます。`docker compose` はリポジトリルートで実行してください。

## VS Code でデバッグする（任意）

コンテナのイメージは Release ビルドで、デバッガも入っていません。ブレークポイントで止めたいサービスだけをホストの VS Code で動かし、ほかはコンテナのままにします。ランタイム分離の構成では、ワークフローの実行（Engine）は worker が担います。API の処理を追うなら Service API、実行を追うなら Worker をホストで動かします。

| 動かすもの | compose 側の操作 | ホストのプロセスの待受・接続先 |
| ---------- | ---------------- | ------------------------------ |
| Service API | `compose/debug-host-api.yml` を最後に重ねる。`service-api` コンテナを起動せず、`ui-studio` は `http://host.docker.internal:8080` へつなぐ | `http://localhost:8080` で待ち受ける |
| Worker | `--scale worker=0` を付けて起動する | — |

Service API をホストで動かすときは次のように起動します。既に動いている `service-api` コンテナは、この `up` では止まりません。先に `docker compose stop service-api` で止めます。

```bash
docker compose -f docker-compose.yml -f compose/split-runtime.yml \
  -f compose/logging.yml -f compose/logging-split.yml \
  -f compose/debug-host-api.yml up -d --build
```

Worker をホストで動かすときは、いつもの重ね合わせに `--scale worker=0` を付けます。

ホストのプロセスには、コンテナと同じ設定を `localhost` 宛てで渡します（VS Code では `launch.json` の `env`）。

| 変数 | 値 |
| ---- | -- |
| `DATABASE_URL` | `postgres://<POSTGRES_USER>:<POSTGRES_PASSWORD>@localhost:5432/<POSTGRES_DB>` |
| `STATEVIA_MODULES_PATH` | リポジトリルートの `modules/`（コンテナがマウントする場所と同じ） |
| `Statevia__ActionHost__BaseUrl` | `http://localhost:5001`。`Endpoints` は付けない。Windows では値が空の環境変数が渡らず、appsettings の `BaseUrl` が残って併記の起動時検証で落ちる |
| `ASPNETCORE_ENVIRONMENT`（Worker は `DOTNET_ENVIRONMENT` も） | `Development` |
| `ASPNETCORE_URLS`（Service API のみ） | `http://localhost:8080` |
| `Statevia__Runtime__EnableInProcess*`（Service API のみ） | 分離構成ではすべて `false`。`true` のままだと worker コンテナと二重に実行する |

注意点:

- ホストで動かしたプロセスのログは VS Code のコンソールに出ます。fluentd ドライバを通らないので、Grafana には届きません。
- 元に戻すときは、`compose/debug-host-api.yml` と `--scale worker=0` を外して `up -d` します。

## ヘルス

- Service API: `GET http://localhost:8080/v1/health` → `{ "status": "ok" }`
- compose の `service-api` は同じ URL をコンテナ内から確認し、成功するまで `ui-studio` を起動しない。データベースへの到達は見ない。

## 容量・負荷計測

暫定の件数指針は [service-capacity.md](../reference/service-capacity.md) です。計測手順は [capacity-load-testing.md](capacity-load-testing.md) です。本 Guide に数値は書きません。現行の参照構成はランタイム分離（`compose/split-runtime.yml`）です。

## API ドキュメント（OpenAPI / Scalar）

`docker compose` の **service-api** は `ASPNETCORE_ENVIRONMENT=Development` のため、次にアクセスできます。

- Scalar UI: `http://localhost:8080/scalar/v1`
- OpenAPI JSON: `http://localhost:8080/swagger/v1/swagger.json`

**本番向けに service-api イメージだけ**を Production で動かす場合は、上記は **既定で無効**です。意図的に有効化する場合は `STATEVIA_ENABLE_API_DOCS=true` を設定してください（API 構造の露出に注意）。同じ Production では EF Core の SQL 本文も既定で出ません。一時確認は `Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command=Information`。遅いクエリは PostgreSQL 側で分析します。

## トラブルシュート

- compose のサービス名を変更したあと `port is already allocated` や `Found orphan containers` が出る → 旧コンテナ（例: `statevia-core-api-1`, `statevia-ui-1`）がポートを占有している。`docker compose up -d --remove-orphans` で orphan を削除するか、`docker compose down --remove-orphans` のあと再起動する
- マイグレーション未適用で API が失敗する → `database update` を実行してから `service-api` を再起動
- UI から API に届かない → compose では `ui-studio` → `service-api` は内部 DNS 名。ブラウザからは UI のプロキシ（`/api/core/...`）経由でアクセス
- Service API が起動直後に落ちる（`OptionsValidationException`）→ `Statevia:ExecutionPolicy:Sandbox:Docker:*` の範囲外値や `Auth:Jwt:*` の不正を確認。キー名と制約はログに出る（値は出ない）。許容範囲は [environment-variables.md](../reference/environment-variables.md)。専用 Worker は `Auth:Jwt:*` を検証しない
- 同上で `EventDelivery:Retry:*` も確認 → とくに `MaxDelayMs < BaseDelayMs` は以前黙認されていた誤設定でも **起動失敗**になる
- Container 実行だけ失敗し API は起動する → `Docker:Image` 未設定は起動時検証の対象外（実行時 `SandboxRuntimeUnavailable`）。Image を設定する

## 環境変数（参照）

| サービス   | 主な変数 |
| ---------- | -------- |
| service-api | `DATABASE_URL`（`POSTGRES_*` から組み立て）, `ASPNETCORE_URLS`, `ASPNETCORE_ENVIRONMENT`（compose では `Development`）。分離時は override で `Statevia__Runtime__EnableInProcess*=false`。ブラウザから API へ直叩きする場合のみ `Statevia__Cors__AllowedOrigins__0`（未設定時はクロスオリジン不許可。Studio はプロキシ） |
| postgres    | `POSTGRES_USER`, `POSTGRES_PASSWORD`, `POSTGRES_DB`（`.env` / `.env.example`） |
| action-host | `ASPNETCORE_URLS`（compose では `http://+:5001`）, `STATEVIA_MODULES_PATH`（`/app/modules`） |
| scheduler / worker | `DATABASE_URL`（`compose/split-runtime.yml`）。ローカル compose は `DOTNET_ENVIRONMENT=Development`（Generic Host。ASP.NET イメージ既定の Production を上書き）。worker は `Statevia__ActionHost__Endpoints__0` と `Endpoints__1` を API と共有し、`BaseUrl` は空。JWT 署名鍵は不要。並列は `Statevia__Runtime__Worker__MaxConcurrency`（API 内既定 1、分離 compose 未設定時 16。範囲 1〜64）。Cancel 独立ループは `Statevia__Runtime__Worker__CancelConcurrency`（未設定時 1。範囲 1〜8）。分離 compose では `STATEVIA_WORKER_MAX_CONCURRENCY` / `STATEVIA_WORKER_CANCEL_CONCURRENCY` で上書き。watchdog は `Statevia__Runtime__Worker__NoProgressTimeout`（既定 `00:10:00`。長い Action は対象外）。停止時に待つ上限は `Statevia__Runtime__Worker__DrainTimeout`（既定 `00:05:00`。[Worker を安全に止める](#worker-を安全に止める)）。API 内ワーカーでも同じキー |
| ui-studio  | `SERVICE_API_INTERNAL_BASE` |

詳細は `docker-compose.yml` / `compose/split-runtime.yml` と [environment-variables.md](../reference/environment-variables.md) を参照してください。

## Action Module（plugins）

Service API は起動時に **modules ルート**（`STATEVIA_MODULES_PATH` または `Statevia:Modules:Path`、未設定時は `{ContentRoot}/modules`）を **テナント別**（`{modulesRoot}/{tenantKey}/{module}/`）に scan して Action Module を load する。Module ディレクトリの直下に `module.yaml` が要る（[module-zip-layout.md](../specifications/actions/module-zip-layout.md)）。新しい Module は add-only watcher か明示 reload で読み込む。読み込み済みの Module の更新・削除の反映には、Service API・Worker・Action Host の**再起動**が必要。

compose は、リポジトリルートの `modules/` を実行時の modules ルートとして `/app/modules` にマウントする。このディレクトリは git 管理外で、置かれるのはテナントごとのディレクトリ（`modules/<テナントキー>/<Module>/`）だけである。書き込むのは次の 2 つで、Service API が Module を書き込む HTTP エンドポイントは無い。

- **ホストでのビルド**: リファレンス Module（ソースは `dotnet/modules/reference/`）をビルドすると、DLL と `module.yaml` を `modules/default/<ModuleId>/` へコピーする。コピー先の基点は `dotnet/Directory.Build.props` の `StateviaModulesOutputRoot`。
- **CLI の `statevia module install`**: 後述の手順で `modules/<テナントキー>/` に展開する。

Module のソースは `dotnet/modules/` に置き、`modules/` には置かない（`modules/` 直下のディレクトリはテナントとして読まれる）。手元実験用の Module のソースは `dotnet/modules/local/`（git 管理外）に置く。

**Action Host**（`docker compose` の `action-host-1` と `action-host-2`）は同じ `./modules` ボリュームを読み取り専用でマウントし、**別プロセス**で Module を ALC load して gRPC 実行する。Service API は `Statevia:ActionHost:Endpoints`（compose では `http://action-host-1:5001` と `http://action-host-2:5001`）で接続する。未設定のとき、OutOfProcess が必要な実行は失敗する（安全側）。手順は [action-host.md](action-host.md)。

### 配置（CLI）

```bash
dotnet build dotnet/service/cli/statevia-cli.sln
dotnet run --project dotnet/service/cli/Statevia.Service.Cli -- auth login \
  --api-base http://localhost:8080 \
  --tenant default \
  --username ops
dotnet run --project dotnet/service/cli/Statevia.Service.Cli -- module install ./my-module.zip \
  --modules-path ./modules \
  --tenant default \
  --api-base http://localhost:8080
```

CI ではスコープ `modules.reload` の API キーを `--api-key` または `STATEVIA_API_KEY` に渡します。

- 展開先は **`{modulesRoot}/{tenantKey}/`**（`--tenant` 必須。例: `./modules/default/...`）。
- `--skip-reload` で filesystem 配置のみ。
- CLI を使わずに手で置くときは、別の場所でファイルをそろえてからディレクトリごと移すか、`module.yaml` を最後に置く。監視は、そろう前の Module も読み込み、読み込んだ状態は再起動まで変わらない。
- reload の `X-Tenant-Id` は install の `--tenant` と一致する。認証は `statevia auth login` の資格情報、またはスコープ `modules.reload` の API キー。
- **セキュリティ**: modules ルートへの書き込みは運用者・デプロイの信頼境界とする（テナントが HTTP から任意配置できない）。

### 運用確認

- `GET /v1/admin/modules`（テナント管理者 JWT または `modules.read`）で **自テナント**の load 状態一覧。テナント管理者は Studio の `/admin/modules`（「アクションモジュール」）でも同じ一覧を見られる。画面は reload しない。
- `POST /internal/modules/reload`（テナント管理者 JWT または `modules.reload`）で **自テナント**の再 scan / load。リモートの取得元（OCI・S3・Git）は全体で共有するので、`default` テナントで呼んだときだけ読み直す。取得元が復旧したあとの反映は、`default` テナントの reload か再起動で行う。
- リモートの取得元からの取得は、`Artifacts` の 1 件ごとに 5 分で打ち切る（変更はできない）。打ち切った Module は登録せず、残りの Module の取得を続ける。どれを打ち切ったかは、`Failed to materialize` で始まる Error のログの `TimeoutException` で確かめる。メッセージに `deadline` があれば 5 分の期限、`client's own timeout` があれば取得元のクライアント自身の期限（Git は 1 リクエスト 100 秒）で打ち切られている。
- 取得は 1 件ずつ順に行う。止まる取得元が複数あると、起動と reload は最長で「件数 × 5 分」かかる。
- reload の応答を待たずに呼び出し側が切断すると、reload 全体が止まり、取得済みの Module も登録しない。CLI の `module install` は応答を最長で 1 時間待つ。取得にそれより長くかかるときは、応答をさらに長く待てるクライアントで `POST /internal/modules/reload` を呼ぶか、再起動する。API の前にリバースプロキシを置くときは、プロキシの応答待ちの期限も取得にかかる時間より長くする。

詳細は `docs/architecture/repository-layout.md` と `docs/specifications/actions/module-zip-layout.md` を参照。
