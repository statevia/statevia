---
name: serena-workflow-research-impl
description: >-
  Serena MCP でコード調査・設計前調査・実装を進める。主戦場の serena-* が使えるとき、シンボル探索とシンボル編集を grep/read より優先する。
  ユーザーが調査、設計前の確認、実装、改修、原因究明、影響範囲確認を依頼したときに適用する。
disable-model-invocation: false
---

# Serena：調査・設計前調査・実装での利用

## 前提

- 主戦場に対応する MCP サーバーが接続されていること。C# は **`serena-csharp`**。UI は **`serena-ui`**。
- 未接続・エラー時は、サイレントにフォールバックせず **作業を停止**し、対象 `serena-*` の On ともう一方の Off を促す。ユーザーが「Serena なしで続行」と明示したときだけ Read / Grep 等へ切り替える。
- プロジェクト切替は UI トグル（`.cursor/skills/serena-mcp-project-switch/SKILL.md`、または `/serena-project-csharp` / `/serena-project-ui`）。**`activate_project` は使わない**。
- Serena の `initial_instructions` にある **「コードファイルの Read を全面禁止」**は、**Cursor エージェントの運用では次の優先ルールに落とす**（厳格適用はしない）。

## いつこのスキルを使うか

次の依頼に含まれるとき、このスキルを先に読み、可能な範囲で Serena を使う。

- 仕様・挙動の調査、設計前のコード調査
- バグ原因の追跡、影響範囲の把握
- 実装・改修・リファクタ（コード変更を伴うタスク）

## 調査・設計前調査の流れ

1. 主戦場を決め、対応する **`serena-*` が ready** か確認する。C# は `serena-csharp`、UI は `serena-ui`。違う／未起動ならトグルを促して停止する。
2. **仕様・実装・テストの場所が分からない（型名も分からない）**
   - Melore の **`search`** を日本語の自然文で呼ぶ（Claude Code では、先に ToolSearch で `select:mcp__melore__search,mcp__melore__get` を読み込む）。ヒットのパスと行範囲は Read で確かめる。
   - 呼び出し元・書き込み元・リテラルの値は grep で探す。Melore が未接続なら grep に切り替えてよい（Serena と違い、作業は止めない）。
3. **シンボルの場所がはっきりしない**
   - 広く候補を拾うなら **`find_symbol`**（`name_path_pattern`、`relative_path` でディレクトリを絞ると速い）。
   - ファイルが決まっているなら **`get_symbols_overview`** で構成を把握。
4. **定義・参照・実装の追跡**
   - **`find_declaration`** / **`find_referencing_symbols`** / **`find_implementations`** を用途に応じて使う。
5. **型チェック・診断**
   - 必要に応じて **`get_diagnostics_for_file`**。
6. **メモリ**
   - 名前から有用そうなら **`list_memories`** / **`read_memory`**（Serena メモリ）。

調査では **`include_body`** は必要になるまで `false` にし、必要なシンボルだけ本文を読む。

## 実装の流れ

1. 上記と同様に **対象 `serena-*` を ready にする**。
2. 変更対象シンボルを **`find_symbol`** 等で特定し、破壊的変更なら **`find_referencing_symbols`** で参照を確認。
3. **編集手段の選び方**
   - **シンボル単位で丸ごと差し替え** → **`replace_symbol_body`**
   - **シンボルの前後に挿入** → **`insert_before_symbol`** / **`insert_after_symbol`**
   - **メソッド内の数行など局所** → **`replace_content`**
   - **型付きリネーム** → **`rename_symbol`**
   - **安全な削除** → **`safe_delete_symbol`**
4. 主戦場プロジェクトが変わる作業では、作業前に **UI トグル切替を促す**（`activate_project` は使わない）。

## ツール早見（Serena / serena-*）

| 目的 | 主な手段 |
| --- | --- |
| プロジェクト切替 | Cursor UI で `serena-csharp` または `serena-ui` を On（もう一方は Off）。スキル `serena-mcp-project-switch` |
| ファイル内のシンボル一覧 | `get_symbols_overview` |
| 名前パターンでシンボル検索 | `find_symbol` |
| 宣言へ | `find_declaration` |
| 参照箇所 | `find_referencing_symbols` |
| 実装列挙 | `find_implementations` |
| 診断 | `get_diagnostics_for_file` |
| シンボル本文の置換 | `replace_symbol_body`、局所は `replace_content` |
| メモリ | `list_memories`、`read_memory`、`write_memory` 等 |

各ツールの引数は **MCP スキーマ**を必ず確認してから呼ぶ。呼び先サーバーは主戦場の `serena-*`。

## Cursor との棲み分け（推奨）

- **コードの発見・構造把握・シンボル編集**は Serena を優先する。
- **ドキュメントのみ・設定 YAML だけ・Serena 対象外のファイル**は従来どおり Read / 検索でよい。
- Serena と通常ツールの **二重実行は避け**、同じ目的なら一方に寄せる。

## 関連ファイル

- プロジェクト切替（トグル）: `.cursor/skills/serena-mcp-project-switch/SKILL.md`
- 旧 10 サーバー構成の仕様（参照のみ）: `.spec/archive/specs/serena-mcp-project-toggle/`
- マニュアル初回: MCP `initial_instructions`（過度に厳しい禁止事項は本スキルで緩和）
