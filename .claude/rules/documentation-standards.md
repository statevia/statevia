---
paths:
  - "dotnet/**/*.cs"
  - "nodejs/studio/**/*.ts"
  - "nodejs/studio/**/*.tsx"
---

# コメント・ドキュメント規約

実装とあわせて、**読み手が意図・契約・制約をコード外からも追える**ことを今後の標準とする。本文は日本語で記述する。

## API ドキュメントの必須範囲

- **必須**: プロダクトコードの C# の `public` / `internal` な型・メンバーと、TypeScript の `export` 宣言、および export した class / interface / type の公開メンバー。
- **識別子が明白でも日本語で書く。** 付いているものと無いものを混在させない（例: `ExecutionId` には「実行 ID。」と書く）。有無を都度判断しない。
- **任意**: `private`（TS では export しないもの）は、意図が自明でないときだけ書く。
- **対象外**: EF Core のマイグレーション（`Migrations/.editorconfig` の `generated_code = true`）、ソース生成物（`*.g.cs` など。手書きの `[LoggerMessage]` の partial 宣言は対象）、テストプロジェクト（`*.Tests`、`nodejs/studio/tests/`）、`dotnet/tools/`、`dotnet/modules/local/`、`dotnet/core/engine/samples/`、`dotnet/tests/Fixtures/`。テストの日本語 `/// <summary>` とケース名は下の「何を書くか」に従う。
- **新しいプロジェクト・ディレクトリ**: C# のプロダクトプロジェクトは、欠落を埋めてから csproj で検出を有効にする。TS は新しいディレクトリも最初から検出の対象になる。どちらも、書いたときに付ける（新しい欠落を増やさない）。

## いつ書くか

- **新規・改修した公開 API**（`public` / `internal` / `export`）には、変更と同じ PR でドキュメントを付ける。
- **自明でない振る舞い**（セキュリティ境界、サイズ上限、パス解決、上書き、例外、外部連携）には必ず説明を残す。
- **ユーザー依頼で仕様・制限・運用が変わった**ときは、関連する `docs/` や `.spec/` も整合する範囲で更新する（依頼外の無関係ドキュメント拡大はしない）。ただし **`docs/` から `.spec/` へリンクしない**（`.claude/rules/docs-no-spec-links.md`）。

## 何を書くか

| 対象 | 最低限 |
|------|--------|
| クラス / モジュール | 目的、呼び出し元・利用コンテキスト、主要な振る舞い・制約（`<remarks>` / JSDoc の詳細ブロック可） |
| メソッド / 関数 | 説明に加え、引数ごとの `<param>` / `@param`（`CancellationToken` も含む）、非 void の `<returns>` / `@returns`、契約として投げる例外・副作用 |
| プロパティ / フィールド / enum 値 | 日本語の `<summary>` / 説明文。明白でも省かない |
| インターフェース実装 / override | 本文を重ねず `<inheritdoc />`（TS は基底の JSDoc を継承できるならそれに従う） |
| 定数（制限値など） | 値の意味と採用理由（推測でない根拠） |
| private ヘルパー | コードだけでは分からない判定・正規化・防御的チェック |
| テスト | 日本語 `/// <summary>` またはケース名で検証シナリオを明示 |

## 書かないもの

- コードをそのまま言い換える**行コメント**（`// ファイルを開く` など）。API ドキュメントはこの禁止の対象外で、明白でも書く。
- 空の `<summary></summary>` や説明の無い `/** */`、識別子を英語で繰り返すだけの説明（`ExecutionId` → 「Execution ID」）。
- 実装と矛盾する・根拠のない remarks。
- 機密情報（トークン、接続文字列、個人情報）。

## 欠落の検出

欠落は既存のビルドと lint で止める。**ドキュメント専用の CI ジョブ、コメント検査のためだけのビルド、Sonar の未ドキュメント API 規則は足さない。** 空タグや英語の繰り返しは機械では見ないので、レビューで拒否する。

| 対象 | 手段 | 現状（2026-11-10） |
|------|------|------|
| C# `public` | `GenerateDocumentationFile` と CS1591。6 sln の Warning 0 に乗せる | CS1591 を抑制しているプロダクトプロジェクトは無い。プロダクト csproj はすべて `GenerateDocumentationFile=true` |
| C# `public` / `internal` | StyleCop.Analyzers のドキュメント欠落・空文の規則だけを warning にする（`dotnet/build/Documentation.targets`）。英語の定型文を求める規則と、それ以外の StyleCop 規則は有効にしない。埋め終えたプロジェクトの csproj に `StateviaDocumentationRulesEnabled=true` と `GenerateDocumentationFile=true` を書くと有効になる | C# のプロダクトプロジェクトはすべて有効。新しく足すプロダクトプロジェクトも、csproj に 2 つの設定を書いてから欠落を埋める |
| TS `export` と公開メンバー | ESLint の `jsdoc/require-jsdoc`（`npm run lint`、GitHub CI の UI lint ジョブ） | export 宣言・説明文・export した型の公開メンバーを、プロダクトコード全体（`app/`・`features/`・`shared/`・`middleware.ts`）で検出する（`nodejs/studio/eslint.config.js` の `memberJsdocEnforcedFiles`） |

新しい C# のプロダクトプロジェクトで検出を有効にするのは、欠落を埋めてからにする。先にすると Warning 0 が崩れる。TS は新しいディレクトリも最初から検出の対象になるので、書いたときに付ける。

## 検索の索引（Melore）

Melore MCP（`CLAUDE.md` の「Melore MCP」）は、`dotnet/**/*.cs` の XML ドキュメントのうち **`<summary>` と `<remarks>` の本文だけ**を全文検索の索引に入れる。エージェントはこの索引で仕様・実装・テストの所在を探すので、次のように書く。

- 探されたい事柄（何をするか、守る契約、セキュリティ境界、上限、失敗時の振る舞い）は `<summary>` か `<remarks>` に書く。`<param>` / `<returns>` / `<exception>` は索引に入らないので、そこにしか無い契約は検索で見つからない。
- 用語集の正とする語で書く（`CLAUDE.md` の「用語と命名」）。旧語の識別子（`WorkflowStarted` など）を説明するときは、正とする語も並べる。
- `<inheritdoc />` だけのメンバーは索引に説明が入らない。検索はインターフェース側に当たるので、契約はインターフェースの `<summary>` / `<remarks>` に書く。実装にしか無い事情（キャッシュ、ロック、外部 I/O など）は、実装側に `<remarks>` を足す。
- テストの `/// <summary>` も索引に入る。検証するシナリオを日本語で書く。

## 言語別の形式

- **C#**: XML ドキュメント（`///`）。クラスは `<summary>` + 必要なら `<remarks>`（箇条書き・段落）。例外は `<exception>`。
- **TypeScript / React**: JSDoc（`/** */`）。`export` には説明文、`@param` / `@returns`、必要なら `@remarks`。
- **Markdown 仕様**: `.claude/skills/markdown-spec-authoring/SKILL.md` に従う。編集後は `markdownlint-cli2` で確認。

## 例（C# クラス）

```csharp
/// <summary>Action Module 配布 zip を modules ルート配下へ安全に展開する。</summary>
/// <remarks>
/// <para>CLI の module install から利用。展開先は Core-API の filesystem scan 対象。</para>
/// <para>セキュリティ: パストラバーサル拒否、展開後 32 MiB/entry・64 MiB/archive 上限。</para>
/// </remarks>
```

## 補足

- C# / TypeScript の細目は`CLAUDE.md` の C# / TypeScript 規約。
- 人向け正本の要約は `docs/development-guidelines.md` §4.3。
