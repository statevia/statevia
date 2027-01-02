# テナント・初回管理者ブートストラップ

| 項目 | 値 |
| --- | --- |
| 種別 | Guide |
| Version | 1.6.1 |
| 更新日 | 2027-01-02 |
| 関連 | [security-runtime.md](../specifications/platform/security-runtime.md), [operations-docker.md](operations-docker.md), [actions/platform.md](../specifications/actions/platform.md) |

---

## 前提

- **テナント発行 UI はスコープ外**。本手順は運用者・DB 管理者向け。
- マイグレーション適用時に **`tenant_key = default`** のテナントがシードされる（既存 `"default"` ヘッダ互換）。
- **Development**（`ASPNETCORE_ENVIRONMENT=Development`）では Service API 起動時に既定管理者も自動作成される（`admin` / `admin123`、設定は `appsettings.Development.json` の `Statevia:Bootstrap:DevAdmin`）。本番では無効。
- 追加テナントは SQL または将来の platform ツールで作成する。

## 1. マイグレーション適用

```bash
cd dotnet/service/api
dotnet ef database update --project Statevia.Service.Api
```

## 2. テナント作成（追加テナント）

`tenant_key` は **作成後変更しない**（`docs/specifications/platform/security-runtime.md` 参照）。キーは **小文字・数字・ハイフン・ドット**（先頭末尾のハイフン/ドット不可、最大 64 文字。例: `acme-corp`, `statevia.dev`）。

### 推奨: ブートストラップ CLI

**PowerShell（リポジトリルート）:**

```powershell
# 環境変数
$env:DATABASE_URL = "postgres://statevia:statevia@localhost:5432/statevia"
.\scripts\bootstrap-tenant.ps1 -TenantKey "acme-corp" -DisplayName "Acme Corporation"

# または引数で DB を指定
.\scripts\bootstrap-tenant.ps1 -TenantKey "acme-corp" `
  -DatabaseUrl "postgres://statevia:statevia@localhost:5432/statevia"

# Service API の appsettings を使う場合
.\scripts\bootstrap-tenant.ps1 -TenantKey "acme-corp" `
  -Config "dotnet/service/api/Statevia.Service.Api/appsettings.json"
```

**dotnet のみ:**

```bash
cd dotnet/service/api
dotnet run --project Statevia.Service.Api.Bootstrap -- \
  --database-url "postgres://statevia:statevia@localhost:5432/statevia" \
  create-tenant \
  --tenant-key acme-corp \
  --display-name "Acme Corporation"
```

| オプション（グローバル・コマンドの前） | 説明 |
| --- | --- |
| `--database-url` / `--connection-string` | PostgreSQL URL または Npgsql 形式（`DATABASE_URL` より優先） |
| `--config <path>` | 追加の JSON 設定（例: `dotnet/service/api/Statevia.Service.Api/appsettings.json`） |

読み込み順（低→高）: カレントの `appsettings.json` → `--config` → 環境変数 → `--database-url`。

| オプション（create-tenant） | 説明 |
| --- | --- |
| `--tenant-key` | 外部キー（必須・immutable） |
| `--display-name` | 表示名（省略時は tenant-key） |
| `--skip-if-exists` | 同一 `tenant_key` があれば何もしない |

作成後は権限カタログ（`permission_definitions`）を自動投入する。続けて [§3](#3-初回テナント管理者principal-整合) で管理者を作成する。

create-tenant はテナント行と同じ保存で、点検用スケジュール `stuck-execution-report` を 1 行足す。テナント向けのスケジュール API には出ない。毎時の分はテナント ID から決まり、あとから上書きしない。既定テナントの初回作成も同じ行を足す。

Service API と scheduler の起動時に、Active テナントへ足りない点検行を足す。すでに行があるときは cron と次回発火を変えない。補完に失敗してもホストの起動は続ける。

### 参考: 手動 SQL

```sql
INSERT INTO tenants (tenant_id, tenant_key, display_name, lifecycle, created_at, updated_at)
VALUES (
  gen_random_uuid(),
  'acme-corp',
  'Acme Corporation',
  'Active',
  NOW(),
  NOW()
);
```

## 3. 初回テナント管理者（Principal 整合）

**Development（docker compose 既定）** では Service API 起動時に `tenant_key = default` 向けの管理者が自動作成される（`username = admin`、パスワード `admin`）。既にいる場合はスキップする。

本番・追加テナント・カスタム資格情報は以下の手動手順を使う。

1. **Principal** を Tenant スコープで作成する。
2. **User** 行を同一テナントに作成し `is_tenant_admin = true` とする。
3. **user_principals** で 1:1 紐付けする。

パスワードハッシュは Service API 内の `PasswordCredentialService`（ASP.NET Core `PasswordHasher`）と同じアルゴリズムを使う。

### 推奨: ブートストラップ CLI（手動 SQL の代替）

`tenant_key = default` のテナントは API 起動時にシードされる。追加テナントは [§2](#2-テナント作成追加テナント) のあと、同じ CLI で `--tenant-key` を指定する。

**PowerShell（リポジトリルート）:**

```powershell
$env:DATABASE_URL = "postgres://statevia:statevia@localhost:5432/statevia"
$env:STATEVIA_BOOTSTRAP_PASSWORD = "<plain-for-dev-only>"
.\scripts\bootstrap-tenant-admin.ps1 -Username "admin"
```

**dotnet のみ:**

```bash
cd dotnet/service/api
export DATABASE_URL="postgres://statevia:statevia@localhost:5432/statevia"
export STATEVIA_BOOTSTRAP_PASSWORD="<plain-for-dev-only>"
dotnet run --project Statevia.Service.Api.Bootstrap -- \
  create-admin \
  --tenant-key default \
  --username admin \
  --password "$STATEVIA_BOOTSTRAP_PASSWORD"
```

| オプション | 説明 |
| --- | --- |
| `--tenant-key` | 外部キー（既定 `default`） |
| `--username` | 管理者ユーザー名（必須。1〜64 文字。先頭・末尾は英数字。途中のみハイフン・アンダースコア・ドット） |
| `--password` | 平文（省略時は `STATEVIA_BOOTSTRAP_PASSWORD`）。8〜128 文字・空白なし（記号可） |
| `--display-name` | Principal 表示名（省略時は username） |
| `--skip-if-exists` | ログイン可能な同一ユーザー名が既にいれば何もしない |

成功時は `tenantId` / `userId` / `principalId` を標準出力する。パスワードはログに出さないこと。

### 推奨: ログイン API / UI 経由で検証

```bash
curl -s -X POST http://localhost:8080/v1/auth/login \
  -H "Content-Type: application/json" \
  -d '{"tenantKey":"default","username":"admin","password":"admin123"}'
```

UI では `/login` から同じ資格情報でサインインできる（`nodejs/studio`）。

## 4. API キー（CI / サーバー間）

- **`api_keys`** 行を作成する。平文キーは **一度だけ** 利用者に渡し、DB には **prefix + hash** のみ保存する。
- `allowed_scopes` は JSON 配列。有効権限は **グループ展開 ∩ allowed_scopes**（交差のみ）。
- 初版のキー検証ミドルウェアは後続タスク。スキーマとハッシュ方針は本リリースで固定する。

## 5. ライフサイクル変更

| 操作 | 手順 |
| --- | --- |
| 一時停止 | `UPDATE tenants SET lifecycle = 'Suspended', updated_at = NOW() WHERE tenant_key = '...'` |
| アーカイブ | `Active` または `Suspended` から `Archived` のみ許可 |
| 復帰 | `Suspended` → `Active` のみ。`Archived` からの復帰は不可 |

停止中テナントでの API 呼び出しは **403**（`TENANT_SUSPENDED` / `TENANT_ARCHIVED`）。

停止の前に受け付けた開始と再開は、一時停止の間は保留され、復帰の後に約 1 分以内を目安に動き出します。アーカイブすると、適用されずに終わり、実行は完了しないまま残ります。動いている実行は、どちらの操作でもすぐには止まりません。止めたい実行は、先にキャンセルしてください。詳細は [security-runtime.md](../specifications/platform/security-runtime.md#受け付け済みの処理非-active) を参照してください。

## 6. ロールバック

- 本フェーズのマイグレーションは **`Down` 可能**（security テーブル drop + 既存テーブル無変更）。
- 本番では Down の代わりに **手動で security テーブルを truncate/drop** する手順を runbook に残す。

## 7. テナント上限の上書き

テナント上限（ソフトリミット）は、テナントごとに変えられる数値の上限である。キーの意味と実効値の決まりは [actions/platform.md §4.3](../specifications/actions/platform.md#43-テナント上限ソフトリミット)。上書きを変えられるのはブートストラップ CLI の `limit` コマンドだけで、HTTP API と Studio からは変えられない。

`limit` は、Service API・Worker・Scheduler と同じ設定（`Statevia:ExecutionPolicy:Sandbox` と `Statevia:ExecutionPolicy:LimitCeiling`）を読んで、デプロイ既定とデプロイ天井を決める。別の設定で実行すると、一覧の値と拒否の判定が実際のプロセスとずれる。`--config` か環境変数で、同じ設定を渡す。設定が矛盾していれば、CLI も終了コード 1 で終わる。

```bash
cd dotnet/service/api
export DATABASE_URL="postgres://<user>:<password>@localhost:5432/<database>"

# 全キーの実効値を見る（上書きが無くても 8 キーを出す）
dotnet run --project Statevia.Service.Api.Bootstrap -- \
  --config Statevia.Service.Api/appsettings.json \
  limit list --tenant-key acme-corp

# 上書きを書く
dotnet run --project Statevia.Service.Api.Bootstrap -- \
  --config Statevia.Service.Api/appsettings.json \
  limit set --tenant-key acme-corp --key sandbox.memoryMiB --value 512

# 上書きを消す（デプロイ既定に戻る）
dotnet run --project Statevia.Service.Api.Bootstrap -- \
  --config Statevia.Service.Api/appsettings.json \
  limit unset --tenant-key acme-corp --key sandbox.memoryMiB
```

| 操作 | オプション | 動き |
| --- | --- | --- |
| `limit list` | `--tenant-key` | 全キーの実効値（`value`）、出どころ（`source`）、下限（`minimum`）、天井（`ceiling`）を出す |
| `limit set` | `--tenant-key`、`--key`、`--value` | 上書きを追加または更新する。変更前と変更後を標準出力に出す |
| `limit unset` | `--tenant-key`、`--key` | 上書きを消す。上書きが無くても成功する |

- `--key` は `principal.grants.projects`、`principal.grants.definitions`、`sandbox.memoryMiB`、`sandbox.cpu`、`sandbox.timeoutSeconds`、`tenant.projects`、`tenant.definitions`、`tenant.schedules` のどれか。大文字と小文字を区別する。
- `--value` の小数点は `.` だけを受け付ける。小数を書けるのは `sandbox.cpu` だけで、小数第 2 位までである。
- 同じオプションを 2 回書くと拒否する。
- 停止中・アーカイブ済みのテナントにも書ける。

出力の例:

```text
Tenant limits: tenantKey=acme-corp tenantId=<uuid>
  key=principal.grants.projects value=32 source=deployment-default minimum=1 ceiling=32
  key=principal.grants.definitions value=128 source=deployment-default minimum=1 ceiling=128
  key=sandbox.memoryMiB value=512 source=override minimum=64 ceiling=1024
  key=sandbox.cpu value=(runtime default) source=runtime-default minimum=0.25 ceiling=8
  key=sandbox.timeoutSeconds value=60 source=deployment-default minimum=10 ceiling=3600
  key=tenant.projects value=200 source=deployment-default minimum=1 ceiling=1000
  key=tenant.definitions value=2000 source=deployment-default minimum=1 ceiling=10000
  key=tenant.schedules value=500 source=deployment-default minimum=1 ceiling=2000

Set tenant limit: tenantKey=acme-corp key=sandbox.memoryMiB before=(none) after=512
Unset tenant limit: tenantKey=acme-corp key=sandbox.memoryMiB before=512 after=(none)
```

`source` は `override`（テナントの上書き）、`deployment-default`（デプロイ既定）、`runtime-default`（上書きもデプロイ既定も無く、制限を渡さない。メモリと CPU だけ）のどれかである。

次のときは上書きを変えず、標準エラーに `Error:` で始まる 1 文を出して、終了コード 1 で終わる。接続文字列は出さない。

| 条件 | 文の例 |
| --- | --- |
| テナントが無い | `Tenant 'acme-corp' not found.` |
| キーがカタログに無い | `Unknown limit key: ...`（使えるキーの一覧が続く） |
| 値が数値として読めない | `Value must be a number: ...` |
| 整数のキーに小数、または小数第 3 位以下 | `Value for sandbox.memoryMiB must be an integer.` |
| 下限〜コード絶対天井の外 | `Value for sandbox.memoryMiB must be between 64 and 8192.` |
| デプロイ天井を超える | `Value for sandbox.memoryMiB must not exceed the deployment ceiling 1024.` |
| 同じテナント・同じキーへの `set` が同時に走った | `... was changed at the same time. Run the command again.` |

反映と注意:

- Service API・Worker・Scheduler は 30 秒ごとに上書きを読み直す。書いてから 30 秒あまり待てば、再起動なしで新しい値になる。
- 開始済みの Container には当て直さない。動いている実行は、開始時のメモリ・CPU・タイムアウトのまま終わる。
- 許可件数を下げても、保存済みの許可は消えない。次の置換が新しい件数を超えていれば拒否される。
- 作成件数の 3 キーは、テナント内の Project・定義・定期実行の件数の上限である。上書きが無いときは 200、2000、500 で、1000、10000、2000 まで上げられる（デプロイ天井がそれより小さければ、そこまで）。件数が上限に達すると、API と Studio と CLI からの作成（定義は復元も）が 422 `TENANT_LIMIT_EXCEEDED` で拒否される。
- 作成件数を下げても、既にあるものは消えない。件数が上限を下回るまで、新しく作れないだけである。
- 既定より多く持たせるテナントには、先に `limit set` で上げる。いまの件数は `limit list` には出ないので、拒否の応答の `limitKey` と `limit` で、どのキーに達したかを見る。
- 作成件数による拒否は、Service API の Warning のログ（イベント ID `10102`）に残る。`TenantId`、`ActorPrincipalId`、`LimitKey`、`Limit` が出るので、どのテナントで、誰の操作が拒否されたかを追える。Project は削除できないので、`tenant.projects` に達したテナントは、上書きを上げるまで Project を作れない。
- Service API を起動した直後は、上書きを読み終えるまで既定で比べる。既定より上げてあるテナントの作成が、そのあいだだけ既定の件数で拒否されることがある（通常は 1 秒未満、読み込みに失敗したときは 30 秒あまり）。応答の `limit` が既定の値なら、時間を置いてやり直す。
- この操作は監査記録（`audit_records`）に残らない。変更前と変更後は標準出力にだけ出るので、記録が要るなら出力を控える。
