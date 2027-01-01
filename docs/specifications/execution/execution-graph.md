# ExecutionGraph 現行仕様

| 項目 | 値 |
| --- | --- |
| 種別 | Specification |
| Version | 1.12 |
| 更新日 | 2027-01-01 |
| 関連 | [api-http.md](../api-http.md), [concepts/execution-model.md](../../concepts/execution-model.md), [fork-join.md](fork-join.md) |

---

**Version 1.12（2027-01-01）**: **破壊的変更。** ノードの `attempt` を `occurrence` に改名した（§4）。再試行の回数と取り違えないため。値と意味は変わらない。旧名は併記しない。改名の前に保存したグラフは変換せず、`attempt` のまま返す。

**Version 1.11（2026-12-31）**: 公開コード `execution.interrupted` を無くし、`execution.restore_failed` と `execution.restore_limit_exceeded` を足した（§4.1）。

**Version 1.10（2026-12-31）**: 公開コードに `action.outcome_unknown`（結果不明）を足した（§4.1）。

**Version 1.9（2026-12-28）**: 深すぎる `input` の失敗だけで同じ状態へ戻る定義は、2 回目の失敗で実行を `Failed` にすると決めた（§4.2）。

**Version 1.8（2026-12-27）**: 公開コードに `execution.value.too_deep`（値のネストが深すぎて、実行の記録に残せない）を足した。`input` / `output` / `vars` の深さの上限を 58 段と決めた（§4.2）。

**Version 1.7（2026-12-20）**: `conditionRouting` を checkpoint にも保存するようにした。これまでは、待機から再開した後のグラフで、再開より前のノードの `conditionRouting` が `null` になっていた。

**Version 1.6（2026-12-16）**: `attempt` の説明を、実装に合わせて State ごとの通算の回数に直した。値は変わらない。

**Version 1.5（2026-12-09）**: 公開コードに `execution.interrupted`（実行を動かしていたプロセスが止まり、続きから再開できなかった）を足した。Action の失敗ではないコードがあることに合わせて、§4.1 の補足を直した。

## Normative 要約

- **MUST**: JSON キーは **camelCase** とする。
- **MUST**: 実行グラフの `edges[*].from` / `to` は**実行ノード ID**（`nodes[*].nodeId`）を指す（定義 YAML の `name` / Graph Def の `nodeName` とは別）。
- **MUST**: HTTP GET graph の正本は DB projection と整合させる（in-process export はデバッグ用途）。
- **MUST**: Hosted で物理 Fork がある親の `GET …/graph` は、永続生グラフを **GET 時に論理 Fork/Join へ合成**して返す（UI は分割非認知。[fork-join.md](fork-join.md)）。
- **MUST**: `Failed` のノードの失敗理由は `failure`（公開コードと許可引数）だけで表し、例外本文や内部の英文を含めない（[§4.1](#41-failure-契約nodefailure)）。
- **MUST**: 記録する `input` / `output` / `vars` の深さは 58 段まで。超える値を作ったノードは `Failed` にする（[§4.2](#42-値の深さの上限)）。
- **SHOULD**: `input` / `output` を外部ログへ載せる前に機微 IO 方針に従いマスキングする。

---

## 1. 対象と責務

本書は、`dotnet/core/engine/Statevia.Core.Engine/ExecutionGraph` の**現行実装**が返す JSON 契約を定義する。

- 対象出力: `ExecutionEngine.ExportExecutionGraph(executionId)`
- 用途: 実行可視化、デバッグ、API/UI 連携
- 命名: JSON キーは **camelCase**

---

## 2. 返却の基本挙動

### 2.1 ワークフローが存在する場合

`ExportExecutionGraph(executionId)` は次のトップレベル JSON を返す。

```json
{
  "nodes": [],
  "edges": []
}
```

### 2.2 ワークフローが存在しない場合

`executionId` が見つからない場合は、空オブジェクト文字列を返す。

```json
{}
```

---

## 3. トップレベル構造（存在時）

| キー | 型 | 説明 |
| --- | --- | --- |
| `nodes` | `ExecutionNode[]` | 状態実行ノードの配列 |
| `edges` | `ExecutionEdge[]` | ノード間遷移の配列 |

---

## 4. Node 契約（`ExecutionNode`）

`System.Text.Json` の既定シリアライズにより、C# の `ExecutionNode` は次のキーが出力される（未設定の参照型は `null`、ブールは既定 `false`）。

```json
{
  "nodeId": "a1b2c3d4",
  "nodeName": "Route",
  "nodeType": "Task",
  "startedAt": "2026-04-21T12:00:00.0000000Z",
  "completedAt": "2026-04-21T12:00:01.0000000Z",
  "fact": "Completed",
  "output": {
    "score": 5
  },
  "input": {
    "foo": "bar"
  },
  "occurrence": 1,
  "workerId": "a1b2c3d4",
  "waitKey": null,
  "allowedEvents": null,
  "canceledByExecution": false,
  "conditionRouting": {
    "fact": "Completed",
    "resolution": "default_fallback",
    "matchedCaseIndex": null,
    "caseEvaluations": [],
    "evaluationErrors": []
  }
}
```

| キー | 型 | 必須 | 説明 |
| --- | --- | --- | --- |
| `nodeId` | `string` | 必須 | **ランタイム実行ノード ID**（opaque）。新規採番は `Guid("N")` の先頭 **12** 文字（小文字 Hex）で、同一実行グラフ内の衝突時は再採番する。既存実行・checkpoint に残る **8** 桁 ID はそのまま有効（変換しない）。定義 YAML の `name` / Graph Def の `nodeName`（状態名ベース）とは別物 |
| `nodeName` | `string` | 必須 | ワークフロー定義上の状態名（StateName と同値。旧キー `stateName` は用いない） |
| `nodeType` | `string` | 必須 | ノード種別（例: `Start` / `Task` / `Fork` / `Join` / `Wait` / `End`。既定は `Task`） |
| `startedAt` | `string(date-time)` | 必須 | ノード開始 UTC 時刻 |
| `completedAt` | `string(date-time) \| null` | 任意 | 未完了時は `null` |
| `fact` | `string \| null` | 任意 | 完了時事実（例: `Completed`, `Failed`, `Cancelled`, `Joined`）。`Cancelled` のとき `canceledByExecution` が `true` になる |
| `output` | `any \| null` | 任意 | 状態出力。`object` としてシリアライズ |
| `failure` | `NodeFailure` | 任意 | `fact` が `Failed` のときの失敗理由（[§4.1](#41-failure-契約nodefailure)）。値が無いときはキー自体を出さない（`null` は出さない） |
| `input` | `any \| null` | 任意 | 当該状態実行に渡された入力（説明責任・Join 合成入力の記録に利用） |
| `occurrence` | `number` | 必須 | 同じ実行の中で、この `nodeName` の State に到達した通算の回数（`1` 始まり）。ループなどで同じ State に新たに到達するたびに 1 増える。失敗した Action の再試行の回数ではない |
| `workerId` | `string \| null` | 任意 | ワーカー識別子。現行では未指定時に `nodeId` と同値が入ることがある。親グラフの **合成表示**では、分岐を実行した子グラフの `workerId` を引き継ぐ |
| `waitKey` | `string \| null` | 任意 | 単一イベント Wait の互換キー（`allowedEvents` が 1 件のときそのイベント名。複数イベント時は `null`） |
| `allowedEvents` | `string[] \| null` | 任意 | Wait ノードの許可イベント名一覧（`WaitEventRouteTable` のキー）。非 Wait では `null` |
| `canceledByExecution` | `boolean` | 必須 | 実行全体のキャンセルにより当該ノードがキャンセル扱いになったか |
| `conditionRouting` | `ConditionRoutingDiagnostics \| null` | 任意 | output 条件遷移の診断 |

補足:

- `conditionRouting` は条件遷移を評価したノードで設定される。線形遷移のみでは `null` になり得る。
- `output` / `input` は状態実装・スケジュール経路の値をそのまま保持するため、JSON 型は固定されない。外部ログへ載せる際は機微 IO 方針（`docs/specifications/platform/io-log-masking.md` / `docs/specifications/api-http.md`）に従いマスキング・サイズ制御を行う。

### 4.1 `failure` 契約（`NodeFailure`）

状態の実行が失敗したノード、または実行を動かしていたプロセスが止まって中断したノードに残す、利用者向けの失敗理由である。公開コードと許可引数の組で、例外の本文・内部の英文・Action の出力は含めない。

```json
{
  "fact": "Failed",
  "failure": {
    "code": "action.binding.unavailable",
    "arguments": {
      "slot": "pageSize",
      "bindingName": "order-page-size"
    }
  }
}
```

| キー | 型 | 必須 | 説明 |
| --- | --- | --- | --- |
| `code` | `string` | 必須 | 公開コード。下の表で閉じる |
| `arguments` | `object<string, string>` | 必須 | 公開コードごとに許可したキーだけを持つ。無ければ空オブジェクト |

公開コード:

| 公開コード | 意味 | 許可引数 |
| --- | --- | --- |
| `action.binding.rejected` | アクションバインディングを参照する状態を、バインディングを解決できない経路（InProcess）で実行しようとした | なし |
| `action.binding.unavailable` | アクションバインディングの参照を解決できない（未定義・許可されていない・復元できない） | `slot`, `bindingName`（解決側が分けて渡したときだけ） |
| `action.host.not_configured` | Action Host が構成されていない | なし |
| `action.host.busy` | Action Host の空きを期限までに得られなかった | なし |
| `action.host.unavailable` | Action Host に接続できない | なし |
| `action.timeout` | アクションの実行が時間切れになった | なし |
| `action.not_found` | アクションが見つからない、または実行テナントから見えない | なし |
| `action.sandbox.not_configured` | サンドボックスのランタイムが構成されていない | なし |
| `action.outcome_unknown` | 結果不明。`no-redeliver` の Action を呼んだ後、結果を保存する前にプロセスが止まり、成功したか失敗したかが分からない。Action は呼び直さず、`on.Failed` へも進まない（[execution-guarantees.md](../actions/execution-guarantees.md)） | なし |
| `action.failed` | 上記以外の Action の失敗（モジュールの任意コード、捕捉した一般例外を含む） | なし |
| `execution.restore_failed` | 実行の記録から続けられなかった（記録が壊れている、形式の版が古い、開始したときの定義と合わない、定義の版を戻せない）。途中だったノードに付く。Action の失敗ではなく、Action は成功していたかもしれない。`completedAt` は続けられないと判定した時刻（[durability.md の「続けられない実行の扱い」](../../concepts/durability.md#続けられない実行の扱い)） | なし |
| `execution.restore_limit_exceeded` | 復元しても進まないことが続いたか、処理の失敗が上限の回数に達したので、続けるのをやめた。Action が Worker のプロセスごと落とすときなど。付くノードと `completedAt` は `execution.restore_failed` と同じ | なし |
| `execution.value.too_deep` | `input` / `output` / `vars` の値のネストが深すぎて、実行の記録に残せない（[§4.2](#42-値の深さの上限)） | なし |

許可引数:

| キー | 意味 | 値の規則 |
| --- | --- | --- |
| `slot` | 定義上のバインディングスロット名 | 英字始まりの識別子、64 文字以内 |
| `bindingName` | テナント側のアクションバインディング参照名（値ではない） | 英字始まりの識別子、64 文字以内 |

補足:

- `action.*` は Action の実行結果から写すコード、`execution.*` は Action の結果によらず実行を動かす側の事情で付けるコードである。Action の実行で一覧に無い内部の失敗は、すべて引数なしの `action.failed` になる。クライアントは一覧に無いコードを受け取っても汎用の失敗として扱う（将来コードが増えることがある）。
- 引数の値が規則を満たさないとき、または公開コードに許可されないキーのときは、その引数だけを捨てる。
- `failure` が無い `Failed` のノード（本機能より前に保存された実行グラフ）は、理由不明として扱う。
- 並列分岐の子が失敗したとき、親の Fork / Join のノードには `failure` を載せない。理由は合成して返る子のノードの `failure` で見る。
- 公開コードは HTTP エラーレスポンスの `error.code`（[api-http.md](../api-http.md)）とは別の一覧である。

### 4.2 値の深さの上限

実行グラフと Checkpoint に残す `input` / `output` / `vars` は、値の深さを **58 段**までにする。深さは、値の中のオブジェクトと配列のネストの段数で、スカラーは 0 段、`{ "a": { "b": 1 } }` は 2 段と数える。記録の JSON は 64 段までしか読み書きできず、記録が値を最大 6 段の中に包むためである。

Engine は値を受け取った時点で検査し、超えたノードを `fact: Failed`、`failure.code: execution.value.too_deep` にする。深すぎる値はノードに残さない。

| 超えた値 | 失敗になるノード | Action |
| --- | --- | --- |
| 状態の `input` | その状態 | 動かさない |
| 状態の `output`、または `vars` の代入先のパスの段数と `output` の深さの合計 | その状態 | 1 回動いた後に失敗にする |
| Join の `input`（枝の output を枝の名前で 1 段包む）、または Join の `output` の代入先のパスとの合計 | Join | なし |
| Fork の分岐先の `input` | 分岐先の先頭の状態。どの枝も始めない | 動かさない |

- 失敗の後は、ほかの失敗と同じく `on.Failed` / `error` を辿る。遷移が無ければ実行を `Failed` にする（[fsm.md](fsm.md)「失敗事実と on.Failed」）。
- 状態の `input` が深すぎる失敗だけで同じ状態へ戻る定義（`on.Failed` の循環）は、間で Action が動かず結果が変わらないので、2 回目の失敗で実行を `Failed` にする。
- Fork の分岐先の `input` だけは、分岐先の `on.Failed` / `error` を辿らず、実行を `Failed` にする。Hosted では枝が別の実行になり、書けない値を渡せないためで、Engine 単体でも同じにする。
- `output` で失敗になった Action は外部への副作用を終えていることがある。`on.Failed` でやり直す定義は、Action を冪等にする。
- 定義の `output` のパスだけで 58 段を超えるものは、定義の検証で拒否する（[definition.md](../definition.md) §1.6「`output` フィールド」）。

---

## 5. Edge 契約（`ExecutionEdge`）

JSON プロパティ名は **camelCase** のため、C# の `From` / `To` は **`from` / `to`** として出力される。値はいずれも **`nodes[*].nodeId`（ランタイム実行ノード ID）** を指す。

```json
{
  "from": "a1b2c3d4e5f6",
  "to": "f0e1d2c3b4a5",
  "type": 0
}
```

| キー | 型 | 必須 | 説明 |
| --- | --- | --- | --- |
| `from` | `string` | 必須 | 遷移元の実行ノード ID（`nodeId`） |
| `to` | `string` | 必須 | 遷移先の実行ノード ID（`nodeId`） |
| `type` | `number` | 必須 | `EdgeType` 列挙値（数値） |

`type` の値は次の対応:

- `0`: `Next`
- `1`: `Fork`
- `2`: `Join`
- `3`: `Resume`
- `4`: `Cancel`

注: 現行実装は `JsonStringEnumConverter` を使っていないため、`type` は文字列ではなく数値で出力される。

`Join`（`2`）では、複数の合流元ノードから同一の Join 合成ノードへ **`from` が異なる辺が複数本** 立つことがある（合流の可視化用）。

---

## 6. `conditionRouting` 契約

`conditionRouting` は `ConditionRoutingDiagnostics` の JSON 表現。

```json
{
  "fact": "Completed",
  "resolution": "default_fallback",
  "matchedCaseIndex": null,
  "caseEvaluations": [
    {
      "caseIndex": 0,
      "declarationIndex": 0,
      "order": 10,
      "matched": false,
      "reasonCode": "condition_false",
      "reasonDetail": null
    }
  ],
  "evaluationErrors": []
}
```

| キー | 型 | 必須 | 説明 |
| --- | --- | --- | --- |
| `fact` | `string` | 必須 | 評価した事実名 |
| `resolution` | `string` | 必須 | 解決種別 |
| `matchedCaseIndex` | `number \| null` | 任意 | 一致 case index |
| `caseEvaluations` | `ConditionCaseEvaluationRecord[]` | 必須 | 各 case の評価結果 |
| `evaluationErrors` | `string[]` | 必須 | 評価エラー/警告メッセージ |

`resolution` は次のいずれか:

- `linear`
- `matched_case`
- `default_fallback`
- `no_transition`

### 6.1 `caseEvaluations[*]` 契約

| キー | 型 | 必須 | 説明 |
| --- | --- | --- | --- |
| `caseIndex` | `number` | 必須 | `cases` 配列上の index（0 始まり） |
| `declarationIndex` | `number` | 必須 | 定義上の宣言順 |
| `order` | `number \| null` | 任意 | case の `order` |
| `matched` | `boolean` | 必須 | 条件一致したかどうか |
| `reasonCode` | `string \| null` | 任意 | 不一致理由コード |
| `reasonDetail` | `string \| null` | 任意 | 補足メッセージ |

`reasonCode` は実装上、`condition_false` / `path_not_found` / `compare_unsupported` などを返す場合がある。

---

## 7. API/UI 境界

- `GET /v1/executions/{id}/graph` の本文は、本書の **`nodes` / `edges` 構造**を返す（キー名・意味はエンジン `ExportJson` と一致）。
- 永続は `execution_graph_snapshots` の生グラフ。Hosted の親 execution で物理子がある場合、応答は **GET 時合成**後の論理 Fork/Join グラフになる（合成規則・Join 辺の `nodeId` 固定は [fork-join.md](fork-join.md)）。
- API は実行グラフの `conditionRouting` と `failure` を透過的に返却する。
- UI は `failure.code` を i18n 辞書の文にし、コードを併記する。一覧に無いコードは汎用の文にする。
- UI は `conditionRouting` を再評価しない（表示専用データとして扱う）。物理子や `execution_branches` を意識しない。
- UI が定義グラフ（`GET /v1/graphs/{graphId}`）と合成するときは、**実行ノードの `nodeId` と定義ノードの `nodeName`（状態名）が一致しない**前提で、実行側の `nodeName` やエッジの `from`/`to` を用いて対応付ける（`nodejs/studio/features/executions/lib/mergeGraph.ts`）。
- Studio の実行キャンバスは、同一 `nodeName` の訪問が複数あっても定義上の 1 ノードに合成する。色に使う代表は待機中を優先する。ノード詳細は、その状態の訪問を `occurrence` の昇順で辿れる。ノード一覧は状態名で 1 行にまとめ、状態が 21 件以上のときは 20 件ずつページを切る。再開は詳細で選んでいる訪問の `nodeId` を送る。選んでいた訪問がグラフから消えたときは、同じ状態が残っていればいちばん新しい訪問へ移し、残っていなければ選択を外す。

詳細は `docs/specifications/api-http.md` を参照。
