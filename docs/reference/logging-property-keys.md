# ログキー命名規約

| 項目 | 値 |
| --- | --- |
| 種別 | Reference |
| Version | 1.29 |
| 更新日 | 2027-01-02 |
| 関連 | [logging-operations.md](../specifications/platform/logging-operations.md) |

---

**Version 1.29（2027-01-02）**: 書いた Checkpoint のバイト数のログ（`30045`。キー `CheckpointSeq` / `CheckpointBytes`）を足した。256 KiB 以上なら Information、それより小さければ Debug で出す。

**Version 1.28（2027-01-02）**: テナントが有効でないときに Worker が work item を適用しなかったログを足した。一時停止中なので試行に数えずに保留した（`70025`、Information）、アーカイブ済みなので終えた（`70026`、Warning）、実行かテナントが見つからないので終えた（`70027`、Warning）。キーは既存の `WorkItemId` / `WorkItemKind` / `ExecutionId` / `TenantId` を使う（`70027` は `TenantId` を載せない）。

**Version 1.27（2027-01-01）**: 休止した（待機か Join 待ちだけが残った）実行を Engine から降ろしたログ（`30044`、Information）を足した。動いている実行への待機の再開を適用して work item を終えたログ（`70023`、Information）と、適用する前に実行が降りたか保存できなかったので、試行に数えずに戻したログ（`70024`、Information）も足した。キーは既存の `WorkItemId` / `ExecutionId` / `TenantId` を使う。`30041` は `30044` にまとめ、待機の通知で保存する処理を無くしたので `70407` も廃止した。番号は使い回さない。

**Version 1.26（2027-01-01）**: 投影を保存済みの Checkpoint だけから作るようにし、再開の後の待ちを無くしたので、ログ `30001`・`30011`・`30032`・`70408` を廃止した。`30012` は「物理 Join の完了後に、合流のノードが時間内に閉じなかった」（Warning）だけを表す。`30312` は文面を「合流の断面の記録を飛ばした」に直した（投影は飛ばさないため）。キーは変えていない。

**Version 1.25（2026-12-31）**: 途中で止まった実行を保存したステップから続けるログを足した。開始の work item を取り直して続けた（`30024`、Information）、続けられない実行を終端にした（`30025`、Error。キー `Status` / `FailureCode` / `FailedNodeCount`）、保存済みのステップが無いので引き継ぎを読み飛ばした（`30026`、Information）、再開が適用済みだったので続きから進めた（`30042`、Information）、ステップを保存する前に実行が終端になっていたので Engine から降ろした（`30043`、Information）、合流を処理している Fork の展開の通知が復元でもう一度届いたので展開しなかった（`70416`、Debug。キー `NodeId`）、Checkpoint の形式の版が新しいので work item を戻した（`70022`、Warning）。古い断面を保存しなかったログ（`30015`）のキーを `StoredCheckpointSeq` / `IncomingCheckpointSeq` に変えた。`30027` とキー `InterruptedNodeCount` / `GraphReadable` を廃止した。番号は使い回さない。

**Version 1.24（2026-12-31）**: 期限切れの冪等キーの記録の削除のログを足した。1 回の削除に失敗した（`70601`、Error）、消した（`70602`、Information。キー `Count`）。

**Version 1.23（2026-12-31）**: 集合配送のログに、`event.publish` の再発行で同じ冪等キーの配送を受け付け済みなので何も投入しなかった（`30503`、Information）を足した。

**Version 1.22（2026-12-30）**: Module の読込のログを `module.yaml` に合わせて変えた。Service API に、`module.yaml` の違反（`60014` Module、`60015` Action）と起動口を使えない（`60016`）を足し、`60005`・`60006`・`60008`・`60010`・`60011`・`60102`・`60202`・`60302`・`60403` を廃止した。Action Host は `62001`・`62002`・`62004`・`62005` の文言を変え、`62006` を足し、`62102` を廃止した。キー `EntryAssemblyPath` を `ModuleDirectory`（Module ディレクトリの絶対パス）に変え、`Location`（`module.yaml` のキーの位置）と `Detail`（直し方。値は含まない）を足した。

**Version 1.21（2026-12-27）**: Engine のログを足した。`no-redeliver` の Action の結果が分からないので、呼び直さずに失敗にした（`50023`、Error。キー `NodeId` / `DeliveryCount`）、Host の都合で実行を打ち切った（`50024`、Information）、実行が休止した（`50025`、Information）。該当する遷移が無いログ（`50013`）を Warning から Error に変えた。このとき、実行は Failed になる。

**Version 1.20（2026-12-27）**: ステップの保存に失敗したときのログを足した。間隔を空けてやり直す（`70413`、Warning。キー `Attempt` / `DelayMs`）、上限に達して Engine を打ち切った（`70414`、Error。キー `Attempts`）、投影の更新を積めなかった（`70415`、Warning）、Worker がローカルだけを捨てて lease 切れに任せた（`70021`、Warning）。

**Version 1.19（2026-12-27）**: 子の終わりを待つだけの親を checkpoint から載せ直し、進むものが無いので Engine から降ろしたログ（`30041`、Information）を足した。`50014`（Warning）の文言を「ステップの checkpoint を渡し先が受け取れなかった」に変えた。このとき、次の Action は呼ばない。キーは既存の `ExecutionId` を使う。

**Version 1.18（2026-12-27）**: `FailureCode` に `execution.value.too_deep`（値が深すぎて、実行の記録に残せない）が入ることがある。キーは変わらない。

**Version 1.17（2026-12-21）**: 投影の更新が Engine を降ろさなくなり、待機の Checkpoint の保存を 1 つの操作にまとめたので、ログ `30007`・`30020` を廃止した。番号は使い回さない。合流の失敗と Fork の展開の上限で、checkpoint を消す前のグラフの反映に失敗したログ（`30039`、Error）と、適用した再開が保存されていないのでやり直すログ（`30040`、Warning）を足した。キーは既存の `ExecutionId`・`NodeId` を使う。

**Version 1.16（2026-12-21）**: 前の所有が残した古い Engine を降ろしたログ（`30037`、Warning）と、合流を処理している Fork の展開の通知がもう一度届いたので保存しなかったログ（`30038`、Information）と、長く残った Engine を定期の掃除で降ろせなかったログ（`70020`、Warning）を足した。キーは既存の `ExecutionId`・`NodeId` を使う。

**Version 1.15（2026-12-20）**: 所有を手放した後に Engine が終端に着いていたので、終端を書かずに Engine から降ろしたログ（`30034`、Warning）と、取り消しに応じない Action が残ったまま終端を記録したログ（`30035`、Warning）、待機の保存の間に同じ Worker が所有を取り直したので Engine を残したログ（`30036`、Information）を足した。キーは既存の `ExecutionId`・`ElapsedMs`・`NodeId` を使う。`30017` は、終端の実行のグラフを書いたときにも出る。

**Version 1.14（2026-12-20）**: 投影の再試行と退避をやめたので、ログ `70401`・`70403` を廃止し、`70404` を「投影の更新に失敗した」（Error）に変えた。追いつきのログ（`70411` 積んだ件数、Information / `70412` 失敗、Error）と、Engine から作った古いグラフを書かなかったログ（`30032`、Information）と、保存の後の投影を、取り消されたので積まなかったログ（`30033`、Information。グラフは追いつきが直す）を足した。`30017` は「保存済みの Checkpoint からグラフを反映した」（Debug）に変えた。

**Version 1.13（2026-12-18）**: 投影キューの投影の更新が、所有を失っていたので書かずに終えたログ（`70408`、Warning）と、Worker が所有を取る前に例外になった work item を試行回数に数えずに戻したログ（`70019`、Warning）を足す。キーは既存の `ExecutionId` を使う。所有の喪失のログ（`70016`）は、Engine に載っている実行の Cancel で所有が無いときと、終端を書く前の確かめで所有を失っていたときにも出る。

**Version 1.12（2026-12-16）**: 待機の保存の前に実行の終端がコミットされていたので、checkpoint を保存せずに Engine から降ろしたログ（`30031`、Information）を足す。キーは既存の `ExecutionId` / `NodeId` を使う。

**Version 1.11（2026-12-16）**: 開始前と判定した Cancel が、書き込みの直前に確かめ直すと開始前でなくなっていたので、開始前の終端として書かなかったログ（`30030`、Information）を足す。キーは既存の `ExecutionId` を使う。所有の喪失のログ（`70016`）は、失敗を記録するときと、処理中の実行をキャンセルするときにも出る。

**Version 1.10（2026-12-14）**: 同じプロセスのほかの並列の処理枠が同じ実行を処理中なので、Worker が work item を試行回数に数えずに戻したログ（`70017`、Information）と、そのとき戻せなかったログ（`70018`、Warning）を足す。キーは既存の `WorkItemId` / `ExecutionId` を使う。

**Version 1.9（2026-12-13）**: Worker が実行の記録を書く前に所有を失っていたと分かり、書かずに手放したログ（`70016`）を足す。キーは既存の `WorkItemId` / `ExecutionId` を使う。

**Version 1.8（2026-12-11）**: Worker のドレインのログ（`70011`〜`70014`）と、終端になった実行への 2 回目のキャンセルを読み飛ばしたログ（`70015`）を足す。キー `InFlightCount` / `DrainTimeoutMs` / `AbandonedCount` / `ExecutionIds` を足す。

**Version 1.7（2026-12-10）**: HTTP の再開・イベント送信を受け付けたログ（`30028`）と、Worker が照合の外れた `Resume` を何もせずに終えたログ（`30029`）を足す。キー `NodeId` / `EventName` / `SkipReason` を足す。

**Version 1.6（2026-12-09）**: プロセスの停止で中断した実行を `Failed` にしたログ（`30027`、Warning）と、キー `InterruptedNodeCount` / `GraphReadable` を足す。`StateName` と `FailureCode` をこのログでも使う。

**Version 1.5（2026-12-08）**: テナント上限による作成の拒否のログ（`10102`、Warning）と、キー `LimitKey` / `Limit` を足す。`ActorPrincipalId` をこのログでも使う。

**Version 1.4（2026-12-06）**: 領域「テナント上限のスナップショット」（`70501`–`70599`、`TenantLimitSnapshotLogMessages`）を足す。上書きの再読込の失敗だけを記録し、成功と上書きの値は記録しない。

**Version 1.3（2026-11-29）**: Engine の状態失敗ログ（`50008`）のキー `FailureCode` / `InnerErrorTypes` / `StackTrace` を足す。このログは例外の本文を書かず、例外インスタンスもロガーへ渡さない。

**Version 1.2（2026-11-23）**: 領域「集合配送」（`30501`–`30599`、`EventIngressLogMessages`）を足す。範囲の外の購読を除いた件数と、`event.publish` の開始者が無効なことを記録する。

**Version 1.1（2026-10-25）**: EventId を5桁（層・領域・連番）で割り当て、コードの番号を本表へ移す。採番を検査するテストを足す。新規ログの重大度の選び方を追加する。

コントリビュータと運用者向けの辞書。出力契約の正本は [logging-operations.md](../specifications/platform/logging-operations.md)。

## 目的

Service API / Worker / Application / Engine の構造化ログで、同じ概念に同じキー名を使う。運用者が ingest 時に `TenantId` を保管キーへ写すときも、本辞書のキー名を正とする。stdout の行は調査用であり、監査の正本は `event_store` である。

## 出力手段（必須）

- **`ILogger.LogInformation` / `LogWarning` / `LogError` 等を直接呼ばない。**
- `[LoggerMessage]`（ソース生成）の partial メソッド経由で出す（例: `ExecutionServiceLogMessages`、`ForkExpansionLogMessages`）。
- 新規カテゴリは `*LogMessages.cs` にまとめ、EventId は次節に従う。

## EventId

`[LoggerMessage]` の EventId は `int` である。logging overlay の JsonConsole は、この整数だけを `"EventId"` に書く。英字のコードはこのフィールドに出ない。

Id は `10000` 以上 `99999` 以下の5桁とする。左からの意味は次のとおり。

| 位置 | 名前 | 範囲 | 意味 |
| --- | --- | --- | --- |
| 1桁目 | 層 | 1–9 | その行をどの境界の言葉で読むか |
| 2–3桁目 | 領域 | 00–99 | 層の中の機能。新しい機能は新しい領域にする |
| 4–5桁目 | 連番 | 01–99 | 領域内の出来事。桁そのものに意味は持たせない |

`00` は領域の代表として空け、出来事は `01` から振る。リポジトリ全体で整数は一つにする。欠番と、表から外した旧番号は再利用しない。連番が 80 に達したら、次の出来事は新しい領域へ置く。6桁にはしない。番号だけを移すとき、Message の文言は維持する。

コードの番号は本表のとおりである。Version 1.1 より前の4桁以下の番号は使わない。旧番号でログを絞り込んでいたクエリは、本表の帯へ置き換える。採番の重複、5桁の範囲、下2桁 `00` の禁止、領域表の帯からの逸脱は、`dotnet/tests/Statevia.Architecture.Tests` の `LoggerMessageEventIdTests` が検出する。新しい領域を使うときは、先に本表へ行を足す。

| 1桁目 | 層 | 読むときの境界 |
| --- | --- | --- |
| 1 | ホスト入出力 | HTTP、未処理例外、起動、ログインロック |
| 3 | テナント業務 | 実行、Fork、定義コンパイル、テナント管理、Project メンバー |
| 5 | Engine | `ExecutionId` で追う行。Engine にテナント概念は足さない |
| 6 | Module と隔離実行 | 読込、署名、供給元、Action Host、Docker sandbox |
| 7 | 周期 Runtime | worker、待機、リース回復、スケジュールループ、投影キュー |

2、4、8、9 は空いている。3桁目だけを小分類にしない。2–3桁目をまとめて領域番号にする。表に無い領域番号は、新規機能が使う。

連番は、領域の行に書いた型の順で、各型の `[LoggerMessage]` の出現順に `01` から振る。

| 領域 | 帯 | 型（この順で連番） |
| --- | --- | --- |
| HTTP | `10001`–`10099` | `RequestLoggingLogMessages` |
| API 例外 | `10101`–`10199` | `ApiExceptionFilterLogMessages` |
| Trace | `10201`–`10299` | `TraceContextEnrichmentLogMessages` |
| テナント起動 | `10301`–`10399` | `TenantBootstrapLogMessages` |
| ログインロック | `11001`–`11099` | `LoginFailureLockStoreLogMessages`、`LoginFailureLockPurgeHostedServiceLogMessages` |
| 開発用通知 | `12001`–`12099` | `DevelopmentNotificationLogMessages` |
| 実行ライフサイクル | `30001`–`30099` | `ExecutionServiceLogMessages` |
| スケジュール実行 | `30101`–`30199` | `ExecutionScheduleDispatchLogMessages` |
| システムスケジュール | `30201`–`30299` | `SystemScheduleEnsureLogMessages` |
| Fork 展開 | `30301`–`30399` | `ForkExpansionLogMessages` |
| 定義コンパイル | `30401`–`30499` | `DefinitionCompilerLogMessages` |
| 集合配送 | `30501`–`30599` | `EventIngressLogMessages` |
| テナント管理 | `31001`–`31099` | `TenantAdministrationLogMessages` |
| Project メンバー | `31101`–`31199` | `ProjectMemberLogMessages` |
| 実行エンジン | `50001`–`50099` | `ExecutionEngine.LogMessages` |
| EventProvider | `50101`–`50199` | `EventProvider.LogMessages` |
| Module 読込 | `60001`–`60099` | `ModuleHost` |
| ファイル供給 | `60101`–`60199` | `FilesystemModuleSource` |
| OCI 供給 | `60201`–`60299` | `OciModuleSource` |
| S3 供給 | `60301`–`60399` | `S3ModuleSource` |
| Git 供給 | `60401`–`60499` | `GitModuleSource` |
| Git HTTP 取得 | `60501`–`60599` | `HttpGitArtifactFetcher` |
| OCI 取得 | `60601`–`60699` | `OrasOciArtifactFetcher` |
| S3 取得 | `60701`–`60799` | `AwsS3ArtifactFetcher` |
| 供給の合成 | `60801`–`60899` | `CompositeModuleSource` |
| Module 署名 | `60901`–`60999` | `ModuleSignatureVerifier` |
| Modules パス | `61001`–`61099` | `ResolvedModulePathProvider` |
| Action Host 読込 | `62001`–`62099` | `ActionHostModuleLoader` |
| Action Host 探索 | `62101`–`62199` | `FilesystemModuleDiscoverer` |
| Action Host 実行 | `62201`–`62299` | `ActionHostExecutor` |
| Docker sandbox | `63001`–`63099` | `DockerSandboxRuntimeLog` |
| Module 変更検知 | `64001`–`64099` | `ModuleLoadHostedService` |
| work item worker | `70001`–`70099` | `ExecutionWorkItemWorkerLogMessages` |
| Delay 待機 | `70101`–`70199` | `DelayWaitSchedulerLogMessages` |
| ownership recovery | `70201`–`70299` | `ExecutionOwnershipRecoveryLogMessages` |
| スケジュールループ | `70301`–`70399` | `ExecutionScheduleDispatcherLogMessages` |
| 実行投影キュー、Engine の通知ハンドラの登録役、投影の追いつき | `70401`–`70499` | `ExecutionProjectionUpdateQueueLogMessages`、`EngineHandlerRegistrationLogMessages`、`ExecutionProjectionCatchUpLogMessages` |
| テナント上限のスナップショット | `70501`–`70599` | `TenantLimitSnapshotLogMessages` |
| 期限切れの冪等キーの記録の削除 | `70601`–`70699` | `CommandDedupPurgeLogMessages` |

## 新規ログの重大度

新しい `[LoggerMessage]` のレベルは次で選ぶ。HTTP の 4xx 完了は Information のままである。ログインのパスワード誤りごとに `Username` は出さない。ロックのストア書き込み失敗は Error のままである。

| 内容 | レベル |
| --- | --- |
| 正常なライフサイクル、協調 Cancel、HTTP の 4xx 完了 | Information |
| 続行できる再試行、設定の既定値適用、ログインロックへの到達 | Warning |
| 運用者が見る想定外、`Fact=Failed` の実行終端、ログインロックのストア障害 | Error |

`serializable_persist_retry` は現在 Information である。再試行の行に合わせる変更は、番号の移行とは別にする。ログインロックへの到達は、現在はログを出していない。

## Message テンプレート（Service API）

- **ラベル**（`=` の左）: **PascalCase**（例: `TraceId`, `TenantId`）
- **プレースホルダと引数名**（`{…}` 内および partial メソッド引数）: **camelCase**（例: `{traceId}`, 引数 `traceId`）

例: `TraceId={traceId} TenantId={tenantId}`

## 標準キー一覧

| 概念 | ラベル（PascalCase） | 主な出力箇所 | 備考 |
|------|----------------------|--------------|------|
| 相関 ID | `TraceId` | API / Engine | `traceparent` / `X-Trace-Id` から解決 |
| テナント | `TenantId` | API / Worker / Application | 解決済み `tenants.tenant_id`（UUID）。未解決パスでは欠落。Org 写像の入力。`TenantKey` は使わない |
| ワークフロー ID | `ExecutionId` | API enrich / 実行系 / Engine | route `{id}` 由来（display ID の場合あり） |
| 親ワークフロー ID | `ParentExecutionId` | Fork 展開 | 物理子展開時の親 |
| Fork ノード ID | `ForkNodeId` | Fork 展開 | 親実行グラフ上の Fork 到達インスタンス |
| 状態名 | `StateName` | Engine / Application | State 実行ログ・Warning |
| 定義名 | `DefinitionName` | Engine | 実行開始・完了・実行終端 Cancel・Cancel 次遷移抑制 |
| 状態事実 | `Fact` | Engine | 状態完了・実行終端 Cancel・Cancel 次遷移抑制 |
| 定義 ID | `DefinitionId` | API enrich | route `{id}` 由来（display ID の場合あり） |
| グラフ定義 ID | `GraphDefinitionId` | API enrich | route `{graphId}` |
| HTTP メソッド | `Method` | API | - |
| パス | `Path` | API | クエリなし |
| クエリ | `Query` / `QueryForLog` | API | マスク後 |
| ステータス | `StatusCode` | API | - |
| 経過時間 | `ElapsedMs` | API / Engine / Worker watchdog / Worker のドレイン | ミリ秒。ドレインの終了（`70012`）では、停止の合図から処理中の work item が全部終わるまで |
| ライフサイクルスロット | `ActiveLifecycleSlots` | Worker | 使用中の Start / Resume スロット数 |
| 同時処理上限 | `MaxConcurrency` | Worker | `Statevia:Runtime:Worker:MaxConcurrency` |
| 処理中の件数 | `InFlightCount` | Worker | ドレインの開始（`70011`）。停止の合図の時点で処理中の work item の件数 |
| ドレインの上限時間 | `DrainTimeoutMs` | Worker | 同じログ（`70011`）。ミリ秒。`Statevia:Runtime:Worker:DrainTimeout` |
| 打ち切った件数 | `AbandonedCount` | Worker | ドレインの上限時間切れ（`70013`）。打ち切って手放す実行の件数 |
| 打ち切った実行 | `ExecutionIds` | Worker | 同じログ（`70013`）。実行の UUID をカンマ区切りで並べる。`MaxConcurrency` の上限（64）を超えない |
| work item ID | `WorkItemId` | Worker | 恒久失敗・lease 喪失・ドレインで手放せなかったとき（`70014`）・所有の喪失（`70016`）・同じ実行を処理中で戻したとき（`70017`）・そのとき戻せなかったとき（`70018`）・所有を取る前の例外で戻したとき（`70019`）・動いている実行への再開を終えたとき（`70023`）・戻したとき（`70024`）・テナントが有効でないので適用しなかったとき（`70025`〜`70027`） |
| work item 種別 | `WorkItemKind` | Worker | Start / Resume / Cancel |
| 恒久失敗理由 | `FailureReason` | Worker | `restore_invalid` / `definition_version_missing` / `max_attempts`。YAML 全文は出さない |
| 例外型 | `ExceptionType` / `ErrorType` | API / Engine | Engine の状態失敗では完全修飾名 |
| 内側の例外型 | `InnerErrorTypes` | Engine | 状態失敗。`InnerException` をたどった完全修飾名をカンマ区切り。無ければ空 |
| スタックトレース | `StackTrace` | Engine | 状態失敗。外側と内側のスタックを型名の見出しつきで連ねる。例外の本文は含めない |
| ノード失敗コード | `FailureCode` | Engine / Application | 状態失敗。Node に残した公開コード（`action.*`、続けられない実行は `execution.restore_failed` / `execution.restore_limit_exceeded`、深すぎる値は `execution.value.too_deep`）。HTTP の `error.code` とは別 |
| 失敗理由を残したノード数 | `FailedNodeCount` | Application（Worker） | 続けられない実行を終端にしたログ（`30025`）。途中のノードが無かったときと、`Cancelled` にしたときは 0 |
| 保存済みの連番 | `StoredCheckpointSeq` | Application（Worker） | 古い断面を保存しなかったログ（`30015`）。DB にある Checkpoint の連番 |
| 保存しようとした連番 | `IncomingCheckpointSeq` | Application（Worker） | 同じログ（`30015`）。保存しなかった断面の連番 |
| 書いた Checkpoint の連番 | `CheckpointSeq` | Application（Worker） | 書いた Checkpoint の大きさのログ（`30045`） |
| Checkpoint のバイト数 | `CheckpointBytes` | Application（Worker） | 同じログ（`30045`）。Checkpoint の JSON を UTF-8 で数えた大きさ。中身は出さない。256 KiB（262144）以上なら Information、それより小さければ Debug。コミットの前に出るので、保存をやり直すと同じ連番で 2 回出ることがある |
| 待機のノード ID | `NodeId` | Application | 再開を受け付けたログ（`30028`）と、照合の外れた `Resume` を終えたログ（`30029`）。work item が指した待機のノード |
| 配送回数 | `DeliveryCount` | Engine | 結果が分からない Action を呼び直さずに失敗にしたログ（`50023`）。同じ Action を呼ぶと決めた回数（1 始まり） |
| イベント名 | `EventName` | Application | 同じログ（`30028` / `30029`）。再開のイベント名。利用者が定義した名前で、値は機密ではない |
| 照合が外れた理由 | `SkipReason` | Application（Worker） | 照合の外れた `Resume` を適用しなかったログ（`30029`）。待機を閉じたステップの保存がまだなら、続けて `70024` を出して取り直す。`WaitNotActive`（待機が無い・解消済み）/ `EventNotAllowed` |
| 操作主体 Principal | `ActorPrincipalId` | 管理者パスワード更新、Project メンバー変更、テナント上限による作成の拒否 | 監査。平文・ハッシュは出さない |
| 操作対象ユーザー | `TargetUserId` | 管理者パスワード更新 | `users.user_id` |
| 操作対象 Principal | `TargetPrincipalId` | Project メンバー変更 | `principals.principal_id`。シークレットは出さない |
| Project | `ProjectId` | Project メンバー変更 | `projects.project_id` |
| テナント上限のキー | `LimitKey` | テナント上限による作成の拒否 | 達した上限のキー（`tenant.projects` など）。HTTP の `error.details.limitKey` と同じ値 |
| テナント上限の実効値 | `Limit` | テナント上限による作成の拒否 | そのテナントの上限の件数。いまの件数は出さない |
| テナントキー | `TenantKey` | ログイン失敗ロック | JWT 前の外部キー。パスワードは出さない |
| ユーザー名 | `Username` | ログイン失敗ロック | ロック主体。パスワード・ハッシュは出さない |
| 停滞実行件数 | `StuckExecutionCount` | スケジュール点検 | Running かつ待機なしで、実効 Action タイムアウト以上更新が無い件数 |
| 失敗スケジュール件数 | `FailedScheduleRunCount` | スケジュール点検 | 直前の点検以降に失敗したテナントスケジュール枠の件数 |

## Engine

Engine（`ExecutionEngine.LogMessages`）はラベル・プレースホルダ・引数を **PascalCase**（`ExecutionId={ExecutionId}`）で維持する。

## 補足

- ログ基盤側でキーを小文字化する運用は許容する。
