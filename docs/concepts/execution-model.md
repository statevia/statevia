# 実行モデル

| 項目 | 値 |
| --- | --- |
| 種別 | Concept |
| Version | 1.3 |
| 更新日 | 2027-01-01 |
| 関連 | [../specifications/execution/](../specifications/execution/), [../specifications/execution/fork-join.md](../specifications/execution/fork-join.md) |

---

1 回の **Execution** は、定義版に従って進む状態機械のインスタンスです。外部から見ると「開始 → 進行 → 完了／失敗／キャンセル」というライフサイクルですが、内部ではイベント駆動の reducer がグラフ上のノード状態を更新し続けます。

## 章立て: 実行が進む流れ

### 1. 開始（Start）

クライアントが Command として実行開始を要求します。API は検証のうえ Engine を起動し、永続化（executions、スナップショット、カーソル、event_store 等）を同一トランザクションで行います。

### 2. 状態のスケジュールと事実

各 **State**（または制御ノード）はスケジュールされ、Action 実行や Wait が発生します。完了・失敗・キャンセル・合流などの**事実（Fact）**が記録され、次の遷移が決まります。

### 3. FSM と Command

遷移は `(状態, 事実) → 結果` として評価されます。Start や Cancel などの Command は API が受ける要求で、遷移を直接起こしません。Execution への Command を適用すると、監査イベントが `event_store` に残ります。

### 4. Fork / Join

並列分岐と合流は**制御ノード**としてグラフに表現されます。Join は依存する分岐の完了事実を待ち、すべて揃った時点で次へ進みます。

**Hosted Runtime** では Fork を親＋物理子 execution に展開し、親子リンクと Join 充足は `execution_branches` が正本です。定義語彙は透過のまま、UI 向け graph / events は GET 時に論理 1 実行へ合成します。詳細は [fork-join.md](../specifications/execution/fork-join.md)。

### 5. Wait と Cancel

EventWait など durable な待機は実行の記録（`execution_waits`）で、Checkpoint の待機から作ります。キャンセルは協調的: 要求は Command として受理されますが、遷移はキャンセルが処理された**事実**まで保留されます。物理 Fork 下の分岐 Wait は子 execution へ配送し、親 Cancel は未終端子へカスケードします。

### 6. 実行グラフの可視化

Engine は実行時グラフ（ノード ID、状態名、occurrence、waitKey 等）をエクスポートします。HTTP GET の read-model は DB projection を正とし、in-process スナップショットと一致しない場合がある点に注意してください。親の物理 Fork がある場合、GET graph は合成後の論理見え方を返します（合成ノードの `workerId` は子から引き継ぎ）。

## Specification への対応

| トピック | 正本 |
| --- | --- |
| FSM・ステータス | [execution/fsm.md](../specifications/execution/fsm.md) |
| イベント・コマンド | [execution/events-and-commands.md](../specifications/execution/events-and-commands.md) |
| Wait / Cancel | [execution/wait-cancel.md](../specifications/execution/wait-cancel.md) |
| Fork / Join | [execution/fork-join.md](../specifications/execution/fork-join.md) |
| ExecutionGraph JSON | [execution/execution-graph.md](../specifications/execution/execution-graph.md) |

## 次に読むもの

- 語の意味と書き方: [用語集](../reference/glossary.md)
- データ連携のタイミング: [durability.md](durability.md)
- 定義の書き方: [definition.md](definition.md)
