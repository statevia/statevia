---
name: ef-migration
description: EF Core のマイグレーションを足してスキーマを変える（テーブル・列・索引・制約の追加や変更、データのバックフィル）。CoreDbContext のモデルや Persistence の行の型を変える作業で使う。
---

# EF Core マイグレーションの追加

## 前提

- DbContext は `CoreDbContext`、マイグレーションは `dotnet/infrastructure/Statevia.Infrastructure.Persistence/Migrations/` に置く。起動プロジェクトは `Statevia.Service.Api`。
- 履歴テーブルは `__ef_migrations_history`（`DesignTimeDbContextFactory`）。
- `dotnet ef` はツールとして入っていること（`dotnet ef --version`）。
- 設計時の DbContext は環境変数 `DATABASE_URL` を読む。無いと例外になる。

## 1. モデルを変える

- エンティティ（`*Row`）と `CoreDbContext` の構成を変える。列名・テーブル名は snake_case、長さのある文字列は `HasMaxLength` で上限を付ける。
- 実行系とテナント境界のあるテーブルは `tenant_id` を持たせ、テナントのクエリフィルタの対象にする。既存のテーブルの扱いに合わせる。
- 既存の列・テーブル・永続の文字列を、用語集に合わせるためだけに改名しない（`CLAUDE.md` の「用語と命名」）。

## 2. マイグレーションを生成する

名前は PascalCase の動詞句（`Add<対象>`、`Backfill<対象>`、`Rename<旧>To<新>` など）。リポジトリルートで:

```powershell
$env:DATABASE_URL = "postgres://<POSTGRES_USER>:<POSTGRES_PASSWORD>@localhost:5432/<POSTGRES_DB>"
cd dotnet/service/api
dotnet ef migrations add <Name> --project ../../infrastructure/Statevia.Infrastructure.Persistence --startup-project Statevia.Service.Api
```

生成されるのは `<timestamp>_<Name>.cs`、`<timestamp>_<Name>.Designer.cs`、`CoreDbContextModelSnapshot.cs` の更新の 3 つ。

## 3. 生成物を読む

- `Up` と `Down` が対になっているか。`Down` で元に戻せないデータ変換は、その旨をマイグレーションのクラスに書く。
- 列の削除・型の縮小・NOT NULL 化は既存データを壊しうる。バックフィルを先に入れるか、段階を分ける。
- バックフィルの SQL は `migrationBuilder.Sql` に書き、再実行しても結果が変わらない形にする。値を文字列連結で埋め込まない。
- 大きなテーブルへの索引追加は、ロックの時間を考えて別のマイグレーションに分けることを検討する。
- `Migrations/` は `generated_code = true` で Analyzer の対象外。XML ドキュメントの必須範囲にも入らない。

## 4. 確かめる

```powershell
cd dotnet/service/api
dotnet ef migrations has-pending-model-changes --project ../../infrastructure/Statevia.Infrastructure.Persistence --startup-project Statevia.Service.Api
dotnet ef database update --project Statevia.Service.Api
```

- 1 つ目は、モデルとスナップショットがずれていないこと（変更が残っていれば失敗する）。
- 2 つ目で、ローカルの DB に適用できること。戻しも確かめるなら `dotnet ef database update <一つ前のマイグレーション名> --project Statevia.Service.Api` を流してから、もう一度最新へ上げる。
- `cd dotnet/service/api && dotnet test statevia-api.sln` を通す。

## 5. 文書を合わせる

同じ PR で `docs/reference/database-schema.md` を更新する。

- 冒頭の表の `Version` と `更新日` を上げ、`**Version x.y（日付）**:` の行に変更点とマイグレーション名を書く。
- 該当テーブルの節と ER 図、末尾のマイグレーション一覧の表に 1 行足す。
- API の契約や運用が変わるときは `docs/specifications/data-integration.md` などの関連文書も合わせる。

## やらないこと

- 適用済みのマイグレーションの編集や削除。直すときは新しいマイグレーションを足す。
- `CoreDbContextModelSnapshot.cs` の手での編集。
- 本番相当の DB への適用（ユーザーが明示したときだけ）。
