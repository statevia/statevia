# 機微 IO のログマスキング

| 項目 | 値 |
| --- | --- |
| 種別 | Specification |
| Version | 1.2 |
| 更新日 | 2026-11-30 |
| 関連 | [data-integration.md](../data-integration.md), [api-http.md](../api-http.md), [execution-graph.md](../execution/execution-graph.md) |

---

## Normative 要約

- **MUST**: ログ出力前に `LogRedaction.Redact()` を通す。
- **MUST**: `input` / `output` キーの値はプレースホルダへ置換する。
- **MUST**: 最低限 `password`, `token`, `secret`, `authorization` をマスク対象とする。
- **SHOULD**: Start 時 `input` / state `output` を一覧・GET で既定返却しない。
- **MUST**: 状態失敗の理由は、ノードにもログにも例外本文（`Message`）を残さない。ノードは公開コードと許可引数（`failure`）、ログは公開コード・例外の型名・スタックトレースだけを持つ。

---

`input`（実行開始入力）および状態 `output` は機微情報を含み得るため、ログ出力時はマスキングを前提とする。一覧・GET で返さない方針とログマスキングをあわせて **機微 IO 方針** とする。本書がその正本である。

**Version 1.2（2026-11-30）**: 状態失敗の理由の扱い（例外本文を残さない）を足す。

**Version 1.1（2026-09-01）**: 機微 IO 方針の正本とする。内部作業番号の参照を外す。

## 実装方針

- API / Engine は共通 `LogRedaction` を使用する。
- 最低限のマスク対象キーは `password`, `token`, `secret`, `authorization`。
- `input`, `output` キーは値をプレースホルダへ置換する。

## 状態失敗の理由

アクションの例外本文や内部の英文には、接続文字列・バインディングの値・入力の断片が混ざり得る。そのため状態失敗の理由は次のように扱う。

- 実行グラフのノードには `failure`（公開コードと許可引数）だけを残す。引数は公開コードごとに許可したキーで、識別子の規則（英字始まり・64 文字以内）を満たす値だけにする。契約は [execution-graph.md](../execution/execution-graph.md) §4.1。
- 状態失敗のログ（`State execute failed`）は、公開コード（`FailureCode`）、例外の型名（`ErrorType` / `InnerErrorTypes`）、スタックトレース（`StackTrace`）だけを記録する。例外インスタンスをロガーへ渡さないので、`Message` は出力されない。キーは [logging-property-keys.md](../../reference/logging-property-keys.md)。

## 運用上の注意

- ログ出力の前に必ず `LogRedaction.Redact()` を通す。
- 新しい機微キーの外部テンプレート化は未実装。

## 関連

- [data-integration.md](../data-integration.md)
- [api-http.md](../api-http.md)
