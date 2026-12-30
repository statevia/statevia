# CLI リファレンス

| 項目 | 値 |
| --- | --- |
| 種別 | Guide |
| Version | 1.15 |
| 更新日 | 2026-12-30 |
| 関連 | [../../dotnet/service/cli/Statevia.Service.Cli/](../../dotnet/service/cli/Statevia.Service.Cli/) |

---

統合 CLI **`statevia`**（`dotnet/service/cli/Statevia.Service.Cli`）のサブコマンド一覧。

## 実行方法

本ガイドの例は、PATH 上の **`statevia`** を前提にします。

```bash
statevia <subcommand> [options]
```

ランタイム同梱の単一ファイルは、リポジトリルートから次で出力します。Windows（x64）の例です。

```powershell
dotnet publish dotnet/service/cli/Statevia.Service.Cli/Statevia.Service.Cli.csproj `
  -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\artifacts\statevia
```

成果物は `artifacts/statevia/statevia.exe` です。このフォルダを PATH に入れるか、フルパスで実行します。Linux / macOS では `-r` を `linux-x64` または `osx-arm64` に変えます（ファイル名は `statevia`）。

exe を使わない場合は `dotnet run` でも同じサブコマンドを呼べます。`--` 以降が CLI 引数です。

```bash
cd dotnet/service/cli
dotnet run --project Statevia.Service.Cli -- <subcommand> [options]
```

`dotnet build -c Release` だけでも `bin/Release/net10.0/statevia.exe` は出ますが、同じフォルダの DLL と **.NET 10 ランタイム**が必要です。

## ホームディレクトリ（`STATEVIA_HOME`）

CLI の非秘密設定・JWT・API キーは **`{UserProfile}/.statevia`** に置きます。環境変数 `STATEVIA_HOME` でホームディレクトリを差し替えられます（テスト／CI の隔離用）。

```text
{UserProfile}/.statevia/     # または STATEVIA_HOME
  config                     # 非秘密 JSON（apiBase, tenant, modulesPath）
  credentials                # JWT（auth login）
  secrets                    # API キーのみ
```

作業ディレクトリ相対の `.statevia/` は **使いません**。同じ名前のファイルがあっても読みません。

設定値（`api-base` / `tenant` / `modules-path`）の優先順位は **フラグ > 対応する環境変数 > ホーム `config`** です。

`api-base` は `http://` か `https://` で始まる絶対 URL で指定します。`localhost:8080` のようにスキームが無い値は、どの源泉の値でも、API を呼ぶサブコマンドと `config set` がエラー（終了コード 1）にします。`module install` は展開の前に確かめるので、既存の Module は変わりません。

| 環境変数 | 対象 |
| --- | --- |
| `STATEVIA_HOME` | ホームディレクトリ |
| `STATEVIA_API_BASE` | `api-base` |
| `STATEVIA_TENANT` | `tenant` |
| `STATEVIA_MODULES_PATH` | `modules-path` |
| `STATEVIA_API_KEY` | API キー（ホーム `secrets` より優先） |
| `STATEVIA_CREDENTIALS_FILE` | JWT ファイルの絶対パス上書き（移行用） |

## `def validate`

ワークフロー定義 YAML を `POST /v1/definitions/validate` で検証します。catalog には保存しません。states / nodes とも create / publish と同じ受理規則です。API 不通時に Engine へ落とす経路はありません。

```bash
statevia def validate path/to/workflow.yaml
statevia def validate path/to/workflow.yaml --name override-name
```

| 引数 / フラグ | 説明 |
| --- | --- |
| `yaml-file` | 検証対象の YAML ファイル（位置引数） |
| `--name` | 任意。ボディの `name`。省略時は YAML から API が実効名を決める |
| `--api-base` / `--tenant` / `--api-key` | 他の `def` サブコマンドと同じ（フラグ > 環境変数 > ホーム） |

`--idempotency-key` はありません。成功時は API JSON（`valid` / `name`）を stdout へ。422 などのエラー JSON は stderr。人間向けの「Validation: OK」や状態一覧は出しません。認証が無いときは非ゼロで `auth login` を案内します。親コマンドは **`def` のみ**です（`definition` エイリアスはありません）。

## `def`（定義 catalog）

Service API の定義運用コアを呼びます。認証は `auth login` または `--api-key` / ホーム `secrets` です。`--api-base` / `--tenant` はフラグ > 環境変数 > ホーム `config` です。

```bash
statevia def create --file path/to/workflow.yaml --project-id <project-uuid>
# --name 省略時は YAML の workflow 名。両方あるときは --name 優先

statevia def publish <id> --file path/to/workflow.yaml
statevia def list
statevia def get <id>
statevia def delete <id>
# 確認プロンプトなし。catalog の論理削除（204 は stdout 空）

statevia def restore <id>
```

| サブコマンド | HTTP |
| --- | --- |
| `validate <yaml-file> [--name]` | `POST /v1/definitions/validate` |
| `create --file --project-id [--name]` | `POST /v1/definitions` |
| `publish <id> --file [--name]` | `PUT /v1/definitions/{id}`（版追加） |
| `list` | `GET /v1/definitions`（`--limit` 既定 50、`--offset` 既定 0） |
| `get <id>` | `GET /v1/definitions/{id}` |
| `delete <id>` | `DELETE /v1/definitions/{id}` |
| `restore <id>` | `POST /v1/definitions/{id}/restore` |

`create` の `--project-id` は必須で、定義を置く Project の UUID を渡します。呼び出し元が Publisher 以上で所属している Project でなければなりません。省略すると API を呼ばずに失敗します。Project の UUID は `GET /v1/projects`（所属 Project の一覧）の `projectId` で確かめます。`publish` は所属 Project を変えないので `--project-id` を取りません。

`list` の任意フィルタ: `--name` / `--sort-by`（`createdAt` / `name` / `updatedAt`）/ `--sort-order`（`asc` / `desc`）/ `--include-deleted`。許可値以外は API が 422 を返します。`create` / `publish` / `delete` / `restore` には任意 `--idempotency-key`（未指定時は自動生成しない）。`validate` には付けない。成功時は API JSON を stdout へ（204 は空）。graph / SSE は対象外です。パスの `id` は 1 セグメントだけを許し、`/` や `..` は拒否します。

## `exec`（実行）

```bash
statevia exec start <definition-id> [--version N] [--version-id <uuid>] [--input input.json]
statevia exec list
statevia exec get <id>
statevia exec waits <id>
statevia exec cancel <id>
statevia exec resume <id> --node <nodeId> --event <resumeKey>
```

| サブコマンド | HTTP |
| --- | --- |
| `start <definition-id>` | `POST /v1/executions` |
| `list` | `GET /v1/executions`（`--limit` 既定 50） |
| `get <id>` | `GET /v1/executions/{id}` |
| `waits <id>` | `GET /v1/executions/{id}/waits`（未完了 Wait の `nodeId` / `nodeName` / `allowedEvents`。`input` / `output` なし） |
| `cancel <id>` | `POST /v1/executions/{id}/cancel` |
| `resume <id> --node --event` | `POST /v1/executions/{id}/nodes/{nodeId}/resume`（body `resumeKey`） |

`list` の任意フィルタ: `--status` / `--name` / `--definition-id` / `--sort-by`（`updatedAt` / `displayId` / `startedAt`）/ `--sort-order`（`asc` / `desc`）。許可値以外は API が 422 を返します。Wait 再開の正本は `resume` のみです（`POST .../events` は呼びません）。再開キーは `exec waits` で取ります。`--wait` や graph / events / SSE は対象外です。パスに載せる `id` と `--node` は 1 セグメントだけを許し、`/` や `..` は拒否します。

認証が無いときは非ゼロで `statevia auth login` を案内します。

## `config set` / `config get` / `config unset`

ホームの設定を読み書きします。書き先は常に `STATEVIA_HOME` です。

```bash
statevia config set
# 引数なし: api-base / tenant / modules-path / api-key を順に尋ねる
# 既存値は初期値として表示（API キーは ********）。Enter で維持、入力で上書き

statevia config set api-base http://localhost:8080
statevia config set tenant
# キーのみ: その項目だけ尋ねる

statevia config set api-key
# TTY では入力中を * でマスクする（標準出力に実値は出さない）

statevia config get
statevia config get tenant
statevia config unset api-key
```

| キー | 書き先 |
| --- | --- |
| `api-base` / `tenant` / `modules-path` | `{STATEVIA_HOME}/config` |
| `api-key` | `{STATEVIA_HOME}/secrets`（Unix は 0600） |

対話の初期値はホームに保存済みの値です（環境変数の実効値はファイルへ書き戻しません）。値の削除は `unset` です。

`get` は優先順位適用後の実効値です。未設定は `(unset)`。API キーは設定済みなら `********`。JWT は出しません。

## `auth login` / `auth logout`

Service API にログインし、資格情報を **`{STATEVIA_HOME}/credentials`**（環境変数 `STATEVIA_CREDENTIALS_FILE` で上書き可）へ保存します。Unix ではファイル権限を所有者読み書き（0600）にします。トークンは標準出力に出しません。

`--api-base` / `--tenant` はホーム `config` または環境変数があれば省略できます。成功時は解決した `apiBase` / `tenant` をホーム `config` へ書き戻します。

```bash
statevia auth login \
  --api-base http://localhost:8080 \
  --tenant default \
  --username ops
# --password を省略するとプロンプトで入力する

statevia auth logout
```

| オプション（login） | 説明 |
| --- | --- |
| `--api-base`, `-a` | Service API の基底 URL。省略時は `STATEVIA_API_BASE` またはホーム `config` |
| `--tenant`, `-t` | テナントキー。省略時は `STATEVIA_TENANT` またはホーム `config` |
| `--username`, `-u` | **必須**。ログインユーザー名（1〜64 文字。先頭・末尾は英数字。途中のみハイフン・アンダースコア・ドット） |
| `--password`, `-p` | パスワード（省略時はプロンプト。TTY では入力中を `*` でマスク） |

どの源泉にも `api-base` / `tenant` が無いときは従来どおり必須エラーです。期限切れの JWT では `module install` の reload が失敗し、再ログインを促します。

## `module install`

Action Module zip を **テナント別** modules ディレクトリへ安全に展開します。展開先は `{modulesRoot}/{tenantKey}/` です。

展開の前に zip の `module.yaml` を検査します。無い、または違反があれば、理由を出して失敗し、既存の Module はそのまま残します。起動口の型は、Service API が読み込むときに確かめます。すでに読み込まれている Module を置き換えたときは、reload では反映されず、再起動が必要です（[module-zip-layout.md §6](../specifications/actions/module-zip-layout.md#6-上書きと-reload)）。

reload する場合は、先に `auth login` するか、スコープ `modules.reload` の API キーを使います。API キーは `--api-key` / `STATEVIA_API_KEY` のほか、ホーム `secrets` からも読みます。

```bash
statevia config set api-base http://localhost:8080
statevia config set tenant default
statevia auth login --username ops

statevia module install ./my-module.zip \
  --modules-path ./modules \
  --api-base http://localhost:8080
```

API キー（CI 向け）:

```bash
statevia module install ./my-module.zip \
  --modules-path ./modules \
  --tenant default \
  --api-base http://localhost:8080 \
  --api-key "<modules.reload-scoped-key>"
```

| オプション | 説明 |
| --- | --- |
| `zip-file` | インストールする zip |
| `--tenant`, `-t` | 展開先 `{modulesRoot}/{tenantKey}/` と reload の `X-Tenant-Id`。省略時は `STATEVIA_TENANT` またはホーム `config` |
| `--modules-path`, `-m` | modules ルート（既定: フラグ / `STATEVIA_MODULES_PATH` / ホーム `config` / `./modules`） |
| `--api-base`, `-a` | 任意。指定時（またはホーム `config` / `STATEVIA_API_BASE`）は install 後に reload API を呼ぶ |
| `--api-key` | reload 用 API キー（`X-Api-Key`）。`STATEVIA_API_KEY` およびホーム `secrets` でも可 |
| `--skip-reload` | reload をスキップ |

- `--tenant` がどの源泉にも無い・不正キー（`..` 等）は非ゼロ終了。ルート直下への展開はしない。
- reload のテナントは install で解決したテナントのみ（別フラグなし）。非 2xx・接続の失敗・時間切れは、`Reload failed for tenant ...` を標準エラーに出して終了コード 1。Module の展開は済んでいるので、原因を直してから `POST /internal/modules/reload` を呼ぶか、Service API を再起動する。トークンと API キーは標準出力に出さない。
- reload の応答は最長で 1 時間待つ（変更はできない）。リモートの取得元の取得が終わるまで応答が返らないため（[operations-docker.md の「運用確認」](operations-docker.md#運用確認)）。API への接続は 30 秒で打ち切る。待っている間に中断すると、サーバーの reload も止まる。
- reload 認証の優先順位: `--api-key` / `STATEVIA_API_KEY` → ホーム `secrets` → `auth login` の資格情報。
- 本コマンドは **運用者／デプロイ向け**（modules 書き込み＝ホスト信頼境界）。テナント存在確認や容量上限は未実装。SaaS 向け強化は別途。
- Git / S3 / OCI からの取得 CLI は未対応（プロセスグローバル Source 設定とは別）。

zip レイアウトは [module-zip-layout 仕様](../specifications/actions/module-zip-layout.md) を参照。

## 次に読むもの

- Engine 単体: [engine-standalone-guide.md](engine-standalone-guide.md)
- Module 署名: [action-module-signing.md](action-module-signing.md)
