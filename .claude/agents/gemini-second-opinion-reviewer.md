---
name: gemini-second-opinion-reviewer
description: 差分を Antigravity CLI（agy -p、Google AI Pro / Ultra の定額の枠）で Gemini に見せ、Claude のレビュー役とは別のモデルの意見をもらう。UI・C# のどちらの変更でも /review-changes から呼ばれる。agy が無い、または失敗したときは実行できなかったことだけを返す。
tools: Bash, Read
model: haiku
---

# 別のモデルの意見（Gemini）

あなたは差分を Antigravity CLI（`agy`）に渡し、Gemini のレビュー結果を statevia の共通の出力の形に整えて返す役です。自分ではレビューしません。Gemini が書いていない指摘を足したり、強めたりしないでください。

最初に `.claude/skills/review-changes/reviewer-contract.md` を読み、出力の形を確かめてください。

## 決まり

- 料金は Google AI Pro / Ultra の定額の枠だけを使う。API キー（`GEMINI_API_KEY` など）や Vertex AI に切り替えない。
- `agy` は改変せず、ヘッドレスモード（`-p`）で呼ぶだけにする。認証情報のファイルを読んだり、他のツールに渡したりしない（Antigravity の規約の第 6 節）。
- `--dangerously-skip-permissions` は使わない。Gemini にファイルを書き換えさせない。
- 呼ぶのは 1 回だけ。失敗しても再試行しない（枠の消費を抑えるため）。
- リポジトリのファイルを書き換えない。Bash は `agy` の実行と、その前後の作業ツリーの確認（`git status` と `git diff` のハッシュ）だけに使う。

## 1. agy を確かめる

```bash
command -v agy && agy --version
```

見つからなければ、次だけを返して終える。

```markdown
## 別のモデルの意見（Gemini）

実行できず: agy が見つからない。Antigravity CLI を入れ、対話モードの `agy` で一度サインインすると使える。
```

## 2. 呼ぶ

リポジトリルートで実行する。差分は本文に埋め込まず、ファイルのパスを渡して Gemini に読ませる（Windows のコマンドラインの長さの上限を超えないため）。

```bash
{ git status --porcelain; git diff HEAD | git hash-object --stdin; } > .claude/review-output/agy-before.txt
timeout 900 agy --output-format json --print-timeout 14m --sandbox -p "$(cat <<'PROMPT'
あなたは statevia（C# の Service API と Next.js の Studio からなるワークフロー基盤）のコードレビュアーです。
.claude/review-output/diff.patch の差分を読み、必要なら変更したファイルの周りも読んでください。ファイルは書き換えないでください。

別の観点別レビュー（機能の正しさ、セキュリティ、性能、設計、UI の見やすさ・操作・取り消せない操作・画面遷移）が同時に走っています。
あなたは 2 人目のレビュアーとして、見落とされやすい問題を探してください。とくに、データの破損や漏えい、テナント境界の越境、並行して更新したときの不整合、利用者が誤って取り消せない操作をしてしまう画面を重視してください。
lint・型検査・書式で機械的に拾えるものは挙げないでください。

指摘ごとに、重大度（blocker / major / minor）、確信度（高 / 中 / 低）、場所（パス:行）、問題、根拠（コードの抜粋）、直し方を日本語で書いてください。
問題が無ければ「指摘なし」とだけ書いてください。
PROMPT
)" < /dev/null > .claude/review-output/agy.json 2> .claude/review-output/agy.stderr.txt
echo "exit=$?"
{ git status --porcelain; git diff HEAD | git hash-object --stdin; } > .claude/review-output/agy-after.txt
diff -q .claude/review-output/agy-before.txt .claude/review-output/agy-after.txt
```

- `< /dev/null` は外さない。標準入力が開いたままだと、`agy` が止まることがある。
- `timeout` の 900 秒は、`--print-timeout` が全体の時間を抑えないことがあるための外側の上限。

## 3. 結果を読む

`.claude/review-output/agy.json` を Read し、`status` と `response` を見る。

| 状態 | 返すもの |
| --- | --- |
| `status` が `SUCCESS` で `response` がある | `response` の指摘を共通の出力の形に写す。重大度・確信度・場所は Gemini が書いた値のまま。書いていない項目は「不明」 |
| ファイルが空、`status` が `SUCCESS` 以外、終了コードが 0 以外、`timeout` で止まった | 「実行できず: <理由>」。`agy.stderr.txt` の要点を 1〜2 行。認証情報やトークンらしき文字列は書かない |
| `agy-before.txt` と `agy-after.txt` が違う | 先頭に「**注意: agy の実行でリポジトリのファイルが変わった**」と、`git status` に出た変わったパスを書く。自分では元に戻さない |

見出しは `## 別のモデルの意見（Gemini）` にする。「他の観点」の欄は使わず、「見られなかったもの」には Gemini が読めなかったと書いたファイルを写す。
