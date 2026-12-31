# アーキテクチャ

| 項目 | 値 |
| --- | --- |
| 種別 | Architecture |
| Version | 2.8 |
| 更新日 | 2026-12-30 |
| 関連 | [domain-model-boundaries.md](domain-model-boundaries.md), [repository-layout.md](repository-layout.md) |

Project: Statevia — Definition Driven Execution Platform

**Version 2.8（2026-12-30）**: リファレンス Module が使ってよい Engine の型を `Statevia.Core.Engine.Abstractions` だけにした（§3）。

**Version 2.7（2026-11-01）**: 依存方向テストに `Statevia.Infrastructure.Actions.Grpc` → `service/*` を足し、禁止する `service/*` に `Statevia.Runtime` を含めた（§3）。

**Version 2.6（2026-11-01）**: 依存方向テストが対象にする Infrastructure のプロジェクトを明記し、既知の負債（Worker / Scheduler → Service.Api、Application → EF Core）を理由とともに書いた（§3.1）。

**Version 2.5（2026-10-31）**: 依存方向テストに、リファレンス Module が使ってよい範囲の外の Engine の型に依存しないルールを足した（§3）。

**Version 2.4（2026-09-27）**: 定期実行は `v1/schedules` と Runtime の Dispatcher。Start は `IExecutionService`。Engine のスケジューラレイヤー（§4.5）とは別。

**Version 2.3（2026-09-01）**: Service API の HTTP 面を auth / admin / events / Module reload まで列挙。

**Version 2.1（2026-08-13）**: Execution ユースケースを `IExecutionService` Facade とドメインサービスへ分割した責務を反映。

**Version 2.0（2026-07-04）**: 4 カテゴリ構成（core / infrastructure / service / ui）とクリーン・アーキテクチャ準拠を反映。

---

## 1. システム構成

### 1.1 構成の要点

- **Core-Engine（C#）**: `dotnet/core/engine/` のライブラリ。API プロセス内で `IExecutionEngine` として同一プロセス利用。独立 HTTP サービスはない。
- **Core-Application（C#）**: `dotnet/core/application/`。ユースケース実装。Engine / Actions.Abstractions のみに依存し、infrastructure / service を参照しない。
- **Infrastructure（C#）**: `dotnet/infrastructure/`。EF Core 永続化、JWT 認証、通知、Module ホスト等の技術実装。
- **Service API（C#）**: `dotnet/service/api/`。ASP.NET Core。HTTP アダプタとして v1/definitions・v1/executions を提供。Composition Root として全層を結合。
- **UI（TypeScript）**: `nodejs/studio/`。Next.js。Route Handler のプロキシ（`/api/core/*`）で Service API の `/v1/*` に転送。

### 1.2 全体図

```mermaid
flowchart LR
  subgraph UI["UI (Next.js)"]
    Web["Web App"]
    Proxy["/api/core/*"]
  end

  subgraph Service["Service Layer"]
    Api["Service.Api<br>(HTTP Adapter)"]
    ActionHost["Service.ActionHost<br>(gRPC sandbox)"]
    Cli["Service.Cli"]
  end

  subgraph Infra["Infrastructure"]
    Persist["Persistence<br>(EF Core + PostgreSQL)"]
    Security["Security<br>(JWT, Tenant)"]
    Modules["Modules<br>(Host + Source)"]
  end

  subgraph Core["Core"]
    App["Application<br>(Use Cases)"]
    Contracts["Application.Contracts<br>(DDD Ports)"]
    Engine["Engine<br>(FSM, Graph)"]
    Actions["Actions.Abstractions<br>(SPI)"]
  end

  Web --> Proxy
  Proxy --> Api
  Api --> App
  Api --> Persist
  Api --> Security
  App --> Engine
  App --> Contracts
  App --> Actions
  Persist --> Contracts
  Security --> Contracts
  Modules --> Actions
  ActionHost --> Engine
  ActionHost --> Actions
```

### 1.3 ディレクトリ対応

| 役割 | 場所 |
| --- | --- |
| Core-Engine | `dotnet/core/engine/Statevia.Core.Engine/` |
| Core-Application | `dotnet/core/application/Statevia.Core.Application/` |
| Application Contracts | `dotnet/core/application/Statevia.Core.Application.Contracts/` |
| Actions Abstractions | `dotnet/core/actions/Statevia.Core.Actions.Abstractions/` |
| Reference Modules | `dotnet/modules/reference/`（実行時は `modules/default/`） |
| Persistence | `dotnet/infrastructure/Statevia.Infrastructure.Persistence/` |
| Security | `dotnet/infrastructure/Statevia.Infrastructure.Security/` |
| Service API | `dotnet/service/api/Statevia.Service.Api/` |
| Action Host | `dotnet/service/action-host/Statevia.Service.ActionHost/` |
| CLI | `dotnet/service/cli/Statevia.Service.Cli/` |
| UI | `nodejs/studio/` |

### 1.4 Docker 構成（参考）

- **postgres**: データベース
- **service-api**: C# API（`dotnet/service/api/Dockerfile`）
- **ui**: Next.js（`nodejs/studio/Dockerfile`）

`docker-compose.yml` はリポジトリルートに配置。

---

## 2. 責任分界

### 2.1 Core-Engine（C# ライブラリ）

- 定義のロード・検証・コンパイル（Definition）
- FSM 遷移・Fork/Join・スケジューラ（Engine / FSM / Join / Scheduler）
- 状態実行・ExecutionGraph の更新（Execution / ExecutionGraph）
- 終端の優先順位はエンジン内で保証

### 2.2 Core-Application（ユースケース）

- 定義の登録・publish・一覧・取得。project ロールは `IProjectAuthorizationService` でユースケースがゲートし、`IDefinitionRepository` は素の永続化（Infrastructure）
- 実行系は `IExecutionService` の薄い Facade。HTTP / Worker は Facade のみを見る
- 実処理はドメインサービスへ委譲する（Query / Lifecycle / WaitEvent / Checkpoint / Ownership / Recovery / Projection）。冪等は `ExecutionIdempotencyService`、親 Physical Join は `ExecutionForkJoinCoordinator`
- 横断: `ExecutionAuthorizationGuard`（認可）、`ExecutionEngineSession`（hydrate）。Unload ゲートは Checkpoint 側
- Facade は Repository / Auth / Engine を直接持たない
- セキュリティスナップショット・Action スキーマ検証

### 2.3 Infrastructure

- EF Core 永続化（CoreDbContext、Migrations、`IDefinitionRepository` を含む Repository 実装）
- JWT 発行・検証・テナントコンテキスト
- 通知送信（SMTP）
- Module ホスト・OCI Source・署名検証
- gRPC Action Backend
- ID 生成（`IIdGenerator`）
  - 永続 PK / 文書キー: `NewSequentialGuid()`（UUIDv7・時刻順）
  - 非永続（TraceId・lease 接尾辞等）: `NewRandomGuid()`（UUIDv4 相当）
  - 本番ホストでは生 `Guid.NewGuid()` を禁止（BannedApi パイロット）。Engine・テストは対象外
  - 固定シード既定テナント ID と適用済みマイグレーションの `gen_random_uuid()` は変更しない
  - DelayWait / ownership recovery の一括 enqueue SQL は当面 `gen_random_uuid()`（DB 側）。アプリ経路の work item は `NewSequentialGuid`

### 2.4 Service API（HTTP アダプタ / DB 所有者）

- **v1/auth**: ログイン、現在 Principal、本人パスワード更新
- **v1/admin**: テナント管理者 API（ユーザー・グループ・API キー・資格のない ServiceAccount・Module catalog）
- **v1/definitions**: 定義の登録・publish・一覧・取得
- **v1/schedules**: 定義の定期 Start。発火は Runtime の Dispatcher が `IExecutionService.StartAsync` を呼ぶ。Engine は回さない
- **v1/executions**: 実行開始・一覧・取得・グラフ・Wait 一覧・キャンセル・Resume・SSE
- **v1/events**: durable Wait への集合配送（`executions.write`。不足は 403）
- **v1/actions/schema**: Action schema（コントローラ認可。Middleware の Principal 必須パスには含めない）
- **POST /internal/modules/reload**: Module 再 scan
- **v1/health**: 死活
- Composition Root: 全層の DI 登録
- Engine は同一プロセスで呼び出しのみ（RPC/HTTP はなし）

### 2.5 UI（Next.js）

- `/api/core/*` で Service API の `/v1/*` にプロキシ
- 一覧・詳細・グラフ表示（ReactFlow）。キャンセル・イベント送信

---

## 3. 依存方向（不変条件）

クリーン・アーキテクチャ（オニオン）に準拠し、以下の依存方向を維持する。C# の層は `dotnet/` からの相対パスで書く（`ui` は `nodejs/studio/`）。

```text
core/engine                              ← 参照なし（最内殻）
core/application.contracts             → core/engine
core/actions.abstractions                → core/engine
core/application                         → core/engine, application.contracts, actions.abstractions

infrastructure/*                         → core/application.contracts or core/actions.abstractions
service/*                                → core/* + infrastructure/*（Composition Root）
ui                                       → service/api（HTTP のみ）
```

**禁止（`dotnet/tests/Statevia.Architecture.Tests` で機械的に検出）:**

- `core/*` → `infrastructure/*`
- `core/*` → `service/*`
- `infrastructure/*` → `service/*`（Infrastructure の 6 プロジェクトすべて。`service/*` には `service/runtime` の `Statevia.Runtime` を含む）
- `modules/reference/*` → Module が使ってよい範囲の外の Engine の型（使ってよいのは `Statevia.Core.Engine.Abstractions` だけ。[module-zip-layout.md](../specifications/actions/module-zip-layout.md) §3）

テストは CI の Architecture tests（`dotnet test dotnet/tests/Statevia.Architecture.Tests`）で毎回実行する。

### 3.1 既知の負債

次の 2 つは上の依存方向から外れているが、Spec `action-runtime-composition` で直すまで残している。テストでは禁止していない。

| 依存 | 理由 | 解消の方針 |
| --- | --- | --- |
| `service/runtime` の Worker / Scheduler（`Statevia.Service.Runtime.Worker` / `.Scheduler`）→ `service/api`（`Statevia.Service.Api`） | 実行ランタイムの組み立て（`AddStateviaExecutionRuntime`。Module ホスト・Docker・各 Backend の登録）と、Action の Catalog / Policy / Backend の型が `Statevia.Service.Api` の中にある。分離した Worker / Scheduler はこれを使うため API のアセンブリを参照している | Catalog / Policy / Backend を HTTP のプロジェクトの外へ出し、Worker は Service.Api を参照しない（同 Spec の要件 1・2） |
| `core/application`（`Statevia.Core.Application`）→ EF Core（`Microsoft.EntityFrameworkCore` のパッケージ） | 一意制約違反（重複キー）を見分けるため、ユースケースが `DbUpdateException` を捕捉している（`DefinitionService`、`EventIngressService`、`ExecutionIdempotencyService`、`ExecutionLifecycleCommandService`、`ExecutionScheduleDispatchService`、`ExecutionWaitEventService`、`SystemScheduleProvisioner`、`EventDeliveryRetryPolicy` の 8 ファイル）。Application.Contracts の行型も EF のエンティティと同じ形である | Contracts からテーブル行型をなくし、`DbUpdateException` の変換を Infrastructure（DbContext の `SaveChangesAsync`）へ移して、Application が EF の型を参照しないようにする（同 Spec の要件 6） |

---

## 4. Core-Engine のレイヤー

Core-Engine は定義駆動・事実駆動型 FSM に基づくワークフローエンジン。以下はエンジン内部のレイヤーと責務（`dotnet/core/engine/Statevia.Core.Engine/` に実装）。

### 4.1 概要（データフロー）

Definition (YAML / JSON)
→ AST
→ Compiler
→ FSM / Fork / Join / JoinTracker
→ Scheduler（並列制御）
→ State Executor（非同期実行）
→ Execution Graph（観測）

### 4.2 定義レイヤー (Definition)

ワークフロー定義の読み込みと検証を担当。

### 4.3 コンパイラレイヤー (Compiler)

定義を内部ランタイム構造に変換する：

- FSM 遷移テーブル
- Fork テーブル
- Join トラッカー

### 4.4 FSM レイヤー

事実に基づいて遷移を評価する：(State, Fact) → TransitionResult

### 4.5 スケジューラレイヤー (Scheduler)

実行順序と並列度を制御。エンジンは同時実行制限を超えるポリシーは強制しない。

### 4.6 エグゼキュータレイヤー (Executor)

ユーザー定義の状態を非同期で実行する。

### 4.7 実行グラフ (Execution Graph)

デバッグと可視化のための実行履歴を記録。観測用であり、実行には影響しない。
