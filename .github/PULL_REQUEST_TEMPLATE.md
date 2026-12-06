<!-- markdownlint-disable-file MD041 -->
<!--
statevia の PR 本文の書式。本文は日本語で書く（docs/development-guidelines.md §7）。
各節のコメントは書き終えたら消してよい。該当しない項目は「なし」「対象外」と書き、節は消さない。
-->

## 概要

<!-- 目的と変更範囲を 1〜3 箇条で書く。関連する Spec や Issue があれば添える。 -->

-

## 影響

<!-- 変更が無いものも「なし」と書く。 -->

- API 契約（Service API のエンドポイント・要求・応答）: なし
- マイグレーション（`Migrations/` の追加）: なし
- 設定・環境変数: なし
- 文書（`docs/` / `.spec/` / 用語集）: なし

## レビュー

<!--
Studio の画面（nodejs/studio の .tsx・i18n 辞書）か dotnet/ の C# を変えたら、PR を作る前に /review-changes を 1 回通す。
直さなかった blocker・major は、理由を添えてここに書く。
-->

- /review-changes: 実施済み / 未実施 / 対象外
- 直さなかった指摘: なし

## マージ方式

<!--
通常マージ: 各コミットが論理単位で分かれ、単独でビルド・テストが通る
スカッシュマージ: 途中コミットが中心、または全体が 1 つの小さな変更
整理してから通常マージ: 論理単位だが途中コミットが少数混在する（対象を挙げる）
-->

- 推奨: 通常マージ / スカッシュマージ / 整理してから通常マージ
- 理由:

## Test plan

<!-- 変更したパスに当てはまるものを残し、実行結果を付ける。手で確かめたことも書く。 -->

- [ ] `dotnet build` と `dotnet test` が通り、警告を増やしていない（`dotnet/`）
- [ ] `npm run lint`・`npm run typecheck`・`npm run test:run` が通る（`nodejs/studio/`）
- [ ] `npx markdownlint-cli2` が通る（`*.md`）
- [ ] `/glossary-check` で用語集に照らした（識別子・UI 文言・文書）
- [ ] 実機で確かめた（API / CLI / UI を変えたとき）
