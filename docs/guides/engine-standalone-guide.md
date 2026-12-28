# Engine 単体ガイド

| 項目 | 値 |
| --- | --- |
| 種別 | Guide |
| Version | 1.5 |
| 更新日 | 2026-12-27 |
| 関連 | [../../dotnet/core/engine/samples/hello-statevia/README.md](../../dotnet/core/engine/samples/hello-statevia/README.md) |

---

Core-Engine は **C# ライブラリ**です。Service API なしで、サンプルプロジェクトから定義をロードしてインメモリ実行できます。

## サンプル: hello-statevia

```bash
cd dotnet/core/engine/samples/hello-statevia
dotnet run
```

`hello.yaml` に定義があり、コンソール上でワークフローが進行します。永続化・認証・Action Module は含みません。

## 定義の検証

`statevia def validate` は Service API の `POST /v1/definitions/validate` を呼びます。ホストなしのオフライン検証ではありません。手順は [cli-reference.md](cli-reference.md) を参照してください。

Engine 単体でロードと実行を確認するには、上の hello-statevia か、次の Engine テストを使います。

## 状態の実行器の登録

Join と Wait 以外のすべての状態に、`IStateExecutorFactory`（`DictionaryStateExecutorFactory` など）で実行器を登録してください。Engine が実行器を使わずに処理するのは Join と Wait の状態です。

| 定義の書き方 | 扱い | 実行器 |
| --- | --- | --- |
| 開始状態 | どこからも参照されない普通の状態（名前は任意） | 要る |
| `fork: [A, B]` | 遷移の書き方。`fork` を書いた状態は普通の状態で、その完了後に枝が始まる | `fork` を書いた状態にも、枝の各状態にも要る |
| `end: true` | 遷移の書き方。`end` という種類の状態は無い | `end: true` を書いた状態にも要る |
| `wait:` | Engine が待機のノードとして持つ。並列枠を取らない。`ResumeWaitNode(executionId, nodeId, eventName)` で再開すると、受けたイベント名が output（`{ "event": イベント名 }`）になり、次の状態に渡る | 要らない |
| `join:` | Engine が枝の到着をまとめる | 要らない |

業務の処理が無い状態（fork するだけ・終わるだけの状態）にも、何もせずに完了する実行器を登録します。Service API 経由では、Action を書いていない状態の NoOp を API が用意するため、この登録は要りません。

`DefinitionCompiler.Compile` は既定で、実行器の無い状態があると `DefinitionValidationException` を投げます。例外の `Issues` には、実行器の無い状態ごとに 1 件、`RuleId` が `Compile.StateExecutorMissing`、`StateName` が状態名の指摘が入ります。

```csharp
var compiler = new DefinitionCompiler(new DictionaryStateExecutorFactory(executors));
var compiled = compiler.Compile(definition); // 登録漏れがあればここで例外
```

検査を止めるには `new DefinitionCompiler(factory, requireStateExecutors: false)` とします。実行器を後から用意するファクトリなど、コンパイル時に `GetExecutor` を呼べない場合に使います。検査を止めて実行器の無い状態に遷移すると、実行は Failed になります（[fsm.md](../specifications/execution/fsm.md) の「実行器の無い状態」）。

## 実行のライフサイクル

`Start` は、受け付け（`Create`）と開始（`Run`）を続けて行います。ライブラリだけで使うなら、`Start` で足ります。

自分のアプリ（Host）で状態を保存し、止まった後に続きから動かすときは、次の操作を使います。

| 操作 | すること |
| --- | --- |
| `Create` | 実行を受け付け、最初の Checkpoint を返す。Action は呼ばない |
| `Run` | 受け付けた実行か、復元した実行を進め始める。1 回だけ呼べる |
| `SetCheckpointSink` | Checkpoint の渡し先を登録する。Engine は、渡し先が受け取ってから次の Action を呼ぶ |
| `Restore` | Checkpoint を検証して状態を戻す。`Run` を呼ぶまで Action は呼ばない |
| `CancelAsync` | 利用者のキャンセル。実行は `Cancelled` で終わる |
| `ParkAsync` | 新しい Action を呼ぶのを止め、呼び出し中の Action が戻り、Checkpoint を渡し終えるのを待つ |
| `Abort` | Host の都合で打ち切る。実行は終わらず、最後に渡した Checkpoint から続けられる |
| `Unload` | メモリから降ろす。休止・打ち切り・終端のどれかのときだけ呼べる |

保存した Checkpoint から続けるコードは、次のようになります。

```csharp
engine.Restore(executionId, compiled, checkpoint); // executionId は、続けたい実行の ID

if (cancelRequested)
    await engine.CancelAsync(executionId); // Run の前に渡すと、Action は呼ばれない

engine.Run(executionId);
```

- **渡し先が例外を投げると、その実行は次の Action を呼ばずに止まります。** Engine はやり直しません。渡し先の中でやり直し、それでも失敗したら `Abort` と `Unload` を呼び、保存済みの Checkpoint から `Restore` してください。
- 渡し先が受け取る `CancellationToken` は、その実行を `Abort` か `Unload` したときに取り消されます。取り消されたら、やり直しをやめてください。同じ ID の実行を `Restore` し直した後に、古い処理が新しいほうを打ち切るのを防げます。
- 渡し先の中で `ParkAsync` の完了を待たないでください。`ParkAsync` は渡し先の処理が終わるのを待つので、どちらも終わらなくなります。
- 結果が分からないまま止まった Action は、`Run` がもう一度呼びます。二度呼びたくない State には、`Run` の `deliveryPolicy` で `ActionDeliveryPolicy.NoRedeliver` を返します。その State の Action の結果が分からなければ、呼ばずに実行を Failed にします。Service API では、まだこの指定を使えません。
- `Restore` は、読めない Checkpoint と、指定した ID と違う実行の Checkpoint を `CheckpointInvalidException` で拒否します。形式の版が Engine より新しいときは `CheckpointVersionNewerException` になり、新しい Engine なら読めます。
- 同時に呼ぶ Action の数は `ExecutionEngineOptions.MaxParallelism`（既定 4）で変えられます。

## Engine テストの実行

```bash
cd dotnet/core/engine
dotnet test statevia-engine.sln
```

## Service API 経由との違い

| 項目 | Engine 単体 | Service API |
| --- | --- | --- |
| 永続化 | なし（`SetCheckpointSink` で自分で保存できる） | PostgreSQL |
| Action Module | サンプル内のスタブ | Catalog / Policy / Host |
| HTTP | なし | `/v1/*` |
| read-model | in-memory のみ | DB projection |

本番相当の動作確認は [getting-started.md](getting-started.md) を参照してください。

## 次に読むもの

- 定義の書き方: [../concepts/definition.md](../concepts/definition.md)
- 実行モデル: [../concepts/execution-model.md](../concepts/execution-model.md)
- 定義仕様: [../specifications/definition.md](../specifications/definition.md)
