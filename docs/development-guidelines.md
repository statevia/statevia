# 開発ガイドライン

| 項目 | 値 |
| --- | --- |
| 種別 | Guide |
| Version | 1.0 |
| 更新日 | 2026-11-15 |
| 関連 | [DOCUMENTATION-STANDARD.md](DOCUMENTATION-STANDARD.md), [README.md](README.md) |

本ドキュメントは、リポジトリでコードを書く際の**共通ルールの正本**です。  
アーキテクチャ・契約・利用者向けドキュメントの入口は **[`docs/README.md`](README.md)**。起動・テスト・主要 env は **[`AGENTS.md`](../AGENTS.md)** を参照してください。

Markdown 執筆ルールは [`DOCUMENTATION-STANDARD.md`](DOCUMENTATION-STANDARD.md)。エージェント向けの設定（`CLAUDE.md`、`.claude/`）は本書と同内容を参照しますが、**Git 上の正本は `docs/` 配下**です。

---

## 1. 正本と参照先

| 種類 | 場所 |
|------|------|
| ドキュメント索引・知識体系 | [`docs/README.md`](README.md) |
| コーディング共通ルール（C# / TS / コメント） | 本書 **§4** |
| Markdown 執筆 | [`DOCUMENTATION-STANDARD.md`](DOCUMENTATION-STANDARD.md) |
| エージェント向け起動・テスト・env 索引 | [`AGENTS.md`](../AGENTS.md) |
| HTTP 契約・エラー形式 | [`specifications/api-http.md`](specifications/api-http.md), [`specifications/data-integration.md`](specifications/data-integration.md) |
| 作業用仕様・計画（任意） | `.spec/`（`templates/` / `steering/` / `specs/`。旧メモは `.spec/archive/workspace-docs/`） |
| Markdown lint | ルート [`.markdownlint.json`](../.markdownlint.json)（`markdownlint-cli2` で検証） |

---

## 2. 変更の基本方針

- **依頼された範囲に集中する。** 無関係なリファクタ・ファイルの掃除・ドキュメントの拡大は行わない。
- **周辺コードのスタイルに合わせる。** 命名、型の置き方、コメント量、import／using の並びを既存に揃える。
- **契約を壊さない。** API のステータスコード・エラー JSON 形・ヘッダ（`X-Tenant-Id`, `X-Idempotency-Key`）は `docs/` の契約に従う。
- **機微データの露出に注意する。** 一覧／GET で Start 時の `input` や state `output` を広げる変更は、機微 IO 方針（`AGENTS.md`）と整合させる。

---

## 3. コンポーネント別

### 3.1 Service API（`dotnet/service/api/`）と Application（`dotnet/core/application/`）

- **Controller**: ルーティング・バインディング・ヘッダ・HTTP ステータスのみ。ビジネスロジックは Application へ。
- **ユースケース（`dotnet/core/application/`）**: `IExecutionService` は薄い Facade でドメインサービスへ委譲する。コミット境界は `ICoreTransactionExecutor` / `IExecutionMutationPersistence`。Facade は Repository / Engine を直接持たない。`IDbContextFactory` をユースケースから直接使わない。境界の正本は [`architecture/domain-model-boundaries.md`](architecture/domain-model-boundaries.md)。
- **Repository**: 永続化のみ。書き込み API の第一引数は常に `ICoreUnitOfWork`。`SaveChanges` / `BeginTransaction` / `IDbContextFactory` を Repository 内に持たない。
- **UoW**: `IDbContextFactory<CoreDbContext>` は `CoreUnitOfWork` 実装内に閉じる。
- **例外**: `ApiExceptionFilter` と契約に沿ったエラー JSON（404 / 422 / 500）。
- **OpenAPI / Scalar**: Development では `http://localhost:8080/scalar/v1`（起動 URL に依存）。JSON は `/swagger/v1/swagger.json`。コミット用 export はリポジトリルートから `.\scripts\export-core-api-openapi.ps1` → `dotnet/service/api/openapi/core-api-v1.openapi.json`。本番は既定オフ、`STATEVIA_ENABLE_API_DOCS=true` で有効化可。手書き契約は `docs/specifications/api-http.md`（運用叙述は Markdown に残す）。

### 3.2 Engine（`dotnet/core/engine/`）

- ワークフロー実行・FSM・グラフの責務に留める。HTTP や DB に直接触れない。
- 公開 API の変更は、Service API や契約ドキュメントへの影響を確認する。

### 3.3 UI（`nodejs/studio/`）

- Service API へは Next.js の route handler 経由でプロキシ（CORS 回避）。環境変数は `AGENTS.md` の表を参照。
- 内部構成は feature-first（薄い `app/` + `features/` + `shared/`）。正本: [`architecture/ui-studio-structure.md`](architecture/ui-studio-structure.md)。
  - `app/**/page.tsx` は薄い wrapper。表示・ロジックは `features/<name>/`。
  - 依存は `app` → `features` → `shared`。`shared` → `features` は禁止（i18n 辞書合成のみ例外）。
  - feature 間の内部 import は禁止。長期の互換 re-export は残さない。
  - Tailwind CSS 4 はクラスをソースから自動検出する。色は `app/globals.css` の CSS 変数と `@theme` が正本。
  - 色は `app/globals.css` の CSS 変数を正本とし、Tailwind では `md-*` / `brand-*` / `editor-*` を使う。`text-[var(--md-sys-color-on-surface)]` のような任意値は新規に書かない。
  - 画面は `shared/ui` の部品で組む。ボタンは `Button`、入力は `TextField` / `SelectField` / `TextAreaField`（または `inputClassName`）、お知らせは `Notice`、確認は `ConfirmDialog`、一覧は `DataList`。部品の一覧と使い分けの正本は [ui-studio-structure.md](architecture/ui-studio-structure.md) §8。
  - ボタンの色は役割で選ぶ。緑（`lead`）は主導線で 1 画面に 1 つまで、紺（`standard`）は通常の操作、枠線（`outline`）は補助、赤枠（`danger`）は削除・キャンセルなど取り消しにくい操作。赤の塗り（`dangerSolid`）は確認ダイアログの確定だけに使う。
  - Tailwind の既定パレットの色（`bg-gray-100`・`text-red-600` など）を `features` / `shared` に直書きしない。ESLint の `no-restricted-syntax` が error にする。トークン（`md-*` / `brand-*`）か部品を使う。
- 静的解析: `npm run lint`（ESLint 9 strict）。型チェック: `npm run typecheck`（`tsc --noEmit`）。テスト: `npm run test:run`（Vitest）。Sonar は **§5.2**。

---

## 4. コーディングと静的チェック

- **C#** → **§4.1**。**TypeScript / React** → **§4.2**。**コメント・ドキュメント** → **§4.3**。**リンター・ビルド** → **§4.4**。

### 4.1 .NET（C#）

- **命名**: 意図が伝わる名前。省略しすぎない。書式は `dotnet/.editorconfig` の命名規則（IDE1006、重大度 warning）で検出する。型・メンバー・`const`・`static readonly` フィールドは PascalCase、private フィールドは `_camelCase`、引数とローカル変数は camelCase（`s_` 接頭辞は使わない）。
- **コンストラクタ**: プライマリコンストラクタを優先する。
- **分岐**: パターンマッチング・`switch` を優先し、`as` の多用を避ける。
- **反復**: LINQ を主構文とし、`foreach` / `for` は可読性・性能上の理由が明確な場合に限る。
- **XML ドキュメント**: `public` / `internal` の型・メンバーに、識別子が明白でも日本語の `/// <summary>` 等を付ける。インターフェース実装と override は `<inheritdoc />`。`private` は意図が自明でない箇所のみ。範囲と検出の手段は **§4.3**。
- **テスト**: メソッドごとに日本語の `/// <summary>` と **`// Arrange` / `// Act` / `// Assert`** 区切り。1 テスト 1 シナリオ（AAA）。
- **セキュリティ**: 外部入力の検証、認可・テナント境界、機密情報の非出力（ログ・エラー応答含む）。
- **共通のビルド設定**: `TargetFramework` / `Nullable` / `ImplicitUsings` と `Guid.NewGuid` の禁止（`dotnet/build/BannedGuidNewGuid.props`）は、`dotnet/Directory.Build.props` で全プロジェクトに効かせる。csproj には書かない。禁止から外すプロジェクト（Engine など）は、csproj で `StateviaAllowGuidNewGuid` を `true` にする。C# のイメージのビルドはコンポーネント別の `Directory.Build.props` をコピーしないため、イメージのビルドにも効かせる例外はそこに書かない。
- **パッケージ版**: `dotnet/Directory.Packages.props`（Central Package Management）に `PackageVersion` で置く。csproj と props / targets の `PackageReference` には `Version` を書かない（書くと NU1008 になる）。同じパッケージの版は 1 つにし、EF Core（`Microsoft.EntityFrameworkCore.*`）は製品とテストで同じ版にする。
- **構造化ログ**: `ILogger.Log*`（`LogWarning` / `LogError` 等）を直接呼ばない。`[LoggerMessage]` のソース生成 partial（例: `*LogMessages.cs`）経由で出す。キー命名と EventId の桁は [`reference/logging-property-keys.md`](reference/logging-property-keys.md)。
- **Options 検証（Service API）**: `AddOptions<T>().Bind()` した設定は、次の分類で扱う。キー別の許容範囲・不正時挙動は [`reference/environment-variables.md`](reference/environment-variables.md) を参照する。
  - **A（起動失敗）**: 範囲外・矛盾など既定では安全に動けない値 → `.Validate()` + `ValidateOnStart()`。メッセージはキー名と制約のみ（値は出さない）。
  - **B（警告＋既定値）**: 未設定・空で既定値により安全に動ける → Warning ログのうえ既定値で続行。サイレント補正は禁止。
  - **C（機能無効）**: 機能有効化はあるが必須キー欠落 → 起動は継続し、実行時に明示エラーコードで fail-safe。
  - 新規 Options 追加時は上記いずれかを明示し、分類 A なら起動時検証を必須とする。

### 4.2 TypeScript / React（UI）

- **命名**: 意図が伝わる名前。`export` と、export した型の公開メンバーには日本語の JSDoc を付ける（**§4.3**）。書式は ESLint の `@typescript-eslint/naming-convention` で検出する（変数・関数は camelCase か PascalCase、型は PascalCase。オブジェクト・型のプロパティは API 契約に合わせるため対象外）。
- **型**: ナローイングで表現し、`as` の多用を避ける。
- **分岐**: `switch` / `Record` を優先する。
- **データ変換**: `map` / `filter` / `reduce` 等の宣言的配列操作を主構文とする。
- **i18n**: UI 文言は辞書経由とし、`*.tsx` へハードコードしない。
- **画面の境界**: 取得・検証・送信は `features/*/hooks/` のフックがデータとコマンドで返す。`ReactNode` は返さない。loading / empty / error の出し分けは UI に残す。短い部品を行数だけで割らない。詳細は [ui-studio-structure.md](architecture/ui-studio-structure.md) §4。
- **テスト**: Vitest で AAA。ケース名は日本語で検証シナリオが分かるようにする。
- **品質チェック**: **§4.4** の UI 行に従う。

### 4.3 コメント・ドキュメント（言語横断）

**実装と同時にドキュメントを充実させる**。Markdown 固有の書き方は [`DOCUMENTATION-STANDARD.md`](DOCUMENTATION-STANDARD.md)。

- **公開 API**（C# の `public` / `internal`、TS の `export` と export した型の公開メンバー）には、**識別子が明白でも**日本語のドキュメントを付ける。付いているものと無いものを混在させない。目的・引数・戻り値・例外（またはエラー条件）を記載する。インターフェース実装と override は本文を重ねず `<inheritdoc />` にする。
  - **対象外**: EF Core のマイグレーション（`Migrations/.editorconfig` の `generated_code = true` で検出の外に置く）、ソース生成物（手書きの `[LoggerMessage]` の partial 宣言は対象）、テストプロジェクトと `nodejs/studio/tests/`、`dotnet/tools/`、`dotnet/modules/local/`、`dotnet/core/engine/samples/`、`dotnet/tests/Fixtures/`。
  - **新しいプロジェクト・ディレクトリ**: C# のプロダクトプロジェクトは、欠落を埋めてから csproj で検出を有効にする（先に有効にすると Warning 0 が崩れる）。TS は新しいディレクトリも最初から検出の対象になる。
  - **検出**: 既存のビルドと lint で止める。C# の `public` は CS1591（`GenerateDocumentationFile`）、`internal` は StyleCop.Analyzers のドキュメント欠落規則だけ、TS は ESLint の `jsdoc/require-jsdoc`。ドキュメント専用の CI ジョブと、Sonar の未ドキュメント API 規則は足さない。StyleCop は `dotnet/build/Documentation.targets` が、csproj に `StateviaDocumentationRulesEnabled=true`（と `GenerateDocumentationFile=true`）を書いたプロダクトプロジェクトにだけ載せる。有効にするのは `dotnet/build/StyleCop.Documentation.globalconfig` に挙げた欠落・空文の規則だけ。2026-11-10 時点で、C# のプロダクトプロジェクトはすべて有効で、CS1591 を抑制している箇所は無い（マイグレーションは上の対象外の仕組みによる）。ESLint は export 宣言・説明文・export した型の公開メンバーを、プロダクトコード全体（`app/`・`features/`・`shared/`・`middleware.ts`。`tests/` は除く）で見る（`eslint.config.js` の `memberJsdocEnforcedFiles`）。
- **クラス / モジュール単位**では、利用コンテキスト・セキュリティ・制限値・上書きなど、コードだけでは分かりにくい契約を `<remarks>` / JSDoc で補足する。
- **定数（上限値など）**には、値の意味と採用理由を書く（推測や誤った技術的根拠は避ける）。
- **テスト**には日本語で「何を検証するか」を `/// <summary>` またはケース名で残す。
- **書かない**: 処理を言い換える行コメント（API ドキュメントはこの対象外で、明白でも書く）、空のタグや説明の無い JSDoc、識別子を英語で繰り返すだけの説明、実装と矛盾する説明、機密情報。空タグや英語の繰り返しは機械では見ないので、レビューで拒否する。
- **仕様・運用に影響する変更**では、関連する `docs/` を依頼範囲内で整合させる。

### 4.4 リンター・ビルド警告・静的チェック

- **C#**: `dotnet build` / `dotnet test` で出る **コンパイラエラー・Analyzer 警告**は、自分の変更に起因するものは **解消してから** PR に出す。触れていないファイルの既存警告をまとめて直すのは必須ではないが、**新規コードで警告を増やさない**こと。
- **.NET ソリューションの警告 0**: 次の 6 sln は通常の `dotnet build` で **Warning 0** を維持する。新規のソリューション全体 `NoWarn` や `TreatWarningsAsErrors` は導入しない。意図的な抑制（テストの CA1707 / CA1515、API/ActionHost の CA2007、CLI の CA1303 等）は既存の `.editorconfig` を維持する。Sonar の指摘を IDE で Warning として出す `SonarAnalyzer.CSharp` は、ルート `Directory.Build.targets` がコマンドラインビルドから外す。Scanner 実行中は Scanner が Analyzer を差し替える。
  - `dotnet/core/engine/statevia-engine.sln`
  - `dotnet/infrastructure/statevia-infrastructure.sln`
  - `dotnet/modules/reference/statevia-reference.sln`
  - `dotnet/service/cli/statevia-cli.sln`
  - `dotnet/service/action-host/statevia-action-host.sln`
  - `dotnet/service/api/statevia-api.sln`（`dotnet/service/api/Directory.Build.props` の `AnalysisMode=AllEnabledByDefault` を含む）
- **IDE 用包括ソリューション**: `dotnet/statevia.sln` は IDE（VS Code など）の IntelliSense 用。CI・Warning 0・Sonar の正本ではない。VS Code では各自の `.vscode/settings.json`（git 対象外）の `dotnet.defaultSolution` にこのファイルを指定する。品質ゲートと `dotnet test` は上記 6 sln を使う。
- **Service API テスト向け抑制**: `dotnet/.editorconfig` に加え、`dotnet/service/api/Statevia.Service.Api.Tests/.editorconfig` で xUnit 向け CA（例: CA1812）を抑制している。テストの命名・`ConfigureAwait` 方針は Engine.Tests と同趣旨。
- **Markdown**: リポジトリ直下の **`.markdownlint.json`** に従う。編集した Markdown には例として次で確認できる。

  ```bash
  npx markdownlint-cli2 "path/to/edited.md"
  ```

- **UI（TypeScript）**: **`npm run lint`**（エラーも警告も失敗。`--max-warnings 0`）、**`npm run typecheck`**、**`npm run test:run`** を PR 前の必須チェックとする。設定は `nodejs/studio/eslint.config.js`（`typescript-eslint` strict、`react-hooks`、`jsx-a11y`、`jsdoc`、`sonarjs`）。
  - **sonarjs**: SonarQube Cloud（`statevia_statevia_ui`）相当の指摘を編集時と `npm run lint` で検出するため、`eslint-plugin-sonarjs` の `recommended` を `app/**`・`features/**`・`shared/**`・`middleware.ts` に適用する（`sonar.sources` と同じ範囲。`tests/` は対象外）。次のルールは off にしている。
    - `sonarjs/different-types-comparison`: サーバー描画向けの実行時ガード（`globalThis.sessionStorage === undefined` など）を誤検知するため。
    - `sonarjs/function-return-type`: 意図的に複数の型を返す関数まで指摘するため。
    - `sonarjs/no-hardcoded-passwords`（`**/i18n/**` のみ）: i18n 辞書の「パスワード」ラベルを誤検知するため。SonarCloud 側でも `typescript:S2068` を同範囲で除外済み。
  - **jsx-a11y/prefer-tag-over-role**: Sonar の S6819（`role="dialog"` ではなく `<dialog>` を使う等）に相当。jsx-a11y の推奨設定に含まれないため個別に error にしている。
- **SonarQube（Service API）**: プロジェクトキー **`statevia_statevia_api`**。Quality Gate は SonarQube Cloud の組み込み **Sonar way**（新規コードのみ。信頼性・セキュリティ・保守性は A、Security Hotspot はすべてレビュー、カバレッジ 80% 以上、重複行 3% 以下）。手順は **§5.1**。テストプロジェクトはスキャン対象外（`excludeTestProjects` / `SonarQubeExclude`）。SonarQube for IDE も同じ範囲に揃える（[scripts/sonar/README.md](../scripts/sonar/README.md)）。
- **SonarQube（UI Studio）**: プロジェクトキー **`statevia_statevia_ui`**。Quality Gate は API と同じ **Sonar way**（新規コードのみ）。手順は **§5.2**。C# と同様、`tests/` はスキャン対象外（`sonar.exclusions`）。カバレッジは lcov のプロダクションパスだけを見る。

---

## 5. テストと品質ゲート

| 領域 | コマンド（例） |
|------|----------------|
| Engine | `cd dotnet/core/engine && dotnet test statevia-engine.sln` |
| Service API | `cd dotnet/service/api && dotnet test statevia-api.sln` |
| UI | `cd nodejs/studio && npm run lint && npm run typecheck && npm run test:run` |
| UI（Sonar 前） | `cd nodejs/studio && npm run test:coverage` |
| Sonar（一括） | `./scripts/sonar/sonar-scanner-all.ps1`（`-Projects engine,api` で複数指定可。[scripts/sonar/README.md](../scripts/sonar/README.md)） |
| Sonar（CI） | `.github/workflows/sonar.yml`（`main` は全プロジェクト、`main` 向け PR は変更コンポーネント） |

変更した領域に対応するテストを追加または更新し、ローカルで green を確認してから共有する。UI を Sonar に送る前はカバレッジ付きテストを実行する（**§5.2**）。C# の Scanner for .NET スクリプトはすべて `sonar.scanner.scanAll=false` とし、`nodejs/studio` は **`statevia_statevia_ui`** だけが解析する。

### 5.1 Service API — カバレッジと Sonar（手動）

**前提**

- 環境変数 **`SONAR_TOKEN`** を設定していること（SonarQube Cloud の個人アクセストークン）
- 既定の送信先は SonarQube Cloud（`https://sonarcloud.io`、組織 `statevia`）。ローカル Community Build へ送るときは **`SONAR_HOST_URL=http://localhost:9000`** を指定する
- グローバルツール: `dotnet-sonarscanner`、`dotnet-coverage`（スクリプトが利用する）

**カバレッジ runsettings（単体テストのみ確認するとき）**

`dotnet/service/api/coverage.runsettings` では Engine アセンブリと `Program.cs` / `Migrations/` を cobertura から除外する。Api 本体の行が計測対象に含まれることを確認する。

```powershell
cd dotnet/service/api
dotnet test --settings coverage.runsettings --collect:"XPlat Code Coverage"
```

**Sonar スキャン（正本スクリプト）**

リポジトリルートから実行する（カレントディレクトリに依存しない）。

```powershell
# ビルドロック回避（IDE で obj 内ファイルを開いている場合）
dotnet build-server shutdown

# トークン設定後
./scripts/sonar/sonar-scanner-api.ps1
```

スクリプトは次を順に実行する。

1. `dotnet sonarscanner begin`（キー `statevia_statevia_api`、除外は Engine / UI / Program / Migrations / `dotnet/modules/reference` 等。`sonar.scanner.scanAll=false` で `nodejs/studio` を JS/TS 解析に混ぜない）
2. `dotnet build dotnet/service/api/statevia-api.sln`
3. `dotnet-coverage collect "dotnet test"` → `artifacts/sonar/service-api-coverage.xml`
4. `dotnet sonarscanner end`

**注意**

- `dotnet/service/api/sonar-project.properties` は **Scanner for .NET では使わない**（設定は `begin` の `/d:` で渡す）。
- `sonar.exclusions` だけでは `scanAll` が `nodejs/studio/tsconfig.json` を拾う。UI は **`statevia_statevia_ui`**（§5.2）で解析する。
- `STATEVIA_SKIP_SCENARIO_TESTS=true` のとき、API のカバレッジ収集は `Category!=Scenario` でシナリオテストを除外する。Sonar のワークフローはこの環境変数を付ける。
- シナリオ（`Statevia.Service.Api.Scenario.Tests`。Testcontainers の PostgreSQL 16 と API 内 Worker を通す HTTP E2E。実行コマンドの Start / Resume / Cancel を含む）は、手元では `./scripts/test-api.ps1 -ScenarioOnly`（Docker 必要）で回す。Docker が無いと `Skipped` になる。
- CI（`ci.yml` の `API scenario tests`）は `STATEVIA_REQUIRE_SCENARIO_TESTS=true` を付けて `--filter Category=Scenario` を回す。Docker の起動失敗は `Skipped` にせず失敗にし、`Skipped` が 1 件でもあれば落とす。
- スキャン直後は Sonar UI の数値が遅れて反映されることがある。Quality Gate 判定は Sonar のプロジェクト画面を正とする。

### 5.2 UI Studio — カバレッジと Sonar（手動）

**前提**

- 環境変数 **`SONAR_TOKEN`** を設定していること（SonarQube Cloud の個人アクセストークン）
- 既定の送信先は SonarQube Cloud（`https://sonarcloud.io`、組織 `statevia`）。ローカル Community Build へ送るときは **`SONAR_HOST_URL=http://localhost:9000`** を指定する（`compose/sonar.yml`）
- Node.js / npm が PATH にあり、`nodejs/studio` で `npm install` 済みであること
- グローバルまたは `npx` で **`sonar-scanner`** が実行できること

**カバレッジ（Vitest のみ確認するとき）**

```powershell
cd nodejs/studio
npm run test:coverage
```

`coverage/lcov.info` が生成される。除外方針は `nodejs/studio/sonar-project.properties` の `sonar.coverage.exclusions` と `vitest.config.ts` の `coverage.exclude` を揃える（本書 §5.2）。

**Sonar スキャン（正本スクリプト）**

リポジトリルートから実行する（カレントディレクトリに依存しない）。

```powershell
# トークン設定後
./scripts/sonar/sonar-scanner-ui.ps1
```

スクリプトは次を順に実行する。

1. `npm run test:coverage`（`nodejs/studio/coverage/lcov.info` を生成）
2. `npx sonar-scanner`（キー **`statevia_statevia_ui`**、`nodejs/studio/sonar-project.properties` を読み込み。host と organization はスクリプトが渡す）

**手動（`nodejs/studio` をカレントに）**

```powershell
cd nodejs/studio
npm run test:coverage
npx --yes sonar-scanner "-Dsonar.token=$($env:SONAR_TOKEN)" "-Dsonar.projectKey=statevia_statevia_ui" "-Dsonar.organization=statevia" "-Dsonar.host.url=https://sonarcloud.io"
```

**注意**

- HTTP 契約・プロキシ挙動は本リファクタの対象外（`docs/specifications/api-http.md` 等は変更しない）。
- スキャン直後は Sonar UI の数値が遅れて反映されることがある。Quality Gate 判定は Sonar のプロジェクト画面を正とする。
- `tests/` は `sonar.exclusions` でスキャン対象外にする（C# の `excludeTestProjects` と同趣旨）。カバレッジは `coverage/lcov.info` のプロダクションパスだけを使う。
- 詳細は `scripts/sonar/README.md` も参照。

### 5.3 リファレンス Module — Sonar（手動）

first-party Module（`dotnet/modules/reference/`）は **`statevia_statevia_reference`** で解析する。API スキャンには含めない。

```powershell
dotnet build-server shutdown
./scripts/sonar/sonar-scanner-reference.ps1
```

スクリプトは `dotnet/modules/reference/statevia-reference.sln` を build / test し、プロダクションコードだけを当該キーへ送る。`sonar.scanner.scanAll=false` で `nodejs/studio` など MSBuild 対象外のファイルが CPD に混ざらないようにする。ActionPublication の JSON スキーマ定型は独立 Module 間の意図的な重複のため、`sonar.cpd.exclusions` で `*Publication.cs` を CPD 対象外にする。

---

## 6. ブランチ命名

**形式**: `<種別>/<短い説明-kebab-case>`

| 種別 | 用途 | 例 |
|------|------|-----|
| `feature` | 新機能・拡張（デフォルト） | `feature/workflow-cancel-retry` |
| `fix` | 不具合修正 | `fix/command-dedup-race` |
| `chore` | ツール・設定・依存更新（挙動変更が軽微） | `chore/bump-npgsql` |
| `docs` | ドキュメントのみ | `docs/development-guidelines` |
| `test` | テスト追加・整備のみ | `test/engine-scheduler-edge-cases` |

**ルール**

- 説明部は **英語の kebab-case**（小文字・単語はハイフン）。**ASCII** に限定する。
- **1 ブランチ 1 目的**。大きい変更はトピックを分け、必要なら `feature/foo-part-b` のように連番や段階名を付ける。
- **チケット・Issue 番号**を付ける場合は末尾に付与してよい: `feature/io-api-input-idempotency`（任意）。
- **長期エピック**で接頭辞を揃える場合は `feature/<エピック>-<要約>` とする（例: `feature/io-c-api-workflow-start-input`）。

**保護ブランチ**（`main` など）へ直接 push せず、PR 経由でマージする。

---

## 7. コミットと説明文

- **コミットメッセージは日本語**で、何を・なぜかが分かるように書く（英語や他言語は使わない）。
- 1 行で簡潔に。例: バグ修正「〇〇のバグを修正」、機能追加「〇〇機能を追加」、リファクタ「〇〇をリファクタ」。
- PR 説明も日本語で、変更範囲と影響（API 契約・マイグレーション有無）を簡潔に書く。書式は `.github/PULL_REQUEST_TEMPLATE.md` に従う。

---

## 8. 変更履歴

| 日付 | 内容 |
|------|------|
| 2026-12-07 | §7 に PR 本文の書式（`.github/PULL_REQUEST_TEMPLATE.md`）を追記 |
| 2026-11-15 | §3.3 の部品の使い方を、全画面を `shared/ui` の部品で組む形に改め、ボタンの色の役割と既定パレットの色の直書きの禁止を書いた |
| 2026-11-10 | §4.3 から埋め戻しの途中を前提にした記述を外し、新しいプロジェクト・ディレクトリの扱いとマイグレーションの除外の仕組みを書いた |
| 2026-11-10 | §4.3 の ESLint の検出の現状を更新（export した型の公開メンバーも、プロダクトコード全体で検出する） |
| 2026-11-09 | §4.3 の検出の現状を更新（C# のプロダクトプロジェクトはすべて StyleCop のドキュメント欠落規則が有効で、CS1591 の抑制は無い） |
| 2026-11-08 | §4.3 に ESLint の公開メンバーの JSDoc（`memberJsdocEnforcedFiles`）と説明文の必須化を追記 |
| 2026-11-08 | §4.3 に StyleCop のドキュメント欠落規則の有効化の仕方（`StateviaDocumentationRulesEnabled`）を追記 |
| 2026-11-08 | §4.1–4.3 に API ドキュメントの必須範囲（明白でも日本語）、対象外、検出の手段（CS1591・StyleCop のドキュメント欠落規則・ESLint。専用 CI は足さない）を追記 |
| 2026-10-31 | C# を `dotnet/`、Studio を `nodejs/studio/` へ移したのに合わせ、パス・コマンド・共通設定の置き場所を更新 |
| 2026-10-30 | §4.1 に、ルートの `Directory.Build.props`（共通のビルド設定）と `Directory.Packages.props`（パッケージ版の一元管理）を追記 |
| 2026-10-26 | §4.3 に UI ESLint の `sonarjs` 導入・off にしたルールと理由、`jsx-a11y/prefer-tag-over-role` を追記 |
| 2026-10-04 | §4.2 に画面フックと UI の境界を追記 |
| 2026-10-03 | §4.4 / §5 の Sonar 送信先を SonarQube Cloud（組織 `statevia`、Sonar way）へ更新 |
| 2026-09-01 | §4.3 / §5.2 に UI `tests/` のスキャン除外（`sonar.exclusions`。C# テストプロジェクト除外と同趣旨）を追記 |
| 2026-08-31 | §5 / §5.1 に C# スキャナの `scanAll=false`（`ui/studio` 混入防止）を追記 |
| 2026-08-30 | §5 に全コンポーネント一括 Sonar スクリプト（`sonar-scanner-all.ps1`）を追記 |
| 2026-08-24 | §5.3 に scanAll 無効化（UI 混入防止）と Publication JSON の CPD 除外を追記 |
| 2026-08-23 | §5.3 にリファレンス Module（`StateviaModulesReference`）の Sonar 手順を追記 |
| 2026-08-13 | §3.1 を Execution Facade / ドメインサービス分割後の責務に合わせて更新 |
| 2026-07-07 | §1 / §4 / §7 を Git 上の正本として自己完結化（`.cursor` パス参照を廃止） |
| 2026-05-19 | §4.3 / §5 に UI の ESLint・`StateviaUIStudio` Sonar 手順（§5.2・`sonar-scanner-ui.ps1`）を追記 |
| 2026-05-17 | §4.3 / §5.1 に Service API 厳格ビルド・coverlet runsettings・`sonar-scanner-api.ps1` 手順を追記 |
| 2026-04-05 | §4 再編（4.1 C#・4.2 TypeScript・4.3 静的チェック）、正本表に TypeScript 細則を追記 |
| 2026-03-28 | 初版・ブランチ命名を追加 |
