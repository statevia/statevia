# Action の実行の保証

| 項目 | 値 |
| --- | --- |
| 種別 | Specification |
| Version | 1.0 |
| 更新日 | 2026-12-31 |
| Scope | Service API / Worker / Action Host / Action Module |
| 関連 | [../../concepts/actions.md](../../concepts/actions.md), [../../concepts/durability.md](../../concepts/durability.md), [module-zip-layout.md](module-zip-layout.md) |

---

Statevia が Action の実行について約束することと、Action の作者・利用者が受け持つこと。

## Normative 要約

- **MUST**: Action は、標準（`redeliver`）では少なくとも 1 回届く。2 回以上届くことがある。
- **MUST**: 同じ論理的な呼び出し（実行・State・Occurrence が同じ呼び出し）には、何度届いても同じ冪等キーを渡す。
- **MUST**: `no-redeliver` の Action が発行済みのまま残った Checkpoint から続けるときは、呼び直さず、失敗理由 `action.outcome_unknown`（結果不明）で実行を `Failed` にする。
- **MUST**: 配送ポリシーを確かめられないときは、Action を呼ばず、どちらのポリシーにも倒さない。
- **MUST**: 外部に副作用を残す Action は、2 回届いても結果が 1 回分になるように作る（作者の責任）。
- **MUST NOT**: Action の実装は `DeliveryCount` が 1 であることを、初めて呼ばれた証拠にしない。

## 1. 保証の分担

| 受け持つ側 | 受け持つこと |
| --- | --- |
| Statevia | Checkpoint に完了と記録した Action をやり直さない。再発行しても変わらない冪等キーを渡す。結果の分からない Action を、成功と見なさない |
| Action の作者 | 冪等キーで重複を見分ける。できないなら `no-redeliver` を宣言する |
| 定義の作者・運用者 | 結果不明で止まった実行について、外部の側の結果を確かめ、もう一度開始するかを決める |

外部のサービスの副作用と Statevia の保存は、1 つのトランザクションにできない。副作用が 1 回だけになることを、Statevia だけでは保証できない。

## 2. Action に届く識別情報

`IState<,>` の実装は `StateContext` から読む。InProcess・OutOfProcess・Container のどれでも同じ値が届く。

| 名前 | 意味 | 再発行したとき |
| --- | --- | --- |
| `IdempotencyKey` | 実行 ID・State 名・Occurrence から決まる値（`v1:` で始まる文字列）。値の中身を解釈しない | 変わらない |
| `Occurrence` | 同じ実行の中で、その State に何回目に到達したか（1 始まり）。ループで通るたびに増える | 変わらない |
| `DeliveryCount` | 同じ呼び出しを届けた回数（1 始まり） | 増える。ただし記録に残った分だけを数えるので、実際の回数の**下限**である |

実行の所有の世代は `ActionOwnershipScope.OwnerGeneration` で読む（`long?`。所有を持たない構成では `null`）。別の Worker が実行を引き継ぐと増える。古い Worker の書き込みを拒否できる外部の保存先で使う。

`DeliveryCount` を判定に使うと重複を見落とす。待機から再開した後に止まった Action は、Checkpoint に発行の記録が無いので、もう一度届くときも `DeliveryCount` は 1 になる。冪等キーは同じ値になる。

### 冪等キーの使い方

- 外部のサービスが冪等キーを受け付けるなら、`IdempotencyKey` をそのまま渡す。
- 自分のデータベースに書くなら、`IdempotencyKey` を一意な列に入れ、副作用と同じトランザクションで記録する。
- 1 つの Action が複数の副作用を持つなら、`IdempotencyKey` に副作用ごとの固定の名前を足して分ける。
- 外部のサービスが冪等キーを保持する期間を過ぎると、重複を見分けられない。

## 3. 配送ポリシー

作者が `module.yaml` の `deliveryPolicy` に書く（[module-zip-layout.md §1.2](module-zip-layout.md)）。版を固定した定義では、固定した版の宣言を使う。

| 値 | Checkpoint に発行済みのまま残った Action |
| --- | --- |
| `redeliver`（既定） | 保存した入力と同じ冪等キーで、もう一度呼ぶ |
| `no-redeliver` | 呼ばない。ノードを `action.outcome_unknown` の `Failed` にし、実行も `Failed` で終える。`on.Failed`（`error`）へは進まない |

- 実行のキャンセルを受け付けていれば、どちらでも呼び直さずに `Cancelled` にする。
- 固定した版の Action が Catalog に見つからず、ポリシーを確かめられないときは、呼ばずに work item を戻して試し直す。

### `no-redeliver` のいまの限界

Service API が Checkpoint を保存するのは、待機と、分岐の合流待ちに着いた時点だけである。このため `no-redeliver` を宣言しても、次の停止では止められない。

| 止まった時点 | いまの扱い |
| --- | --- |
| 開始から最初の待機まで | 呼び直さない。結果不明ではなく `execution.interrupted` で `Failed` になる |
| 待機から再開した後、または合流の後 | 途中だった Action は発行の記録が無い。最後の Checkpoint から進め直すので、`no-redeliver` でも**もう一度呼ばれることがある** |
| 分岐の枝や別の待機と並んで動いていて、発行済みの記録が Checkpoint に入った後 | §3 の表のとおり |

二度動くと困る Action は、宣言だけに頼らず、冪等キーで重複を見分ける。

## 4. 標準の Action の重複

| Action | 2 回届いたとき |
| --- | --- |
| `workflow.invoke` | 最初の開始から 24 時間以内なら、先に開始した子を返し、二つ目を開始しない。やり直しで入力や子の定義の指定が変わっていても、先の子を返す。24 時間を過ぎると、もう一つ開始する |
| `event.publish` | 最初の配送から 24 時間以内なら、もう一度配送しない（一致が 0 件だった配送も含む）。24 時間を過ぎると、もう一度配送する |
| `http.request` | もう一度送る。`POST` と `PATCH` には `Idempotency-Key` ヘッダを載せるので、相手が対応していれば重複を見分けられる（[definition.md](../definition.md)） |
| `notification.send` | もう一度送る。同じメールが 2 通届くことがある |
| `delay` / `noop` | 副作用が無い |

## 5. 結果不明（`action.outcome_unknown`）で止まった実行

1. 失敗したノードの State と入力から、どの処理だったかを決める。
2. 外部のサービスの側で、その処理が成功したかを確かめる。
3. 成功していなければ、新しい実行を開始する。成功していれば、続きの処理だけを行う方法を選ぶ。

新しい実行は実行 ID が変わるので、冪等キーも変わる。前の実行の副作用とは重複と見なされない。
