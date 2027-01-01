# 用語集

| 項目 | 値 |
| --- | --- |
| 種別 | Reference |
| Version | 1.30 |
| 更新日 | 2027-01-01 |
| 関連 | [../concepts/README.md](../concepts/README.md), [../architecture/domain-model-boundaries.md](../architecture/domain-model-boundaries.md) |

---

Statevia の主な用語と、それぞれを API・YAML・コードでどう書くかの一覧。同じ概念に別の語を使わないこと、似た語でも別の概念なら区別することを目的にする。

読者は API / UI / 運用の利用者と、コードを読むコントリビュータ。意味の正本は各 Specification で、ここでは要約とリンクだけを置く。

## 読み方

- **用語**: このプロジェクトで使う語。
- **UI**: Studio の日本語画面で使う語。英語画面の語は括弧内に書く。「—」は画面に出さない語。画面の語は API や YAML の書き方と違うことがある。
- **書き方**: API の JSON・定義 YAML・DB の列・コードの識別子での表記。
- **使わない語・区別**: 同じ意味で使わない同義語と、紛らわしい別の概念。

## 定義

| 用語 | UI | 意味 | 書き方 | 使わない語・区別 |
| --- | --- | --- | --- | --- |
| Definition | 定義 | ワークフローを記述した設計の正本。publish すると版が追加される | `/v1/definitions`、`definitions` テーブル、`Definition*` | Spec / Template / Blueprint は使わない |
| Definition Version | 版 | publish ごとに追加される不変の定義。実行はどれか 1 つの版に固定される | `definition_version_id`、`definition_versions` テーブル | 既存版の上書きは無い（append-only） |
| ワークフロー（Workflow） | ワークフロー（サイドメニューの見出し） | 定義が記述する処理の流れ。定義 YAML のルートキー `workflow:` と、`workflow.invoke` Action の名前に使う | `workflow:`、`CompiledWorkflowDefinition` | 実行中のインスタンスは Execution と呼ぶ（[旧語として残る Workflow](#旧語として残る-workflow)） |
| states 形式 / nodes 形式 | — | 定義 YAML の 2 つの書き方。nodes 形式はエディタ向けで、実行前に states 形式へ正規化される | `StateWorkflowDefinitionLoader`、`NodesWorkflowDefinitionLoader` | — |
| State | ノード（定義エディタ） | 定義上の状態。名前（StateName）を持ち、任意で Action を持つ | 定義 YAML の `name`、`StateDefinition` | 実行グラフの Node とは別（[State と Node](#state-と-node)）。画面ではどちらも「ノード」と呼ぶ |
| Compile | — | publish 時に構文検証・Action 解決を行い、実行可能なグラフへ変換すること | `DefinitionCompilerService` | — |

詳細は [specifications/definition.md](../specifications/definition.md)。

## 実行

| 用語 | UI | 意味 | 書き方 | 使わない語・区別 |
| --- | --- | --- | --- | --- |
| Execution | 実行 | 定義の 1 つの版に従って進む状態機械のインスタンス | `/v1/executions`、`executionId`、`executions` テーブル、`Execution*` | Workflow / Run とは呼ばない（[Run](#engine-のライフサイクルと-checkpoint) は Engine の操作の名前）。Instance は Engine がメモリ上に持つ実行状態 `ExecutionInstance` だけに使う |
| displayId / resourceId | ID / UUID | 定義と実行を識別する 2 つの ID。displayId は短い英数字、resourceId は UUID | `displayId`、`resourceId` | 画面で「表示ID」「リソースID」は使わない |
| 実行ステータス | ステータス | Execution のライフサイクル。内部の値と HTTP の値で綴りが違う | 内部の値（`executions.status`）は `Running` / `Completed` / `Failed` / `Cancelled` / `Unknown`（`ExecutionProjectionStatuses`）。HTTP は `ACTIVE` / `COMPLETED` / `FAILED` / `CANCELED` / `UNKNOWN`（`ExecutionContractStatuses`。変換は `ExecutionStatusMapper`） | 内部の値を HTTP に出さない。内部の `Running` は HTTP では `ACTIVE`、`Cancelled` は `CANCELED`。Fact の `Cancelled` は遷移のキーで、実行ステータスではない。画面は HTTP の値を訳さずに出す |
| Execution Context | 実行のデータ | 1 つの Execution の実行時データ。定義 YAML のパス式（`$.input` / `$.vars` / `$.states` など）の評価の起点になる | `WorkflowExecutionContext`（.NET の `ExecutionContext` と衝突しないための型名） | Execution そのものではない。型名の `Workflow` は旧語ではない |
| Fact | — | 完了・失敗・キャンセル・合流など、状態で実際に起きた結果。遷移は Fact だけで確定する | `Fact.Completed` / `Failed` / `Cancelled` / `Joined`、定義 YAML の `on`、`CompiledFactTransition` | キャンセル**要求**は Fact ではない。監査イベント・待機イベントとも別（[Command・Event・Fact](#commandeventfact)） |
| Fork / Join | 並列分岐 / 合流（Parallel / Join） | 並列分岐と合流を表す制御ノード。状態そのものではない | 定義 YAML の `fork` / `join` | — |
| 物理子 Execution | — | Hosted Runtime が Fork の分岐ごとに作る子の Execution。親子の関係は `execution_branches` が正本 | `execution_branches`、`ForkChildExecutionCoordinator` | `workflow.invoke` で起動する子ワークフローとは別（[2 種類の子 Execution](#2-種類の子-execution)） |
| Wait | 待機、待機キー | 外部イベントや再開を待つ、永続化される待機 | `EventWait`、`waitKey`、`execution_waits` テーブル | — |
| 購読 | 購読 | `wait.subscribe` の Wait が、topic と key で集合配送を待っている状態。Wait 1 つにつき topic / key の組ごとに 1 つ | 定義 YAML の `wait.subscribe`、`execution_wait_subscriptions` テーブル | Wait そのものとは区別する。Signal の Wait（`wait.events`）には購読が無い |
| 集合配送 | 集合配送 | topic と key を送り、一致した購読の Wait をテナントの中で 1:N に再開すること。実行を指定しない。照合するのは、送り手（Builtin では発行した実行の開始者）が所属し、操作できる定義に入る実行の購読だけ | `POST /v1/events`、Builtin `event.publish`、`IEventIngressService` | 実行へのイベント送信（`POST /v1/executions/{id}/events`）とは別の経路。「発行」だけで書くと定義の publish と紛らわしい |
| 待機イベント | イベント、イベント名 | Wait を再開させる外部からの入力。配送すると監査イベント `EventPublished` が残る | `POST /v1/executions/{id}/events`、`POST /v1/events`、`POST /v1/executions/{id}/nodes/{nodeId}/resume`、`ExecutionWaitEventService` | Fact ではない（再開後に状態が出す結果が Fact）。監査イベントの記録そのものとも別 |
| 待機中（の実行） | 待機中 | 自身または子孫の物理子 Execution が、人や外部の入力を待つ Wait（`EventWait` / `CallbackWait`）を 1 つ以上持つ、`ACTIVE` のルートの Execution。実行ステータスの値ではない | `GET /v1/executions` のクエリと応答の `waiting`、`ExecutionWaitingQueries` | 実行ステータスに `WAITING` は無い。画面は `ACTIVE` のバッジに「待機中」の印を足す。期限で自動に再開する `DelayWait` だけの実行は待機中にしない |
| 要対応（の実行） | 要対応 | 待機中の Execution と、`FAILED` の Execution を合わせたもの。`FAILED` は期間で区切らない | `GET /v1/executions` のクエリ `needsAttention`、`GET /v1/executions/counts` の `needsAttention` | 「アラート」「インシデント」は使わない |
| 最後の実行 | 最後の実行 | 定義のルートの Execution のうち、全版を通して開始日時がいちばん新しいもの | `GET /v1/definitions` の各要素の `lastExecution` | 版ごとの最後ではない。物理子 Execution は選ばない |
| Cancel | キャンセル | 利用者による協調的なキャンセル。要求は Command として受け付け、遷移は状態がキャンセルを処理した Fact まで保留される | `POST /v1/executions/{id}/cancel` | 利用者のキャンセルを Abort / Kill と呼ばない（強制終了はしない）。Abort は Host の打ち切りを指す別の概念（[Cancel と Abort](#cancel-と-abort)）。画面で「取消」「中止」は使わない。確認ダイアログを閉じる操作は「やめる」と書き、キャンセルと呼ばない |
| Resume | 再開 | 待機中の Execution を再開すること。HTTP の再開・イベント送信は「受け付け」（待機と照合して `Resume` の work item を積む）で応答し、Worker が「適用」（Engine で待機を解消する）を行う | `ExecutionWaitEventService`、`WaitDeliveryMatcher` | 受け付けと適用を混同しない（204 は受け付けを表す） |
| 取り残された実行 | — | 状態が `Running` のまま、動かしているプロセスも、所有も、work item も、待機も無く、自分では進まない Execution。起きない想定（どこで止まっても、別の Worker が保存したステップから引き継ぐ。続けられない実行は `Failed` にする。[durability.md](../concepts/durability.md#続けられない実行の扱い)）。起きたときはキャンセルで終端にできる | 状態や列は無い | 「停滞」（投影が古い Running の件数。長い Action も含む）より狭い |
| Schedule | 定期実行 | 決まった時刻に Execution を開始する設定。発火時の Start は run-as の ServiceAccount が呼び出し元になる | `/v1/schedules`、`ExecutionSchedule*` | Job は使わない。画面では run-as を「実行するサービスアカウント」、発火を「実行の開始時」、`overlapPolicy` を「同時実行」と書く。`JobKey` はシステムが作る定期実行（滞留した実行のレポートなど）を見分けるキー |

詳細は [execution-model.md](../concepts/execution-model.md) と [specifications/execution/](../specifications/execution/)。

## 状態とグラフ

| 用語 | UI | 意味 | 書き方 | 使わない語・区別 |
| --- | --- | --- | --- | --- |
| ExecutionGraph | グラフ、遷移 | 実行時グラフ。ノードと遷移（edge）を持つ | `GET /v1/executions/{id}/graph`、`ExecutionGraph` | — |
| Node | ノード | 実行グラフ上の 1 つの実行単位。同じ State を複数回訪れると、訪問ごとに Node ができる | `nodes[*].nodeId`、`ExecutionNode` | Node を Step / Stage と呼ばない（[ステップ](#engine-のライフサイクルと-checkpoint)は状態を進める単位で、別の概念）。同じ State を訪れた回数は画面で「回」「回目」（Pass）と書き、「訪問」「試行回数」は使わない |
| nodeId | — | ランタイムが採番する実行ノードの ID（opaque） | `nodeId` | 定義上の状態名 `nodeName` とは別 |
| nodeName | — | Node に対応する定義上の状態名（StateName と同じ値） | `nodeName` | 旧キー `stateName` は使わない |
| nodeType | タイプ | Node の種別 | `nodeType`（`Start` / `Task` / `Fork` / `Join` / `Wait` / `End`） | Node は独自の状態文字列を持たない。終わったかどうかと結果は `completedAt` と `fact` で表す。IDLE / READY などの語は実装に無い。画面は種別と状態の値を訳さず、大文字にそろえて出す（`Task` → `TASK`） |
| NodeFailure | 失敗情報 | `Failed` で閉じた Node の失敗理由。公開コードと許可した引数（識別子）だけを持つ | `ExecutionNode.Failure`（`code` / `arguments`）、`StateExecutionFailedException` | 例外の本文・スタック・input の値は持たない。理由の分からない失敗は `action.failed`。HTTP の `error.code` とは別の一覧 |

詳細は [specifications/execution/execution-graph.md](../specifications/execution/execution-graph.md)。

## Engine のライフサイクルと Checkpoint

Engine が実行を進め、止め、続きから始めるときの語。どれも画面と HTTP には出ない。

| 用語 | UI | 意味 | 書き方 | 使わない語・区別 |
| --- | --- | --- | --- | --- |
| Checkpoint | — | 実行を続きから再開するために Engine が作る、ステップの境目の状態 | `ExecutionRuntimeCheckpoint`（形式の版 `schemaVersion` は 4）、`execution_runtime_checkpoints` テーブル | 画面用のグラフ（投影）とも、観測用の `ExecutionSnapshot` とも別 |
| ステップ | — | 結果（Fact）と出力を記録し、遷移を決め、次のノードを発行済みか待機にするまでを、まとめて反映する単位 | `StepCommitter` | Node や State のことではない |
| 発行済み（ノードの状態） | — | Action を呼ぶと決めたが、結果がまだ無い。この状態で止まると結果は分からない | `NodeState.Dispatched` | 「実行中」と言わない（Action が動き始めているとは限らない） |
| 待機（ノードの状態） | — | 再開のイベントを待っている。Action の並列枠を使わない | `NodeState.Waiting` | 永続化された待機（`execution_waits`）は、これを写したもの |
| 完了（ノードの状態） | — | 結果と遷移の両方を反映した。結果が失敗やキャンセルでも「完了」 | `NodeState.Completed` | 実行ステータスの `Completed` とも、Fact の `Completed` とも別 |
| 受け付け済み | — | 実行を作って入力を受けたが、まだノードが無い | `ExecutionPhase.Created` | HTTP の再開やキャンセルの「受け付け」とは別 |
| 休止 | — | 発行済みのノードが無く、待機か合流待ちだけが残っている。メモリから降ろしてよい | `ExecutionPhase.Parked` | 実行ステータスの値ではない（HTTP では `ACTIVE`） |
| Run | — | 受け付け済みか、Restore した実行を進め始める操作 | `IExecutionEngine.Run` | HTTP の実行の開始（Start）とも、Execution の別名でもない |
| Restore | — | Checkpoint を検証して、Engine に状態を戻す操作。Run を呼ぶまで Action は呼ばれない | `IExecutionEngine.Restore` | Import は使わない。古い文書にある hydrate は、Restore と Run を合わせた処理を指す |
| 復元の連続回数 | — | ノードが新しく完了しないまま、続けて Restore した回数。上限に達した実行は `Failed` にする | `execution_runtime_checkpoints.restore_count`、`Statevia:Runtime:Worker:MaxConsecutiveRestores`（既定 10）、失敗理由 `execution.restore_limit_exceeded` | work item の試行回数（`attempts`。例外で終わった処理の回数）とは別 |
| Park | — | 新しい Action を呼ぶのを止め、呼び出し中の Action が戻り、反映したステップの保存が終わるのを待つ操作 | `IExecutionEngine.ParkAsync` | Unload（メモリから降ろすだけ）とは別 |
| Abort | — | Host の都合で、このプロセスでは実行を続けないと決める操作。日本語では「打ち切り」と書く。実行は終端にならない | `IExecutionEngine.Abort` | 利用者の Cancel とは別（[Cancel と Abort](#cancel-と-abort)） |
| GraphHash | — | コンパイルした定義の要約。Restore では、実行を受け付けたとき・Checkpoint・いま読み込んだ定義の版の 3 つで、最初の開始では Checkpoint を除いた 2 つで、一致するかを確かめる | `graphHash`、`executions.graph_hash`、`GraphHasher` | 定義の版（`definition_version_id`）とは別 |
| Occurrence | 回数（Pass） | 同じ実行の中で、同じ State に何回目に到達したか（1 始まり） | `occurrence`（API・実行グラフ・Checkpoint）、`ActionDispatch.Occurrence` | 再試行の回数でも、DeliveryCount でもない |
| DeliveryCount（配送回数） | — | 同じ論理的な呼び出しを Action に届けると決めた回数。再発行のたびに 1 増える。呼ぶ前に止まった分も数える | `deliveryCount`、`StateContext.DeliveryCount` | work item の試行回数（`attempts`）とは別 |
| Action の冪等キー | — | 実行 ID・State 名・Occurrence から決まる値。再発行しても変わらない | `ActionIdempotencyKey`、`StateContext.IdempotencyKey`（`v1:` で始まる） | 利用者が付ける冪等キー（`X-Idempotency-Key`）とは別 |
| 復元の失敗 | — | Checkpoint の破損や、定義との不一致で、実行を続けられないこと。実行を `Failed` にする | 失敗理由の公開コード `execution.restore_failed` | プロセスの停止そのものは失敗ではない（別の Worker が続ける）。復元の連続回数の上限（`execution.restore_limit_exceeded`）とは別の理由 |
| 結果不明 | 結果不明（Outcome unknown） | Action を呼んだ後、結果を保存する前に止まり、成功したか失敗したかが分からないこと。`no-redeliver` の Action では、呼び直さずに実行を失敗にする | 失敗理由の公開コード `action.outcome_unknown` | Action の失敗（`action.failed`）とは別。成功していることもある |
| Action の並列枠 | — | Engine がプロセス全体で同時に呼ぶ Action の数の上限 | `Statevia:Runtime:Worker:ActionParallelism`、`ExecutionEngineOptions.MaxParallelism` | work item の同時処理数（`MaxConcurrency`）とは別 |

詳細は [engine-standalone-guide.md](../guides/engine-standalone-guide.md) と [durability.md](../concepts/durability.md)。

## Action と Module

| 用語 | UI | 意味 | 書き方 | 使わない語・区別 |
| --- | --- | --- | --- | --- |
| Action | アクション | State に紐づく実行可能な単位 | 定義 YAML の `action`、`actionId`、`IActionExecutor` | Task / Activity は使わない（`Task` は C# の型と `nodeType` の値 `Task` にだけ使う）。エンジンの副作用の総称（`fsm.md` の Effect）を Action と呼ばない |
| actionId | アクションの ID | Action の論理 ID。`{moduleId}.{actionName}` の形で、版を含まない | `actionId` | — |
| Module | アクションモジュール（Action module） | Action を束ねた配布単位。zip にまとめ、署名・信頼レベル付与の対象になる | `module.yaml` の `moduleId`、`ModuleHost`、`IModuleSource` | Plugin / Package は使わない |
| Manifest | — | Module の公開契約を書いたファイル。Module の識別、Action の一覧、Publication、Execution Contract を持つ。無い Module は登録しない | `module.yaml`、`ModuleManifest`、`ModuleManifestReader` | 署名ファイル（`signature.json`）とは別 |
| ファイル一覧 | — | Module の全ファイルの相対パスと SHA-256 を並べたもの。署名の対象 | `{moduleDirectoryName}.files.sha256`、`ModuleFileList` | Manifest とは別。Action の一覧ではない |
| Execution Contract | — | 作者が Action ごとに宣言する、起動口・リソースの推奨・配送ポリシー | `module.yaml` の `execution`、`ActionExecutionContract` | Execution Mode（隔離レベル。Policy が決める）とは別。宣言値がそのまま実効値になるとは限らない。リソースの推奨値は、テナントやデプロイの制限の内側に収めて使う（[platform.md §4.4](../specifications/actions/platform.md#44-作者が推奨するリソース)） |
| 起動口（entrypoint） | — | Action を動かすときに呼ぶ、Module の中のコードの位置。`runtime: dotnet` では `IState<,>` を実装した型 | `module.yaml` の `execution.entrypoint`、`ActionEntrypoint` | — |
| 配送ポリシー | — | 停止の後に、結果の分からない Action をもう一度呼んでよいかの宣言。発行済みのまま残った Checkpoint から続けるときに効く（[execution-guarantees.md](../specifications/actions/execution-guarantees.md#3-配送ポリシー)） | `module.yaml` の `execution.deliveryPolicy`（`redeliver` / `no-redeliver`）、`ActionDeliveryPolicy` | Action の再試行（`retry`）、work item の再配送とは別。`redeliver` は 2 回以上届くことがある |
| Publication | — | Action の表示名・入出力の schema・UI 情報 | `module.yaml` の `publication`、`ActionPublication` | 定義の公開（publish）とは別 |
| Catalog | — | 登録済み Action の一覧。publish 時に Action ID を照合する | `IActionCatalog`、`ActionDescriptor` | — |
| Action Binding | アクションバインディング | 独自の Action に渡す変数とシークレット。定義の外にテナント単位で保存する | `/v1/admin/action-bindings` | — |
| TrustLevel | — | 署名と検証結果から決まる Module の信頼レベル | `TrustLevel` | — |
| Execution Mode | — | Action をどの隔離レベルで動かすかの契約（InProcess / OutOfProcess / Container 等） | `ActionExecutionMode` | 実装は Backend と呼ぶ |
| Backend | — | Execution Mode を満たす具体的な実装。1 つの Mode に複数あり得る | `IActionExecutionBackend` | — |
| Policy | — | TrustLevel・環境・テナント下限から Execution Mode を決める規則。下限は緩められない。下限は Module の Action に掛かり、組み込み Action は常に InProcess で動く | `IActionExecutionPolicy`、`IExecutionPolicyProvider` | — |
| Action Host | — | OutOfProcess で Action を動かす gRPC のプロセス | `dotnet/service/action-host` | — |

詳細は [actions.md](../concepts/actions.md) と [specifications/actions/](../specifications/actions/)。

## イベントと永続化

| 用語 | UI | 意味 | 書き方 | 使わない語・区別 |
| --- | --- | --- | --- | --- |
| Command | — | 外部からの操作要求（実行の Start / Cancel / 待機イベントの配送、定義の publish など）。監査イベントを残すのは実行への Start / Cancel / 待機イベントの配送だけ | `command_dedup` | Fact とは別（要求であって結果ではない） |
| 監査イベント（Event） | イベント | Execution に起きたことを `event_store` に残した記録。種別は 3 つだけ | `event_store.type` の値 `WorkflowStarted` / `WorkflowCancelled` / `EventPublished`（`EventStoreEventType`） | Fact ではない。`WorkflowCancelled` はキャンセルの処理が終わった後に残る。種別名の `Workflow` は旧語（[旧語として残る Workflow](#旧語として残る-workflow)）。管理操作の監査記録とは別 |
| 監査記録 | 監査記録 | 管理操作を 1 件ずつ残したテナント単位の記録。業務の変更と同じトランザクションで書き、変更も削除もしない | `audit_records`、`AuditRecord`、操作名は `AuditOperations`（`api_key.issued` など） | 監査イベント（実行の記録）とは別。構造化ログ（アプリログ）とも別。UI で「監査ログ」と書かない |
| 相関 ID | — | 1 つの外部要求から起きた監査イベントと監査記録をまとめる ID。HTTP の TraceId を使う | `correlation_id`、`CorrelationId` | 冪等キー（`X-Idempotency-Key`）とは別。本人の確認には使わない |
| Read Model | — | UI と `GET /v1/executions*` が返す内容 | 実行の状態は `executions`（実行の記録）、グラフは `execution_graph_snapshots`（投影） | 実行を進める判断にはグラフを使わない |
| 実行の記録 | — | 実行を進める・再開する・終わらせる判断の根拠になる永続の記録。1 つのトランザクションで書く | `executions` の状態、`execution_waits`、`execution_runtime_checkpoints`、`execution_work_items`、`execution_branches` | 投影とは別。監査イベントとも別 |
| 投影 | — | 保存済みの Checkpoint から作る、表示用の写し。遅れることがあり、失っても作り直せる | `execution_graph_snapshots` | 実行の判断に使わない |
| 保存の連番（`checkpointSeq`） | — | Engine が、ステップで Checkpoint の中身を作るたびに 1 増やす、実行ごとの番号。Host は保存するときに列へ写し、グラフがどの保存まで反映したかと比べる | Checkpoint の `checkpointSeq`、`execution_runtime_checkpoints.checkpoint_seq`、`execution_graph_snapshots.projected_seq` | 所有の世代（`owner_generation`。所有を獲得するたびに増える）とは別 |
| 追いつき（投影の） | — | グラフが保存済みの Checkpoint より遅れている実行（Worker が動かしているものを含む）を 30 秒ごとに見つけて、投影し直すこと | `ExecutionProjectionCatchUpHostedService`、ログ `70411`・`70412` | 所有の回復（lease の切れた実行を別の Worker が引き継ぐこと）とは別。実行は進めない |
| work item | — | 実行の開始・再開・キャンセルを Worker へ配送する永続のキューの 1 件。lease つきで取り、終わると Complete する | `execution_work_items`、kind は `Start` / `Resume` / `Cancel`（`ExecutionWorkItemKinds`）、`IExecutionWorkQueue` | Command そのものではない（受け付けた Command を非同期に運ぶ入れ物）。監査イベントとも別 |
| 所有 | — | Worker が実行を動かしている間、その実行を排他に持つこと。lease を heartbeat で延長し、世代（`owner_generation`）の一致で書き込みを守る。lease が切れると recovery で別の Worker が引き継ぐ | `execution_runtime_checkpoints` の `owner_worker_id` / `lease_until` / `owner_generation`、`BeginOwnedSessionAsync` | work item の lease とは別。ドレインの上限時間を過ぎた Worker は、自分から所有を手放す |
| Worker | — | work item を取り、Engine で実行を動かすプロセスの役割。専用のプロセスのほか、既定の構成では Service API の中でも動く | `ExecutionWorkItemWorkerHostedService`、`Statevia.Service.Runtime.Worker`、設定は `Statevia:Runtime:Worker:*` | Scheduler（期限や時刻を見て work item を積む役割）と Action Host（Action の処理を動かすプロセス）とは別 |
| ドレイン | — | 停止の合図を受けた Worker が、新しい work item を取るのをやめ、動かしている実行を待機か終端まで進めてから止まること | `WorkerDrainCoordinator`、ログ `70011`〜`70014` | 「グレースフルシャットダウン」は使わない。投影キューの書き込みを待つ処理（`DrainAsync` という名前のメソッド）とは別 |
| ドレインの上限時間 | — | ドレインで待つ時間の上限。過ぎたら実行を打ち切って手放す | `Statevia:Runtime:Worker:DrainTimeout`（既定 5 分） | コンテナの実行環境が強制終了するまでの「停止の猶予」とは別。停止の猶予は、ドレインの上限時間より長くする |
| 冪等キー | — | 同じ Command やイベント配送を二重に適用しないための記録。`command_dedup` には、実行の中の Action の冪等キーも入る | `X-Idempotency-Key`、`command_dedup`、`event_delivery_dedup` | [Action の冪等キー](#engine-のライフサイクルと-checkpoint)（Engine が作る値）とは別 |
| スキーマグループ | — | DB スキーマの文書で、テーブルをまとめて呼ぶ名前 | `KnowledgeSpace`（定義・Project など）/ `ExecutionSpace`（実行の記録など）。[database-schema.md](database-schema.md) の表の列 | コードの型・名前空間・DB スキーマではない |

詳細は [durability.md](../concepts/durability.md) と [specifications/data-integration.md](../specifications/data-integration.md)。監査の正本は [specifications/platform/audit-trail.md](../specifications/platform/audit-trail.md)。

## テナントと認証

| 用語 | UI | 意味 | 書き方 | 使わない語・区別 |
| --- | --- | --- | --- | --- |
| Tenant | テナント | データとアクセスを分ける最上位の境界。認証後も常にテナント単位で検証する | `X-Tenant-Id`（値は `tenant_key`）、`TenantId` | Organization / Workspace は使わない |
| Project | プロジェクト、プロジェクトキー | テナント内で定義をまとめ、Principal の所属で認可する単位。定義は必ずどれか 1 つの Project に属する | `projectId`、`/v1/projects`、プロジェクトキーは `slug` | — |
| Project ロール | 閲覧者・実行者・公開者・管理者（Reader / Executor / Publisher / Admin） | Project への所属で決まる権限の段階 | `reader` / `executor` / `publisher` / `admin` | 画面で「実行」だけをロール名にしない（Execution と紛らわしい） |
| Principal | ユーザーまたはサービスアカウント | 認証された呼び出し主体。User と ServiceAccount がある | `principal_id`、`PrincipalId` | 画面では Principal・プリンシパルを使わず、文脈で一方に絞れるならその語を書く。「主体」と訳さない。Identity / Subject は使わない（JWT の `sub` は互換のための別名） |
| ServiceAccount | サービスアカウント | 人ではない Principal。API キーと定期実行の run-as に使う | `ServiceAccount`、`runAsPrincipalId` | — |
| Resource Grant | 操作できる定義 | Principal が閲覧・開始などをできる定義と Project の絞り込み | `/v1/admin/users/{userId}/resource-grants`、`RESOURCE_GRANT_DENIED` | 画面で「実行リソース許可」は使わない |
| Actor | 操作者 | 監査イベントと監査記録を起こした者。Principal（user / service_account）のほか、system / scheduler がある（external は予約） | `actor_kind`、`actor_id` | Principal と同じではない（scheduler などを含む）。UI で「実行者」と書かない（Project ロールの「実行者」と紛れる） |
| Permission Key | 権限 | 操作ごとの権限の名前 | [permission-keys.md](permission-keys.md) | — |
| テナント上限（ソフトリミット） | — | テナントごとに値を変えられる数値の上限。閉じたカタログのキー（Principal ごとの許可件数、Container のメモリ・CPU・タイムアウト、テナント内の Project・定義・定期実行の作成件数）だけがあり、値はコード窓（下限とコード絶対天井）とデプロイ天井の内側だけを動く | `TenantLimitCatalog`、キーは `principal.grants.projects`、`tenant.projects` など、デプロイ天井は `Statevia:ExecutionPolicy:LimitCeiling` | 数量の上限（Quota）と書かない。Principal ごとの許可件数（`principal.grants.*`）と、テナント内の作成件数（`tenant.*`）は別のキー。コード窓とデプロイ天井は「ハード天井」で、テナントの値では上げられない |

詳細は [platform.md](../concepts/platform.md) と [specifications/platform/security-runtime.md](../specifications/platform/security-runtime.md)。

## 紛らわしい組

### State と Node

State は**定義上**の状態で、名前で識別する。Node は**実行グラフ上**の実行単位で、ランタイムが採番する `nodeId` で識別する。同じ State を複数回訪れると、訪問ごとに Node ができる（Studio のキャンバスは同じ `nodeName` の訪問を 1 つにまとめて表示する）。実行グラフの `edges[*].from` / `to` が指すのは `nodeId` で、状態名ではない。

### Cancel と Abort

| | Cancel（キャンセル） | Abort（打ち切り） |
| --- | --- | --- |
| 決める人 | 利用者 | Host（Worker など） |
| 使う場面 | 実行をやめたいとき | ドレインの上限時間を過ぎたとき、保存に失敗したとき、所有を失ったとき |
| 実行の終わり方 | `Cancelled` で終端になる | 終端にならない。別の Worker が、最後に保存した Checkpoint から続ける |
| 動いている Action | 取り消しを伝え、終わるのを待つ | 取り消しを伝え、後から届いた結果は捨てる |

Checkpoint を一度も保存していない実行は、Action をまだ呼んでいないので、打ち切っても最初から始め直せる（[durability.md](../concepts/durability.md#途中で止まった実行の扱い)）。

### 2 種類の子 Execution

| | 物理子 Execution（Fork） | 子ワークフロー（`workflow.invoke`） |
| --- | --- | --- |
| 作る契機 | Hosted Runtime が Fork を展開するとき | 定義の State が `statevia.action.builtin.workflow.invoke` を呼ぶとき |
| 定義 | 親と同じ定義 | `input.definitionId` で指定した別の定義 |
| 親への戻り | Join が子の完了を待つ | 親は子の終端を待たない（開始直後の状態を返す） |
| UI の見え方 | GET の graph / events で親と合成した論理 1 実行 | 別の Execution |

### Command・Event・Fact

Command は外部からの**要求**、Fact は状態で実際に起きた**結果**、監査イベントは Execution への要求の受理と処理を `event_store` に残した**記録**。キャンセルの要求は Command であり、遷移を確定させる Fact ではない。

| | Command | Fact | 監査イベント | 待機イベント |
| --- | --- | --- | --- | --- |
| 何か | API が受ける要求 | Engine の遷移のキー | `event_store` の行 | Wait を再開させる入力 |
| 値 | Start / Cancel / 待機イベントの配送 / 定義の publish など | `Completed` / `Failed` / `Cancelled` / `Joined` | `WorkflowStarted` / `WorkflowCancelled` / `EventPublished` | 定義の Wait が受け付けるイベント名 |
| 残る場所 | `command_dedup`（冪等キー） | 実行グラフの `fact`、遷移の評価 | `event_store` | 配送すると `EventPublished` が残る |

定義の publish や定期実行の保存など、Execution を動かさない Command は監査イベントを残さない。管理操作としての監査は、監査記録（`audit_records`）に残る。

## 旧語として残る Workflow

以前は実行中のインスタンスも Workflow と呼んでいたが、現在は Execution に統一している（DB は `RenameWorkflowsToExecutions` で移行済み）。次の名前は、保存済みのデータや公開済みの契約と一致させるため、旧語のまま残っている。

| 名前 | 場所 | 意味 |
| --- | --- | --- |
| `WorkflowStarted` / `WorkflowCancelled` | `event_store.type` の値（`EventStoreEventType`） | Execution の開始とキャンセル |
| `workflowId` | `workflow.invoke` Action の output | 起動した子 Execution の ID |
| `WorkflowId` | 過去のマイグレーション | 移行前の列名（履歴なので変えない） |
| `ChildWorkflowRunner` / `ChildWorkflowRequest` / `ChildWorkflowResult` | Service API の内部型 | `workflow.invoke` で子 Execution を起動する処理 |

新しい名前で、実行中のインスタンスを Workflow と呼ぶことはない。
