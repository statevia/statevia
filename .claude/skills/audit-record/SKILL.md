---
name: audit-record
description: 管理操作（テナント管理・Project・定期実行・定義などの変更系 API）に監査記録（audit_records）を足す。新しい変更系のエンドポイントやサービスのメソッドを足すとき、既存の管理操作に監査を付けるとき、監査の payload を変えるときに使う。
---

# 管理操作に監査記録を足す

## 決まり（変えない前提）

- 監査記録は業務の変更と**同じトランザクション**で 1 件書く。監査記録が書けなければ業務の変更もロールバックする（安全側）。
- 読み取りは監査しない。業務の変更が無い操作（ログインなど）も対象外。
- payload は camelCase の JSON。パスワード・API キー本体・SMTP のパスワード・開始 input・定義 YAML の本体・メールアドレスの値は残さない。秘密の項目は名前だけを残す。
- テナント・Actor・相関 ID は `IAuditContext` が今の要求から足す。呼び出し側で組み立てない。
- 実行の Command（Start / Cancel / Resume / 待機イベントの送信）は `event_store` 側の経路で、この手順の対象外。

契約の正本は `docs/specifications/platform/audit-trail.md`（§2 共通の決まり、§4.2 payload と値を残さない項目、§4.3 監査する操作の一覧）。設計の経緯は Spec `audit-trail-foundation` の `design.md`（アーカイブ後は `.spec/archive/specs/` の下）。

## 型（`Statevia.Core.Application.Contracts.Auditing`）

| 型 | 役割 |
| --- | --- |
| `AuditOperations` | 操作名の閉じた一覧。値は `対象.過去分詞`（例: `user.created`）。保存した後は値を変えない |
| `AuditTargetKinds` | 対象の種類。対象 ID が 1 つに決まらないもの（テナントに 1 つの設定など）は `TargetId` を `null` にする |
| `AuditEntry` | 操作・対象・payload・Project ID の組 |
| `AuditPayloads` / `AuditChangeSet` / `AuditValueChange` / `AuditChangedFields` | payload の形。値を残す項目は前後、秘密の項目は名前だけ |
| `IAuditContext.CreateRecordAsync` | `AuditEntry` からテナント・Actor・相関 ID 付きの `AuditRecord` を作る |
| `IAuditRecordWriter.Append` | 書き込み単位（`ICoreUnitOfWork`）に記録を足す。保存とコミットは呼び出し元 |

## 手順

1. **操作名と対象を決める。** 既存の `AuditOperations` / `AuditTargetKinds` に無ければ定数を足し、日本語の `<summary>` を付ける。名前は用語集の語に合わせる（`CLAUDE.md` の「用語と命名」）。
2. **payload を決める。** 許可した項目だけを詰める関数を操作ごとに作る（例: `ProjectService.BuildUpdateChanges`）。更新は変わった項目だけを入れる。秘密か個人情報を含みうる項目は `ChangedFields` に名前だけ入れる。
3. **同じ書き込み単位に載せる。** 業務の変更と同じ `ICoreUnitOfWork` の中で、`CreateRecordAsync` → `Append` の順に呼び、そのあと業務の変更と一緒に `SaveChangesAsync` / `CommitAsync` する。

   ```csharp
   var record = await auditContext
       .CreateRecordAsync(
           new AuditEntry(AuditOperations.ProjectUpdated, AuditTargetKinds.Project, projectId.ToString("D"), payload, projectId),
           ct)
       .ConfigureAwait(false);
   auditWriter.Append(uow, record);
   ```

   - リポジトリやストアが自分でトランザクションを持つ経路では、`AuditRecord` を引数で受け取り、その中で `Append` する（例: `IExecutionScheduleRepository.UpdateAsync`、`IPrincipalResourceGrantStore`）。
   - 検証で弾く操作は、検証の後で記録を作る。弾いたときに記録を残さない。
4. **Project に属する操作**は `AuditEntry.ProjectId` を埋める。
5. **仕様書を合わせる。** 同じ PR で `docs/specifications/platform/audit-trail.md` を直し、Version と更新日を上げる。
   - 操作を足したとき: §4.3 の表に、エンドポイントと操作名を足す。エンドポイントは Controller のルートと照合する。監査しない操作の一覧（§4.3 の末尾）に載っていたら外す。
   - 値を残さない項目を足したとき: §4.2 の一覧に足す。
   - 直した後に `npx markdownlint-cli2 "docs/specifications/platform/audit-trail.md"` と `node scripts/docs/check-doc-meta.mjs` を通す。

## テスト（`Statevia.Service.Api.Tests`）

サービスごとに `<Service>AuditTests.cs` を置き、1 テスト 1 シナリオ・AAA で次の 3 つを書く。

| シナリオ | 確かめること | 道具 |
| --- | --- | --- |
| 正常 | 記録が 1 件、`Operation` / `TargetKind` / `TargetId` / `TenantId` / Actor / `CorrelationId` が期待どおり。payload に秘密の値が無い（`Assert.DoesNotContain`） | `AuditRecordTestDatabase.ReadAllAsync` / `ReadLatestAsync`、`FixedAuditContext` |
| 監査の INSERT が失敗 | 例外になり、業務の変更も残らない（テスト名は `<Method>_RollsBack_WhenAuditInsertFails`） | `AuditRecordTestDatabase.RejectInserts` |
| 検証で弾く | 記録が 0 件 | — |

監査記録を引数に取る API を、監査と関係ないテストから呼ぶときは `TestAuditRecords.Create(tenantId)` を渡す。

## 終わる前に

- `cd dotnet/service/api && dotnet test statevia-api.sln` を通す。
- 差分の payload を組み立てる箇所を読み直し、秘密の項目が値のまま入る経路が無いことを確かめる。
- `audit-trail.md` §4.3 の表と `AuditOperations` の定数が一致していることを確かめる（足した定数が表に無い、表の操作名と定数の値が違う、をなくす）。
