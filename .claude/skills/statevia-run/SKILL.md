---
name: statevia-run
description: statevia をローカルの Docker Compose で起動・再ビルドし、Studio（画面）と Service API で変更を確かめる。アプリの起動、画面確認、API の実機確認、変更が動くかの確認を頼まれたときに使う。
---

# statevia のローカル起動と動作確認

## 前提

- Docker が起動していること。止まっていたら、ユーザーに Docker Desktop の起動を頼んで止まる。
- リポジトリルートに `.env` があること。無ければ `cp .env.example .env`（`.env` はコミットしない）。
- 画面確認に `npx next dev` は使わない。`ui-studio` はソースをマウントせずイメージで動くので、コードの変更は再ビルドしないと出ない。

## 1. 起動・再ビルド

ランタイム分離（scheduler / worker）とログ基盤を含む 4 ファイル重ねで起動する。`docker-compose.yml` 単体で起動すると、Worker 分離やログ基盤の構成が外れる。

```bash
docker compose -f docker-compose.yml -f compose/split-runtime.yml -f compose/logging.yml -f compose/logging-split.yml up -d --build
```

- `.env` に `COMPOSE_FILE` を書いてあれば `docker compose up -d --build` だけでよい（区切りは Windows で `;`、macOS / Linux で `:`。例は `.env.example`）。
- 一部だけ作り直すときも、同じ `-f` の並びにサービス名を足す（例: 画面だけなら末尾に `ui-studio`、API だけなら `service-api`）。`-f` を変えると、分離の設定が外れたコンテナに置き換わる。
- 長いビルドはバックグラウンドで走らせ、終わってから次へ進む。

## 2. 初回だけ: マイグレーション

新しい DB、またはマイグレーションを足したブランチでは、ホストから適用する。`.env` の認証情報を使い、ホスト名だけ `localhost` にする。

```powershell
$env:DATABASE_URL = "postgres://<POSTGRES_USER>:<POSTGRES_PASSWORD>@localhost:5432/<POSTGRES_DB>"
cd dotnet/service/api
dotnet ef database update --project Statevia.Service.Api
```

適用後に `docker compose ... restart service-api`（同じ `-f` の並び）で API を起動し直す。

## 3. 応答を待つ

| 対象 | URL | 応答の目安 |
| --- | --- | --- |
| Studio | `http://localhost:3000` | ログイン画面が出る |
| Service API | `http://localhost:8080` | 認証なしの `GET /v1/projects` が 401 を返せば起動済み |
| Grafana（ログ） | `http://localhost:3001` | Loki は `3100` |

`docker compose ... ps` で `Exited` や再起動を繰り返すサービスがあれば、`docker compose ... logs <サービス名> --tail 100` で原因を読む。

## 4. API で確かめる

開発用の初回テナントでログインしてよい。資格情報は `dotnet/service/api/Statevia.Service.Api/appsettings.Development.json` の `Statevia:Bootstrap:DevAdmin`（`TenantKey` / `Username` / `Password`）。

- 値はスクリプトでファイルから読み、返信・ログ・コマンドの表示に書き出さない。
- 流れ: `POST /v1/auth/login`（本文に `tenantKey` / `username` / `password`）→ 応答の `accessToken` を `Authorization: Bearer` に、テナント ID を `X-Tenant-Id` に付ける。
- 定義の作成（`POST /v1/definitions`）は `projectId` が必須。`GET /v1/projects` の slug `default` を使う。作成と実行開始には `X-Idempotency-Key` を付ける。

## 5. 画面で確かめる

アプリ内のブラウザで `http://localhost:3000` を開き、変更した画面の操作を通す。ログインは上と同じ資格情報で、入力はユーザーに頼むか、値を表示せずにフォームへ入れる。

## 完了の報告

- 何を起動し、どの操作・どのエンドポイントで何を確かめたかを書く。
- ビルド失敗、Docker 未起動、認証不足で確認できなかったときは、止まった理由を書き、完了扱いにしない。

## 関連

- 改修後の確認の決まり: `.claude/rules/api-runtime-verification.md`、`.claude/rules/ui-runtime-verification.md`、`.claude/rules/cli-runtime-verification.md`
- Compose 一式と運用: `docs/guides/operations-docker.md`、`docs/guides/getting-started.md`
