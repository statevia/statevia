# Product Steering — Statevia

## Product Purpose

Statevia は **定義駆動（definition-driven）** の **ワークフローエンジン** である。実行の記録（Checkpoint と実行の状態）を正本とし、`event_store` は監査の記録として持つ（状態の再構築には使わない）。ワークフロー定義のコンパイル・実行・永続化を通じて、運用可能な形で業務プロセスを表現・変更・追跡できることを目的とする。

## Target Users

- **API 利用者**: Service API（REST）で定義・ワークフロー実行を組み込む開発者・バックエンド担当
- **運用・開発者**: インシデント調査、ログ・メトリクス、定義変更の影響確認
- **UI 利用者**: Web ダッシュボード（Next.js）でグラフ・実行状況を視覚的に扱う担当

## Product Principles

- **設計の軸**: ルートの `CLAUDE.md` の「設計の軸」を正本とする。ここには写さない。
- **契約の正本**: HTTP の形・エラー形式・主要ヘッダは `docs/` の契約ドキュメントと Service API の実装を揃える（破壊的変更は意図的にのみ）。
- **レイヤー分離**: HTTP の入出力、ユースケース、永続化、エンジン実行の責務を混在させない（詳細は `structure.md`）。
- **機微データ（機微 IO 方針）**: Start 時の `input` や state の `output` は一覧／GET でデフォルト露出しない方針を守る。デバッグ用に載る場合も外部ログ・画面に出す前にマスキング・サイズ制御を前提とする。
- **Service API**: **C#（`dotnet/service/api/`）のみ** を正とする。

## Success Metrics（プロダクト観点の例）

- 定義のデプロイから実行・キャンセルまでが API 契約どおりに再現できること
- 運用で **trace / tenant / 表示 ID** などでリクエストとドメインオブジェクトを追えること
- 契約・スキーマ・マイグレーションの変更が追跡可能であること

## References

- リポジトリ正本: ルート `AGENTS.md`
- 開発の共通ルール: `docs/development-guidelines.md`
