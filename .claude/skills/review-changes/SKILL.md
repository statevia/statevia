---
name: review-changes
description: 差分を観点別のレビュー役（UI 4 役・C# 4 役のサブエージェントと、Gemini による別の意見）に並べて見せ、指摘を 1 つの報告にまとめる。Studio の画面か C# を変えたあと PR を作る前、またはレビューを頼まれたときに使う。
---

# 観点別レビュー

## 目的

実装した本人（エージェント）が一人で全観点を見ると見落としが出るので、観点ごとに専門のレビュー役を分けて並べて呼ぶ。このスキルは呼ぶ役を選び、材料（差分とスクリーンショット）を渡し、返ってきた指摘を確かめて 1 つの報告にまとめる。

- レビュー役の定義: `.claude/agents/*-reviewer.md`（観点ごとのチェックリストを持つ）
- 全役に共通の範囲・根拠・出力の形: [`reviewer-contract.md`](reviewer-contract.md)
- 機械で拾えるもの（ESLint、型検査、StyleCop、`dotnet format`）はレビュー役に任せない。先に lint とビルドを通してから呼ぶ。

## 引数

| 引数 | 意味 |
| --- | --- |
| （なし） | 差分から呼ぶ役を自動で選ぶ |
| `ui` / `csharp` | その側の役だけを呼ぶ（自動の選び方は同じ） |
| `all` | 差分の内容に関わらず、該当する側の役を全部呼ぶ |
| 役の名前（例: `csharp-security-reviewer`） | その役だけを呼ぶ。複数はスペース区切り |
| `--base <ref>` | 比べる基点。既定は `origin/main` |
| `--no-gemini` | 別のモデルの意見（`gemini-second-opinion-reviewer`）を呼ばない |

## 1. 差分を用意する

リポジトリルートで、まだ基点に無い変更（コミット済みと未コミットの両方）を 1 つのファイルにする。置き場所は `.claude/review-output/`（`.gitignore` の対象）。

```bash
mkdir -p .claude/review-output
git fetch origin main --quiet
git diff origin/main...HEAD > .claude/review-output/diff.patch
git diff HEAD >> .claude/review-output/diff.patch
git diff --name-only origin/main...HEAD > .claude/review-output/files.txt
git diff --name-only HEAD >> .claude/review-output/files.txt
```

差分が空なら、レビューせずにその旨を伝えて終える。生成物（`Migrations/*.Designer.cs`、`*ModelSnapshot.cs`、`package-lock.json`、`openapi/*.json`、`docs/images/**`）は役に渡す対象から外してよい。

## 2. 呼ぶ役を選ぶ

`files.txt` と `diff.patch` から選ぶ。迷ったら呼ぶ側に倒す。

### UI（`nodejs/studio/` の `app/`・`features/`・`shared/` で `.tsx` か i18n 辞書が変わったとき）

| 役 | 呼ぶ条件 | モデル |
| --- | --- | --- |
| `ui-readability-reviewer` | 常に | Sonnet |
| `ui-usability-reviewer` | 常に | Sonnet |
| `ui-irreversible-action-reviewer` | 差分に削除・取り消し・失効・無効化・上書き・送信の操作がある（`DELETE`、`delete` / `remove` / `revoke` / `cancel` / `disable` / `reset` / `rotate`、`ConfirmDialog`、`dangerSolid` などを含む） | Opus |
| `ui-navigation-reviewer` | `app/` の下のページ・レイアウト、`shared/ui/navigation/`、`Breadcrumbs`、`Link` / `useRouter` / `redirect` / `searchParams` の変更がある | Sonnet |

### C#（`dotnet/` の `.cs` が変わったとき）

| 役 | 呼ぶ条件 | モデル |
| --- | --- | --- |
| `csharp-correctness-reviewer` | 常に | Opus |
| `csharp-design-reviewer` | 常に | Sonnet |
| `csharp-security-reviewer` | テスト以外の `.cs` が変わった | Opus |
| `csharp-performance-reviewer` | テスト以外の `.cs` が変わった | Sonnet |

テストのプロジェクト（`*.Tests`、`*.Scenario.Tests`）だけの変更なら、正しさと設計の 2 役にする。

### 別のモデルの意見（UI・C# のどちらでも）

| 役 | 呼ぶ条件 | モデル |
| --- | --- | --- |
| `gemini-second-opinion-reviewer` | 上のどれかの役を呼ぶとき（引数 `--no-gemini` のときは呼ばない） | Haiku（Antigravity CLI の `agy -p` で Gemini を呼び、結果を整えるだけ） |

- Claude と違うモデルに見せて、見落としの傾向を変えるための役。料金は Google AI Pro / Ultra の定額の枠だけを使い、API キーの従量課金には切り替えない。
- 差分のコードは Google に送られる。`agy` が入っていない、またはサインインしていないときは「実行できず」を返すだけで、他の役の結果には影響しない。

モデルは各役の定義の `model` が決める。Opus は見落としたときの被害が大きい観点（データの正しさ、認可とテナント境界、取り消せない操作）に、Sonnet はチェックリストに沿って広く見る観点に割り当てている。

## 3. UI の画面を撮る（UI の役を呼ぶときだけ）

コードだけでは見え方を判断できないので、変更した画面のスクリーンショットを撮って役に渡す。撮影には文書の画像と同じ仕組み（`nodejs/studio/e2e/screenshots/`、スタブ API で全サービスを起動しない）を使い、出力先だけをレビュー用に変える。

1. `nodejs/studio/e2e/screenshots/manifest.ts` の `route` と、変更した `features/<name>/` や `app/` のパスを突き合わせ、変更の影響を受ける画面の ID を選ぶ。
2. `nodejs/studio` で、選んだ ID ごとに撮る。出力先を変えるので `docs/images/screenshots/` は書き換わらない。

   ```bash
   STATEVIA_SCREENSHOT_OUTPUT_DIR=../../.claude/review-output/screenshots \
     npx playwright test -c playwright.screenshots.config.ts -g "<画面の ID> を架空データ" --trace off
   ```

   PowerShell では `$env:STATEVIA_SCREENSHOT_OUTPUT_DIR = "..\..\.claude\review-output\screenshots"` を先に置く。

3. manifest に無い画面、または確認ダイアログを開いた状態のように場面（`scenes.ts`）に無い状態は、次のどちらかで撮る。
   - ローカルで Studio が動いているなら（`statevia-run` スキル）、ブラウザでその画面と状態を開いて撮り、同じディレクトリに置く。
   - どちらもできないなら撮らずに進め、報告の「見られなかったもの」に画面の名前を書く。撮れないことを理由にレビューを止めない。
4. 画面を新しく文書に載せる価値があるなら、manifest・`data/`・`scenes.ts` に足すことを報告で提案する（レビューのためだけに文書の画面を足さない）。

撮影は `next dev` を使うので、作業中のソースがそのまま写る。`next dev` が起動時にアップグレードの案内を出して止まり、`webServer was not able to start` で失敗したときは、同じコマンドをもう一度実行する（案内の中の upgrade のコマンドは実行しない）。

## 4. 役を並べて呼ぶ

選んだ役を Agent ツールで**同じメッセージの中で並べて**起動する。`subagent_type` は役の名前。各役への依頼文には次だけを入れる。

- 差分のファイルの絶対パス（`.claude/review-output/diff.patch`）と、変更したファイルの一覧
- UI の役には、撮ったスクリーンショットの絶対パスと、それぞれが何の画面・状態か。撮れなかった画面の名前
- 変更の目的を 2〜3 行（Spec があればそのパス）
- 「`reviewer-contract.md` の出力の形で返す」こと

`gemini-second-opinion-reviewer` には差分のファイルのパスだけを渡す（スクリーンショットは渡さない）。

他の役の結果は渡さない（観点ごとに独立して見るため）。

## 5. 指摘を確かめてまとめる

返ってきた指摘をそのまま並べず、次の順で整える。

1. **裏を取る**: Gemini の指摘も含め、blocker と major は、挙げられた `パス:行` を自分で Read して、指摘が成り立つか確かめる。成り立たないものは落とし、落とした数を報告に書く。
2. **重複をまとめる**: 同じ箇所・同じ原因の指摘は 1 つにして、挙げた役を併記する。
3. **他の観点の欄を拾う**: 各役の「他の観点」に書かれたもので、担当の役が挙げていないものは、確信度を下げて残す。
4. **並べる**: 重大度（blocker → major → minor）、同じ重大度ではファイル順。

## 6. 報告する

次の形で返し、同じ内容を `.claude/review-output/report.md` にも書く。

```markdown
# 観点別レビュー

- 対象: <基点>...<HEAD>（未コミットの変更を含む）、<ファイル数> ファイル
- 呼んだ役: <役の名前の一覧>（呼ばなかった役と理由）
- スクリーンショット: <撮った画面> / 撮れなかった画面: <名前 または なし>
- 裏が取れず落とした指摘: <数>

## blocker

1. <要約> — `パス:行`（<役>）
   - 問題 / 根拠 / 直し方

## major

## minor
```

- 直すかどうかは指摘ごとに決める。ユーザーから頼まれたレビューなら、報告して判断を委ねる。
- 自分の実装の仕上げとして呼んだときは、blocker と major を直し、直した観点の役だけをもう一度呼ぶ（再実行は 1 回まで。それでも残るものは報告に残す）。minor は報告に残して直すかを委ねる。
- 直さない blocker / major は、理由を PR の説明に書く。

## やらないこと

- レビュー役にファイルを書き換えさせない（役の定義は読み取りのツールだけを持つ）。
- 差分の外の既存コードの問題を、このレビューの指摘として扱わない。
- 編集のたびに自動で呼ばない。費用が大きいので、まとまった変更の区切り（PR の前）に 1 回呼ぶ。
