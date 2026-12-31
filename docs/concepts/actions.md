# Action と Module

| 項目 | 値 |
| --- | --- |
| 種別 | Concept |
| Version | 1.6 |
| 更新日 | 2026-12-31 |
| 関連 | [../specifications/actions/](../specifications/actions/), [durability.md](durability.md) |

---

**Version 1.6（2026-12-31）**: Action に冪等キーが届くようになったので、「Action が 2 回動く場合」のキーの作り方を差し替えた。配送ポリシーが効く範囲を書いた。

**Version 1.5（2026-12-31）**: 実行モードの下限が組み込み Action に掛からないことを書いた。

**Version 1.4（2026-12-30）**: Module の公開契約が `module.yaml` に移ったことを書いた。

**Version 1.3（2026-12-16）**: 実行 ID とノードの名前から作る冪等キーは、ループで同じ State を 2 回通ると使えないことを「Action が 2 回動く場合」に書いた。

**Version 1.2（2026-12-11）**: 計画的な停止では、Worker が Action の終わりを待つことを「Action が 2 回動く場合」に書いた。

**Version 1.1（2026-12-09）**: Action がもう一度動く場合と、冪等にする必要を「Action が 2 回動く場合」に書いた。

**Action** はワークフロー状態に紐づく実行可能な単位です。**Module** は Action を束ねた配布単位で、zip として配置・署名・信頼レベル付与の対象になります。

## ストーリー: 拡張の流れ

1. 開発者が Action を `IState<,>` の実装として書き、Action の一覧と起動口を `module.yaml`（Manifest）に書いて、DLL と一緒に zip にまとめる
2. Service API の modules ルート（または OCI Source）へ配置する
3. **ModuleHost** が署名と `module.yaml` を検証し、**Catalog** に `ActionDescriptor` を登録する
4. 定義 publish 時に Action ID が Catalog と照合される
5. 実行時 **Policy** が TrustLevel・環境・テナント下限から実行モード（InProcess / OutOfProcess / Container 等）を決定し、**Executor** がバックエンドへ dispatch する

Engine は `IStateExecutor` のみを知り、Catalog や ModuleHost には依存しません。拡張点は Service API の composition root に閉じ込められます。

## 信頼と実行モード

署名の有無・検証結果により Module の TrustLevel が決まります。Policy は base 下限とテナント等の階層下限を合成し、**緩和はできません**。Community Module を本番で OutOfProcess にするなど、運用意図を設定で表現します。下限が掛かるのは Module の Action です。組み込み Action は常に InProcess で動きます。

OutOfProcess 実行には **Action Host**（gRPC）が必要です。未設定時は安全側に失敗します。

## Action が 2 回動く場合

Engine はインメモリで動くので、実行を動かしているプロセスが Action の途中で止まると、Action も途中で止まります。止まった Action が外部にどこまで副作用を残したかは、Statevia には分かりません。

- **待機（Wait）から work item で再開した後**に止まると、別の Worker が最後の待機から進め直し、途中だった Action を最初からもう一度動かします。止まる前に副作用を残していれば、副作用は 2 回になります。
- **開始から最初の待機まで**に止まると、開始をやり直さずに実行を `FAILED` にし、途中だったノードに失敗理由 `execution.interrupted` を残します。もう一度開始すると、最初の待機までの Action がすべてもう一度動きます。

Worker を計画的に止めるとき（デプロイなど）は、Worker が Action の終わりを待ってから止まるので、ふつうはこうなりません。待つ時間の上限（既定 5 分）より長い Action と、強制終了や障害では起こります。

外部に副作用を残す Action（決済、メールの送信、外部 API の作成など）は、2 回動いても結果が 1 回分になるように作ってください。Action には、もう一度動いても変わらない**冪等キー**（`StateContext.IdempotencyKey`）が届きます。外部のサービスの冪等キーに渡すか、適用済みかを確かめるために使います。ループで同じ State を通るたびに別の値になるので、2 回目の正しい呼び出しは重複になりません。

経路ごとの扱いは [durability.md の「プロセスが止まったとき」](durability.md#プロセスが止まったとき) にあります。

### 配送ポリシーの宣言

作者は `module.yaml` の `deliveryPolicy` に、結果の分からない Action をもう一度呼んでよいかを書けます（`redeliver` / `no-redeliver`）。`no-redeliver` の Action は、発行済みのまま残った checkpoint から続けるときに呼び直さず、実行を結果不明（`action.outcome_unknown`）の `FAILED` にして、人に判断を返します。

ただし、いまは checkpoint を待機と合流待ちの時点でしか保存しないので、待機から再開した後に止まると、`no-redeliver` の Action ももう一度動くことがあります。冪等キーで重複を見分けてください。詳しくは [execution-guarantees.md](../specifications/actions/execution-guarantees.md) にあります。

## 次に読むもの

| 内容 | ドキュメント |
| --- | --- |
| zip レイアウト | [specifications/actions/module-zip-layout.md](../specifications/actions/module-zip-layout.md) |
| Catalog / Policy / OCI | [specifications/actions/platform.md](../specifications/actions/platform.md) |
| 実行の保証・冪等キー・配送ポリシー | [specifications/actions/execution-guarantees.md](../specifications/actions/execution-guarantees.md) |
| Module 署名運用 | [guides/action-module-signing.md](../guides/action-module-signing.md) |
| Action Host 起動 | [guides/action-host.md](../guides/action-host.md) |
