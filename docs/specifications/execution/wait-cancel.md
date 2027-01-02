# Wait / Cancel 仕様

| 項目 | 値 |
| --- | --- |
| 種別 | Specification |
| Version | 1.6.7 |
| 更新日 | 2027-01-02 |
| 関連 | [fsm.md](fsm.md), [../definition.md](../definition.md), [fork-join.md](fork-join.md), [concepts/execution-model.md](../../concepts/execution-model.md) |

---

## Normative 要約

- **MUST**: Wait は許可イベントのいずれかが発生するまで実行を一時停止する。各 Wait ノードは一度だけ Resume できる。
- **MUST**: 再開の正本は **ノードスコープ**（`executionId` + `nodeId` + `eventName`）。HTTP では `POST …/nodes/{nodeId}/resume`、`resumeKey` = イベント名。
- **MUST**: Wait の遷移先は、Engine がそのノードの再開に使ったイベント名で route table を引いて決める。状態の実行器が返す output の形には依らない。遷移先が決まらない Wait（イベントを待たずに完了した、など）は実行を **Failed** にする（Running のまま止めない）。
- **MUST**: `POST /v1/events` は Principal と `executions.write` 必須。不足は **403**。成功は **204**（0 件でも）。
- **MUST**: Cancel は協調的とし、エンジンは状態実行を強制終了してはならない。
- **MUST**: `Cancelled` 事実は実行が実際に停止したときのみ発行する。durable Wait の Persist / Unload（park）直後に同じ Wait を `Cancelled` 完了してはならない。
- **SHOULD**: 依存状態はキャンセル伝播の対象とする。
- **禁止**: 利用者向け文書に `exit` 語彙を出さない。

---

**Version 1.6.7（2027-01-02）**: テナントが一時停止中かアーカイブ済みのときの、再開と Cancel の扱いを書いた。停止中に取られた再開を捨てず、解除の後に適用する。

**Version 1.6.6（2027-01-01）**: 1 つの実行が待機と動いている Action を同時に持つときの扱いを書いた。待機に着いただけでは Engine から降ろさず、動いている実行への再開は、所有している Worker がほかの Action の終わりを待たずに適用する。

**Version 1.6.5（2026-12-31）**: 再開の適用を、checkpoint・待機・監査イベントの 1 つのトランザクションで保存することと、その後に止まった場合の続け方を書いた。`restartLost` を無くした。

**Version 1.6.4（2026-12-20）**: 終端では、最後のグラフを書き終えてから checkpoint を破棄することを書いた。

**Version 1.6.3（2026-12-18）**: Worker の Cancel は実行の所有を持つ Worker だけが適用すること、既に終端の実行では状態を変えないこと、`Cancelled` で監査イベントが無ければ 1 件だけ足すことを書いた。

**Version 1.6.2（2026-12-16）**: 受理で立った `cancelRequested` は、その後の投影の更新でも、完了と行き違っても戻らないことを書いた。

**Version 1.6.1（2026-12-14）**: 開始前に Cancel した実行が分岐の子なら、同じトランザクションで枝を `Cancelled` にして親へ知らせることを書いた。

**Version 1.6.0（2026-12-10）**: HTTP の再開（`POST …/nodes/{nodeId}/resume`）とイベント送信（`POST …/events`）を「受け付け」に変えた。永続化した待機と照合して `Resume`（`mode=event`）の work item を積み、204 を返す。Engine での適用は Worker が行い、Service API が止まっても実行は残らない。Worker は適用の直前に照合をやり直し、待機がもう無ければ何もせずに終える。終端済みの実行へのイベント送信は 422 から 204 に変わった。

**Version 1.5.13（2026-12-09）**: HTTP の再開（`POST …/nodes/{nodeId}/resume`・`POST …/events`）の後は Service API のプロセスが所有なしで実行を動かすこと、Service API が止まると実行が Running のまま残ること（既知の制約）を書いた。

**Version 1.5.12（2026-11-23）**: 集合配送（`POST /v1/events`・Builtin `event.publish`）は、Project の所属と実行リソース許可の範囲に入る購読だけを照合する。範囲の外の購読は黙って除く。Subscribe による子→親の合成は、発行した実行の開始者が所属する範囲でだけ届く。

**Version 1.5.11（2026-11-20）**: Cancel の 204 は受理のみで、Engine に実行が無くても未開始でも 422 にならないことを明記する（契約は変えない）。

**Version 1.5.10（2026-11-04）**: Wait の遷移先は Engine が記録した再開イベントで決める（output の `event` に依らない）。遷移先が決まらない Wait は実行を Failed にする。

**Version 1.5.9（2026-09-30）**: 購読候補の GET と、Studio 実行一覧からの集合配送を追記する。ノード Resume は詳細の副経路。

## Wait（待機）

Wait は定義の許可イベントのいずれかが発生するまで状態実行を一時停止します。

- Wait は待機スコープを導入します（実行グラフ上は 1 Wait ノード = 1 待機）。
- Resume は同じ状態実行を継続します。
- 各 Wait は一度だけ再開できます。
- **定義**: `wait.events`（states）または nodes の `events`。コンパイル結果は **`WaitEventRouteTable`**。
- **再開正本**: Engine `ResumeWaitNode(executionId, nodeId, eventName)`。Wait の State は、Engine が待機（Waiting）のノードとして持つ。実行器は呼ばず、並列枠も取らない。
- **耐久配送**: `execution_work_items` の `Resume`（`mode=event`）は worker が checkpoint を hydrate した上でこの再開正本を呼び出す。HTTP Resume（`POST …/nodes/{nodeId}/resume`）と互換シム（`POST …/events`）も、受け付けの時点で永続化した待機（`execution_waits`）と照合し、同じ `Resume`（`mode=event`）の work item を積んで 204 を返す（Engine は載せない）。204 は「受け付けた」を表し、応答の直後には待機がまだ残って見えることがある（Worker の poll 間隔の範囲で反映される）。冪等キー（`X-Idempotency-Key`）の記録と work item の追加は 1 つのトランザクションで行う。冪等キーは work item に写さない（Action の途中で Worker が止まった後に取り直した同じ work item を、適用済みとして終えないため）。受け付けた Actor と相関 ID は work item に写し、Worker が `EventPublished` に残す。Worker は適用の直前に、checkpoint から載せた実行グラフで待機を照合し直し、指す待機がもう無い（同じ待機への 2 つ目、別の入口の再開、別の待機へ進んだ後）ときは、`EventPublished` も残さずに work item を終える（再試行しない、実行を失敗にしない）。再開の適用（待機を閉じるステップ）は、checkpoint・待機・`EventPublished` を 1 つのトランザクションで保存する。その後に Worker が止まり、同じ work item を取り直したときは、再開済みと分かるので再開をやり直さず、保存した続きから進める（ログ `30042`）。どの入口で再開しても、その後の実行は Worker が所有つきで動かし、Worker が止まれば所有の lease が切れた後に recovery で引き継がれる（[durability.md の「プロセスが止まったとき」](../../concepts/durability.md#プロセスが止まったとき)）。Worker は Start / Resume をプロセス内 `Statevia:Runtime:Worker:MaxConcurrency`（既定 1）まで同時に claim し、Cancel と、自分が動かしている実行の待機の再開は、それぞれ独立したループで処理する（次の「動いている実行への再開」）。未完了 item が無い Claim は EXISTS のみ（空 UPDATE なし）。poll 間隔は 1 秒。処理中は work item / checkpoint 所有の lease を heartbeat 延長する。非 Wait Running が無い無進捗が `NoProgressTimeout`（既定 10 分）を超えたら Unload して work item を Complete する（長い Action は対象外）。プロセス死亡時は heartbeat 停止後に checkpoint `lease_until` 切れを Scheduler が検知し、`Resume mode=recovery` で再割当する。投影キューはグローバル直列のままなので、Worker 並列でも投影は遅延し得る。
- **checkpoint**: ステップ完了ごとに runtime checkpoint を更新する。待機に着いたステップも、ほかのステップと同じく、待機（`execution_waits`）と checkpoint を 1 つのトランザクションで保存する。待機に着いただけでは Unload しない。実行が休止したら（発行済みが 0 で、待機か Join 待ちだけが残ったら）、Engine から Unload し所有を解放する（ログ `30044`）。Wait は Engine が持つ待機のノード（Waiting）なので、Unload しても Checkpoint にそのまま残る。Unload は、休止（発行済みが 0 で待機か Join 待ちだけが残る、または `ParkAsync` の完了）・打ち切り（`Abort`）・終端の実行にだけ許し、それ以外は拒否する。呼び出し中の Action は `ExecutionUnloadException` で打ち切り、そのノードは未完了のまま残る。`ExportCheckpoint` が null でも、既に Persist した waits / subscriptions を空や `Cancelled` 終端で消してはならない。終端では、最後のグラフを書き終えてから checkpoint を破棄する。
- **動いている実行への再開**: 1 つの実行が、待機と動いている Action を同時に持つことがある。再開を適用できるのは所有している Worker だけなので、その Worker が Action の終わりを待たずに、載っている Engine へ適用する。`MaxConcurrency` の枠は使わない。再開の work item は、待機を閉じたステップを保存してから Complete する（ログ `70023`）。適用する前に実行が降りたか、保存できなかったときは、試行に数えずに戻して取り直す（ログ `70024`）。同じ実行の複数の再開は、それぞれ適用して、それぞれ `EventPublished` を残す。ほかの Worker は、所有の lease が有効な間、その実行の `Resume` を claim しない。ドレイン中の Worker は再開を取らない（新しい Action が始まり、ドレインが延びるため）。その再開は、実行が降りるか、所有が手放された後に適用する。
- **テナントの停止中の再開**: 受け付けた再開を Worker が取ったとき、テナントが一時停止中なら、適用せずに保留し、停止を解除した後に適用する（最大で約 1 分遅れる）。Delay の期限と、分岐の子の終わりの通知も同じ。アーカイブ済みなら適用せずに終える。Cancel はどちらの状態でも適用する（[security-runtime.md の「受け付け済みの処理」](../platform/security-runtime.md#受け付け済みの処理非-active)）。
- **DelayWait**: 期限到達時は `Resume mode=event` を enqueue し、`eventName` は固定の `statevia.event.delay.completed`（`ExecutionWaitEventNames.DelayCompleted`）。`allowed_events` の先頭要素は使わない。
- **許可外イベント・非アクティブ Wait・不明 nodeId**: 422（`ApiValidationException`）。HTTP では受け付けの時点で、永続化した待機と照合して返す（Engine の判定と同じ条件: ノード ID は大文字・小文字を区別せず、イベント名は前後の空白を落として大文字・小文字を区別しない）。
- **遅い Resume**: 投影がすでに終端（Completed / Failed / Cancelled）なら 204（hydrate しない、積まない）。イベント送信も同じく 204。HTTP は checkpoint を見ないので、checkpoint が無い不整合は Worker の適用の失敗になる（試行の上限に達すると、実行を `Failed` にする）。
- **FSM の事実**: 待機解消後に状態実行が正常終了すると、JoinTracker 等へ渡す事実は **`Completed`**。次状態の解決は **イベント名 + route table**（[fsm.md](fsm.md)）。
- **遷移先**: 再開で受けたイベント名は、完了した Wait のノードの output（`{ "event": イベント名 }`）に入り、Checkpoint に残る。Engine はこの `event` で route table を引いて次の State を決める。Wait の State に実行器は要らない。
- **遷移先が決まらないとき**: 再開イベントが分からない（状態がイベントを待たずに完了した）、またはイベントが route table に無いときは、実行を Failed にしてログ（EventId 50021）を残す。
- **監査**: 復元した Wait の完了 output には `{ "event": "<eventName>" }` が載る。

### PublishEvent 互換シム

`POST /v1/executions/{id}/events` は **非推奨の互換経路**である。条件を満たせば、その待機への再開（`nodeId` + 唯一の許可イベント）として受け付ける。

| 条件 | 結果 |
| --- | --- |
| アクティブ Wait がちょうど 1 ノード、かつ許可イベントがちょうど 1 件、かつ `name` がそのイベントと一致 | その待機への `Resume` の work item を積んで 204（適用は Worker の `ResumeWaitNode` 相当） |
| 上記以外（複数 Wait / 複数 events / イベント不一致 等） | **422** |

Fork 並列 Wait や複数イベント Wait では必ず Resume（nodeId + eventName）を使う。

### Hosted 物理 Fork での配送

Hosted では分岐が物理子 execution になるため、分岐上の Wait へのイベント／Resume は**子の `execution_id`** を正とする。親 ID 宛てに届いた場合は子へ解決し、解決不能なら 422。topic ingress（Subscribe）も購読行の子 `execution_id` を用いる。表示用の親イベントタイムライン合成とは別関心である（[fork-join.md](fork-join.md)）。

### Topic / key ingress（Subscribe）

`POST /v1/events` は `{ topic, key?, payload? }` を受け付けます（`topic` 必須。`event` は送らない）。Principal と **`executions.write`** が必須です。不足は **403**（`PERMISSION_DENIED`）で、Resume work item を積みません。照合は現在テナントの購読だけです（他テナントへは乗りません）。照合は `execution_wait_subscriptions` で、正規化後の **topic かつ key の厳密一致**です。`key` 省略・空白は `""` です。照合するのは、呼び出し元が購読の実行の定義の Project に executor 以上で所属し、User / ServiceAccount ならその定義が実行リソース許可に入る購読だけです（実行へのイベント送信・再開と同じ Live の判定）。範囲の外の購読は黙って除きます。範囲に入る各購読の `resume_event_name` で Resume ワークを投入し、対象が 0 件でも、範囲の外を除いても `204 No Content` を返します。`payload` は将来の Wait 入力拡張のため受理しますが、この段階では再開値に反映しません。builtin `event.publish` も同じ `IEventIngressService` を呼び、HTTP を踏まずに同一の照合へ届きます。このとき範囲を判定するのは、発行した実行を開始した Principal です（定期実行は run-as、子のワークフローは親の開始者）。開始者が無効化・削除されていれば照合しません。

Wait 定義側は `wait.subscribe`（topic 必須・key 任意・next 必須）。Signal モード（`wait.events` のみ）は本 API の対象外で、execution-scoped Resume を使います。

候補の列挙は `GET /v1/event-subscriptions`（`executions.read`。呼び出し元が閲覧できる実行の購読の一意な topic / key、最大 500。displayId / nodeId は返さない）。Studio の実行一覧はページ操作から `POST /v1/events` を呼ぶ（行ボタンや詳細フォームではない。payload は送らない）。ノード Resume は実行詳細の副操作で、この実行だけを内部イベント名で再開する。

Subscribe は入れ子ワークフローの **公式な子→親 Resume ではない**。同じ topic / key を子や外部が発行すれば親 wait を進められる、という合成にすぎません。一致した購読が複数あれば **1:N** で再開します。1:1 に抑えたい場合は作者が key を十分一意にしてください。発行が届くのは、発行した実行の開始者（外部からの HTTP なら呼び出し元）が executor 以上で所属する Project の待機だけです。別の Project の待機は、同じ topic / key でも再開しません。専用 Action `execution.resume` は提供しません。

## Cancel（キャンセル）

- キャンセルは協調的です。
- エンジンは実行中の状態を強制終了しません（スレッド abort やプロセス kill はしない）。
- 協調 Cancel は実行中 Action に渡した `CancellationToken` をキャンセルする。`Task.Delay(ct)` する Action は残り時間を待たずに抜ける。
- Action が CT を無視して `Completed` で戻っても、Cancel 適用後は次ノードへ進まない。実行は `Cancelled`。
- CT を無視する外部 I/O は戻りを待ったうえで次遷移せず `Cancelled` にする。
- Cancelled は実行が実際に停止したときにのみ発行されます。
- 依存状態は自動的にキャンセルされます。
- Hosted で親を Cancel した場合、未終端の物理子へ Cancel work item をカスケードする（[fork-join.md](fork-join.md)）。
- `POST /v1/executions/{id}/cancel` は受理のみで **204** を返す（enqueue）。新パスは無い。投影の `cancelRequested` は **受理時点**で立って以後は戻らず、`CANCELED`（投影は `Cancelled`）は Worker の適用後になる。Engine に実行が無くても、未開始でも、HTTP の Cancel は 422 にならない（[../api-http.md](../api-http.md) §3.8）。
- 同一プロセスが Engine に載荷済みのとき、Worker は Engine `CancelAsync` を先に呼び、その後 AwaitLoad を IRQ する。IRQ だけでは完走させない。
- HTTP Start のあと、最初のステップを保存する前（保存済みの checkpoint が無い）でも、Worker は hydrate せず投影を `Cancelled` にし、Cancelled 事実を発行する。残 Start work item は Complete し、後続の `engine.Start` は走らない。分岐の子なら、同じトランザクションで枝を `Cancelled` にして親へ子の終端を知らせる（[fork-join.md](fork-join.md)「Hosted での集約」）。未 Start 終端と実行中停止は別契約である。
- 204 時点では Cancelled 事実を発行しない。
- Cancel を適用するのは、実行の所有を持つ Worker だけである。所有が無ければ（待機で手放した直後など）、何も変えずに work item を戻し、所有を取り直してから適用する（[durability.md](../../concepts/durability.md)）。
- 適用の時点で実行が既に終端なら、状態・グラフ・待機は変えない。`Completed` などと行き違った Cancel は、`cancelRequested` が残るだけになる。状態が `Cancelled` で `WorkflowCancelled` がまだ無いときだけ、監査イベントを 1 件足す。終端で Engine に載っていない実行の Cancel は、再試行せずに終える。

## 状態

- 待機状態は再開されるまで完了しません。
- すべてのアクティブな状態が待機中の場合、ワークフローは一時停止とみなされます。
- Read model の未完了 Wait ノード status は **`WAITING`**（`allowedEvents` を UI 表示に利用）。
