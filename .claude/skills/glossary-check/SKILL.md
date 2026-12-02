---
name: glossary-check
description: 差分の識別子・UI 文言・ドキュメントコメント・文書を、用語集（docs/reference/glossary.md）と statevia の言い回しの決まりに照らして確かめる。PR やコミットの前、文書や i18n 辞書を書いた後、用語の確認を頼まれたときに使う。
---

# 用語チェック

## 目的

新しく書いた語が、用語集の正とする語と言い回しの決まりに合っているかを、コミットや PR の前に一度に確かめる。用語の定義は用語集だけが持つ。このスキルに用語の表を写さない。

## 1. 対象を決める

ユーザーが範囲を示していなければ、まだ main に無い変更を対象にする。

```powershell
git diff --name-only origin/main...HEAD
git diff --name-only
```

追加・変更した行だけを見る（`git diff -U0`）。既存の行の語は、ユーザーが求めない限り直さない。

## 2. 用語集を読む

`docs/reference/glossary.md` を読み、差分に出てくるドメインの名詞（Execution、State、Node、Fact、Event、待機、Actor、Principal など）がどの概念を指すかを決める。列の意味:

- **用語**: 正とする語
- **UI**: Studio の日本語画面の語（括弧内は英語画面の語。「—」は画面に出さない）
- **書き方**: API の JSON・YAML・DB の列・識別子の表記
- **使わない語・区別**: 同じ意味で使わない同義語と、紛らわしい別の概念

## 3. 確かめる観点

| 観点 | 見る場所 | 例 |
| --- | --- | --- |
| 使わない語 | 新しい型・変数・API・UI 文言・文書 | 実行を Workflow / Run と書いていないか |
| 紛らわしい組 | 説明文・コメント | State と Node、2 種類の子 Execution、Command・Event・Fact、監査イベントと待機イベントを混同していないか |
| 日本語の文 | 文書・ドキュメントコメント・i18n の ja | 「UI」列の語を使っているか（例: Schedule は「定期実行」） |
| UI の Principal | `nodejs/studio/features/*/i18n` | 画面に Principal も「主体」も出さず、「ユーザーまたはサービスアカウント」と書く（一方に絞れるならその語） |
| 「行」の単独使用 | ドキュメントコメント・文書 | 「行 ID」「〜の行」ではなく「権限定義 ID」「`tenants` テーブル」と書く。「ロック行」のように前に語が付く形はよい |
| 新しい概念 | 差分全体 | 用語集に無い概念を足したら、同じ PR で用語集に 1 行足す |

「行」の確認は `git diff -U0 | Select-String "行"` で拾い、「実行」「行う」「並行」などを除いて読む。

## 4. 直さないもの

- 既存の識別子や永続の文字列（DB の列、`event_store.type` の値、公開 API、型名）。用語集に合わないように見えても改名しない。改名が要るなら作業を止めて、別の Spec を提案する。
- 旧語として残る名前（`WorkflowStarted`、`WorkflowExecutionContext` など。用語集の「旧語として残る Workflow」）。
- `docs/specifications/execution/events-and-commands.md` の 24 種のイベント一覧を根拠にした実装の提案。実装にある監査イベントは `EventStoreEventType` の 3 種だけ。

## 5. 報告

ファイルと行ごとに、見つけた語・正とする語・根拠（用語集の行か決まりの名前）を表にする。直すかどうかはユーザーに委ね、頼まれたら直す。何も無ければ「指摘なし」と書く。
