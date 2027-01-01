# ドメインモデル関連図（境界付き）

| 項目 | 値 |
| --- | --- |
| 種別 | Architecture |
| Version | 1.7 |
| 更新日 | 2027-01-01 |
| 関連 | [overview.md](overview.md), [data-integration.md](../specifications/data-integration.md) |

**Version 1.7（2027-01-01）**: 投影は Engine を読まず、保存済みの Checkpoint だけから作ることを書いた。

**Version 1.6（2026-12-31）**: 組み込み Action を実行モードの下限の対象外にしたことを反映した（§5.2）。

**Version 1.5（2026-12-30）**: ModuleHost が `module.yaml` から登録することを反映した。

**Version 1.4（2026-12-21）**: 実行の記録（`ExecutionProgressRecorder` / `ExecutionTerminalRecorder`）と、グラフだけを書く投影を分けた。

**Version 1.3（2026-09-27）**: 定期実行は `ExecutionScheduleService` / `ExecutionScheduleDispatchService`。Start は Facade 経由。

**Version 1.2（2026-08-13）**: Definition の project 認可は `DefinitionService`、永続化は Infrastructure の `IDefinitionRepository`。

**Version 1.1（2026-08-13）**: Execution を `IExecutionService` Facade とドメインサービスへ分割した境界を反映。投影キューを実装済みとして実線化する。

---

関連する概念が増えてきたため、Statevia の主要ドメインモデルを「どの境界に属するか」と「どこが正本か」を含めて俯瞰できるように整理する。

## 1. ドメイン境界と関連

HTTP / Worker は `IExecutionService` のみを見る。実処理は Core-Application のドメインサービスが担い、Facade は Repository / Engine を直接持たない。

```mermaid
flowchart LR
  classDef domain fill:#eef7ff,stroke:#1d4ed8,stroke-width:1px,color:#0f172a;
  classDef integration fill:#eefcf2,stroke:#16a34a,stroke-width:1px,color:#052e16;
  classDef storage fill:#fff7ed,stroke:#ea580c,stroke-width:1px,color:#431407;
  classDef external fill:#f8fafc,stroke:#475569,stroke-width:1px,color:#0f172a;

  subgraph UI["UI境界 (Next.js)"]
    UICommand["Command送信<br/>Start / Cancel / Publish"]
    UIQuery["Read表示<br/>Executions一覧・詳細・Graph"]
  end

  subgraph API["Service API / Application 境界"]
    ApiContract["HTTP契約<br/>/v1/definitions /v1/executions"]
    Facade["ExecutionService<br/>IExecutionService Facade"]
    ExecDomains["Execution ドメインサービス<br/>Query / Lifecycle / WaitEvent / Checkpoint<br/>Ownership / Recovery / Projection"]
    CrossCut["横断<br/>AuthorizationGuard / EngineSession"]
    Recorders["ExecutionProgressRecorder / ExecutionTerminalRecorder<br/>実行の記録"]
    ProjectionQueue["IExecutionProjectionUpdateQueue"]
    EngineCallback["Engine観測コールバック<br/>（目標）"]
    DefinitionService["DefinitionService<br/>定義版管理 + project 認可"]
  end

  subgraph Engine["Core-Engine境界 (Domain Kernel)"]
    DefinitionModel["Definition<br/>AST / Compiler"]
    ExecutionModel["Execution<br/>State遷移 / Fact処理"]
    GraphModel["ExecutionGraph<br/>実行グラフ観測"]
    WaitModel["EventWait（durable wait概念）"]
  end

  subgraph DB["永続境界 (PostgreSQL via EF Core)"]
    DefinitionTables["definitions / definition_versions<br/>定義版の正本"]
    ExecutionTables["executions / execution_waits<br/>execution_runtime_checkpoints<br/>実行の記録"]
    GraphTables["execution_graph_snapshots<br/>投影（表示用のグラフ）"]
    EventStore["event_store<br/>外部可視イベント履歴"]
    Dedup["command_dedup / event_delivery_dedup<br/>冪等・再送制御"]
  end

  UICommand --> ApiContract
  UIQuery --> ApiContract

  ApiContract --> Facade
  ApiContract --> DefinitionService
  Facade --> ExecDomains
  ExecDomains --> CrossCut
  ExecDomains --> ExecutionModel
  ExecDomains --> GraphModel
  ExecDomains --> ProjectionQueue
  ExecDomains --> Recorders
  DefinitionService --> DefinitionModel

  DefinitionService --> DefinitionTables
  ExecDomains --> ExecutionTables
  Recorders --> ExecutionTables
  ProjectionQueue --> GraphTables
  ExecDomains --> EventStore
  ExecDomains --> Dedup

  ExecutionModel --> WaitModel
  ExecutionModel -.状態変化通知（目標）.-> EngineCallback
  EngineCallback --> ProjectionQueue

  class DefinitionModel,ExecutionModel,GraphModel,WaitModel domain;
  class Facade,ExecDomains,CrossCut,Recorders,EngineCallback,ProjectionQueue,DefinitionService,ApiContract integration;
  class DefinitionTables,ExecutionTables,GraphTables,EventStore,Dedup storage;
  class UICommand,UIQuery external;
```

### 1.1 Execution ドメインサービス（Core-Application）

実装パスは `dotnet/core/application/Statevia.Core.Application/Services/`。Worker / Controller の公開契約は `IExecutionService` のままである。

| 型 | 責務 |
| --- | --- |
| `ExecutionService` | `IExecutionService` の薄い Facade。ドメインサービスへ委譲するだけ |
| `ExecutionQueryService` | 一覧・単体・graph・view・events の read-model |
| `ExecutionLifecycleCommandService` | Start / Cancel / QueuedStart |
| `ExecutionWaitEventService` | Publish / Resume、子 Wait リダイレクト入口 |
| `ExecutionCheckpointService` | Persist+Unload / KeepLoaded、Unload ゲート、世代フェンス |
| `ExecutionOwnershipService` | Worker 所有セッションとローカル Load 待機 |
| `ExecutionRecoveryService` | 所有喪失後の hydrate 再開（Wait 非消費） |
| `ExecutionProgressRecorder` | 終端でない実行の記録（実行の状態・待機・Checkpoint）。「休止」と「進行中の更新」 |
| `ExecutionTerminalRecorder` | 終端の記録（実行の状態・待機の削除・終端の Checkpoint・親への通知） |
| `ExecutionProjectionOrchestrator` | 投影更新の単一窓口（既存 queue を含む）。グラフだけを書く |
| `ExecutionIdempotencyService` | command_dedup / event_delivery_dedup |
| `ExecutionForkJoinCoordinator` | 親 Physical Join 完了/失敗と子完了 Resume。Facade からは見えない |
| `ExecutionAuthorizationGuard` | 実行系入口の認可（read / write / mutation / 定義 Execute） |
| `ExecutionEngineSession` | ミューテーション前の Engine hydrate。Unload ゲートは持たない |
| `ExecutionScheduleService` | スケジュール CRUD。発火はしない |
| `ExecutionScheduleDispatchService` | due claim と手動 run。Start は `IExecutionService` |

`IForkChildExecutionCoordinator` は Fork 展開・親 Cancel カスケード・配送先解決を担う既存資産である。Join 再評価は `ExecutionForkJoinCoordinator` が呼び出す。

## 2. 読み方（要点）

- `Core-Engine` は純粋ドメインロジック（定義解釈、遷移、グラフ生成）を担当し、I/O は持たない。
- `Service API` は HTTP アダプタと Composition Root である。Execution のユースケースとトランザクション境界は `dotnet/core/application` が担い、Engine 結果を永続化モデルへ写像する。
- HTTP / Worker 入口は `IExecutionService` Facade のみ。Repository / Auth / Engine は Facade が直接持たない。
- 定期実行の HTTP と Dispatcher（Runtime の HostedService）はスケジュール用サービスへ入る。実行の開始はそこから Facade の Start。work item の kind は Start のまま。Dispatcher は Engine を呼ばない。
- 投影更新の窓口は `ExecutionProjectionOrchestrator` である。保存済みの Checkpoint からグラフだけを書き、Engine は読まず、実行の記録も変えない。
- UI の正本は `GET /v1/executions*` が返す Read Model（`executions` / `execution_graph_snapshots`）である。
- 実行の状態・待機・Checkpoint は、実行を進める判断の根拠になる記録で、`ExecutionProgressRecorder` と `ExecutionTerminalRecorder` が 1 つのトランザクションで書く。グラフの投影とは分ける。
- `event_store` は外部可視イベント履歴、`command_dedup` / `event_delivery_dedup` は冪等制御の責務を持つ。

## 3. 現状と目標の切り分け

- **現状（実装済み）**: 永続化テーブル更新は Application（Service API プロセス内）からのみ実行される。`UI` や `Core-Engine` が DB に直接書き込む経路は持たない。`IExecutionProjectionUpdateQueue` は実装済みで、`ExecutionProjectionOrchestrator` が窓口になる。
- **目標（未導入）**: Engine の状態変化を API 側へ観測コールバックする経路。現状は、Engine が 1 ステップごとに渡す Checkpoint を Application が保存し、保存した Checkpoint から投影する。
- **図の凡例**: 破線は「目標/導入予定」の経路、実線は「現状の責務境界で成立している経路」を示す。

## 4. 参照元ドキュメント

- `docs/architecture/overview.md`
- `docs/specifications/data-integration.md`
- `docs/specifications/api-http.md`
- [decisions/event-store.md](../decisions/event-store.md)
- [reference/glossary.md](../reference/glossary.md)（用語と、コード・DB での書き方）

## 5. Action 実行プラットフォーム境界（Service API）

Engine は `IStateExecutor` のみを知る。Action の解決・テナント可視性・実行モード決定は Service API の Platform 層が担う。

| コンポーネント | 正本 / 責務 | Engine から見えるか |
| --- | --- | --- |
| `IActionCatalog` | actionId → `ActionDescriptor` + in-process factory。`ActionPublication` は sibling 参照 | No |
| `IActionVisibilityResolver` | TenantId + Descriptor → 利用可否 | No |
| `IActionExecutionPolicy` | Context + Descriptor → `ActionExecutionMode`（TrustLevel 下限、緩和不可） | No |
| `IExecutionPolicyProvider` | scope（Org/Project/Env/Tenant）別 `ExecutionPolicy` を返し、base へ最厳優先で合成（緩和不可） | No |
| `IActionExecutionBackendSelector` | `ActionExecutionMode` ＋設定（`ProviderKey`）→ 具体 `IActionExecutionBackend` 選択 | No |
| `IActionExecutionBackend` | Mode を満たす実行実装（in-process / action-host / container / wasm）。1 Mode に複数実装可 | No |
| `IActionExecutor` | Catalog → Visibility → Policy → Selector → Backend ディスパッチ | No（`StateActionExecutorAdapter` 経由で間接委譲） |
| `IModuleSource` / `CompositeModuleSource` | Module 取得元。`Priority` 昇順で集約し重複は高優先勝ち（DI 順非依存） | No |
| `ModuleManifest` | `module.yaml` に書かれた Module の公開契約（識別・Action の一覧・Publication・Execution Contract） | No |
| `ModuleHost` | `CompositeModuleSource` が供給する Module の署名の検証、`module.yaml` の検証、ALC load と Catalog 登録 | No |

共有契約は `dotnet/core/actions/Statevia.Core.Actions.Abstractions`（実行系）/ `dotnet/infrastructure/Statevia.Infrastructure.Modules`（Module 系）。詳細は [actions/platform.md](../specifications/actions/platform.md)。

### 5.1 ExecutionMode（隔離契約）と Backend（実装）の分離

`ActionExecutionMode` は **隔離レベルの契約**（in-process / action-host / container / wasm / remote）であり、Backend は**その契約を満たす具体実装**である。1 Mode に複数 Backend を登録でき、`IActionExecutionBackendSelector` が `Backends:{Mode}` の `ProviderKey` で選択する（単一登録は自動選択、複数登録で未指定は fail-safe エラー、Backend 不在 Mode は `UnsupportedExecutionMode`）。Policy は Mode のみ決定し、実装選択には関与しない。

### 5.2 階層 Execution Policy（緩和不可合成）

`IExecutionPolicyProvider` が scope 別の `ExecutionPolicy`（`MinimumMode`）を返し、base（`ConfigurableExecutionPolicy` の TrustLevel×Env 結果）へ `Strictness.Max` で重ねる。**どの階層も base 下限を緩和できない**。下限は Module の Action だけに掛かり、組み込み Action は常に InProcess で動く。現状実装は Tenant scope（appsettings `Statevia:ExecutionPolicy:Tenants`）のみで、Org/Project scope は将来拡張。

### 5.3 Module 供給パイプライン（Source → Materialize → Host → Catalog）

ModuleHost が consume するのは複数 Source を集約した `CompositeModuleSource`。各 Source は取得した Module を `MaterializedModule`（`dotnet/infrastructure/Statevia.Infrastructure.Modules`・ローカル完全表現＝正本）へ materialize し、`DiscoveredModule`（DTO）へ射影して ModuleHost へ渡す。リモート取得は `MaterializingModuleSourceBase` 派生が acquire→cache→verify→extract→materialize を担う。実装済みは **`OciModuleSource`**（`IOciArtifactFetcher` / OrasProject.Oras、`Statevia:Modules:Oci`、Priority 既定 200）、**`S3ModuleSource`**（`IS3ArtifactFetcher` / AWSSDK.S3、`Statevia:Modules:S3`、Priority 既定 300）、**`GitModuleSource`**（`IGitArtifactFetcher` / HTTP archive・GitHub・GitLab、`Statevia:Modules:Git`、Priority 既定 400）。OCI / S3 / Git とも content identity（manifest digest / ETag・VersionId / commit SHA+ModulePath）解決後にキャッシュ命中なら本体再取得をスキップする。集約は明示 `Priority` 昇順（filesystem=100）、同名 Module は高優先勝ち＋warning、同 Priority は `SourceLabel` で tie-break。`module.yaml` の無い Module は、優先度に関わらず同名の `module.yaml` のある Module に負ける。

### 5.4 version coexist（責務分離・設計のみ）

同一 Module の複数版共存は、**Catalog が fullVersion（major.minor.patch）を保持・検索のみ**担当し、**Compiler 配下の `VersionResolver`** が imports の versionRange から具体版を解決、確定版を **`ResolvedModuleReference`** として不変 Definition に保存し、**Runtime は再解決・フォールバックを一切行わず exact lookup のみ**、という責務分離で設計確定済み（**実装は未着手**）。actionId は論理 ID（`{moduleId}.{actionName}`）を維持し版を含めない。現状 Catalog は actionId 完全一致キーのため、同一 moduleId の複数版は未対応。
