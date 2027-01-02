# 永続化とイベント

| 項目 | 値 |
| --- | --- |
| 種別 | Concept |
| Version | 1.22.0 |
| 更新日 | 2027-01-02 |
| 関連 | [../specifications/data-integration.md](../specifications/data-integration.md), [../specifications/execution/fork-join.md](../specifications/execution/fork-join.md), [../reference/service-capacity.md](../reference/service-capacity.md) |

---

**Version 1.22.0（2027-01-02）**: テナントの一時停止中に取り出した開始・再開の work item を、捨てずに保留し、解除の後に適用するようにした。

**Version 1.21.0（2027-01-01）**: 待機に着いただけでは Engine から降ろさず、実行が休止したときだけ降ろすようにした。動いている実行への待機の再開は、所有している Worker が、ほかの Action の終わりを待たずに適用する。

**Version 1.20.0（2027-01-01）**: 続けるときに、定義の要約（`graphHash`）を、実行を受け付けたとき・checkpoint・いま読み込んだ定義の版の 3 つで比べるようにした。最初の開始でも、受け付けたときと同じ定義かを確かめる。

**Version 1.19.0（2027-01-01）**: 投影は、Worker が動かしている実行でも、保存済みの checkpoint だけから作るようにした。

**Version 1.18.0（2026-12-31）**: どこで止まっても、最後に保存したステップから続くようにした。checkpoint はステップごとに保存する。最初の待機より前で止まった実行を `Failed` にするのをやめ、失敗理由 `execution.interrupted` と `restartLost` を無くした。続けられない実行の扱いを理由ごとに書いた。

**Version 1.17.1（2026-12-31）**: Action に届く冪等キーと、配送ポリシーの扱いへのリンクを足した。

**Version 1.17.0（2026-12-27）**: ノードの完了の後の保存に失敗したときの扱い（やり直し、打ち切り、lease が切れた後の引き継ぎ）と、checkpoint から再開するときの検証を書いた。

**Version 1.16.0（2026-12-23）**: 何が正本かを、実行の記録（実行の状態・待機・checkpoint・work item）と投影（グラフ）に分けて書いた。削除した `execution_cursors` の記述を外し、Cancel の受理と終端の記録の分担を書き直した。

**Version 1.15.0（2026-12-21）**: 待機・再開・recovery・合流の記録から、グラフの書き込みを外した。グラフの書き込みが失敗しても、実行の状態・待機・checkpoint は残り、実行は進む。待機は checkpoint から作る。`Running` の実行の checkpoint は消さない。再開とキャンセルの前に、投影を待つのをやめた。

**Version 1.14.1（2026-12-21）**: 失敗などで Engine に残った実行は、同じ Worker が次の世代で取り直したときだけ続きに使い、そうでなければ降ろして、保存済みの checkpoint から載せ直すようにした。

**Version 1.14.0（2026-12-20）**: 実行の終端を、投影の更新ではなく、所有を持つ Worker の処理が記録するようにした。投影が失敗しても、実行は終端になり、分岐の子の終端は親へ届く。終端の checkpoint は、投影が最後のグラフを書いてから消す。

**Version 1.13.0（2026-12-20）**: 投影の途中でプロセスが止まっても、保存済みの checkpoint からグラフを追いつかせるようにした。投影の再試行と、失敗した実行の退避はやめた。

**Version 1.12.0（2026-12-19）**: 終端の実行の所有を手放すときも checkpoint の行を消すようにした。これまでは、Cancel で終端になった実行などに、所有の外れた空の行が残っていた。待機の再開を Engine に適用した後の記録（監査イベント `EventPublished` と状態）は、同じ実行へのキャンセルで打ち切らないようにした。打ち切ると、Engine だけが進み、再開の記録が抜けた `Completed` が残りえた。

**Version 1.11.0（2026-12-18）**: Engine に載っている実行の Cancel と、終端を書く投影の更新でも、所有の世代を確かめるようにした。これまでは、所有を失った Worker の Cancel が、ほかの Worker の終えた実行を `Cancelled` に書き換えうる既知の制約があった。終端で Engine に載っていない実行の Cancel は、試行の上限まで繰り返さずに終える。所有を取る前（テナントの解決・所有の獲得）の例外は、試行に数えずに戻し、所有の無い Worker が実行を `Failed` にしないようにした。物理 Fork の親を、合流の失敗や展開の上限で終端にするときも、所有を確かめ、既に終端の親は変えないようにした。キュー済みの開始・待機の再開の記録・物理 Join の完了・recovery が終端を書くときも、書く前に確かめる。既に終端なら、再開の監査イベントを残して書き直さない。

**Version 1.10.4（2026-12-17）**: checkpoint を消すかを、Engine の今の状態ではなく、同じトランザクションで書いた実行の状態で決めるようにした。`Running` を書いた直後に Cancel で Engine が終端になると、所有を持つ実行の行（所有の情報を含む）が終端の前に消えていた。

**Version 1.10.3（2026-12-16）**: 終わった実行に遅れて届いた `Running` の書き込みは、状態・グラフ・待機・checkpoint のどれも変えないようにした。終端を守る条件が実際の経路で働いていなかったので、完了した実行が動作中に戻りえた。

**Version 1.10.2（2026-12-16）**: 開始前の実行を `Cancelled` か `Failed` にするときも、所有を確かめるようにした。確かめていなかったので、所有を失った Worker が、ほかの Worker の進めた実行を終端にしうる不具合があった。

**Version 1.10.1（2026-12-16）**: Start のトランザクションに含まれるものを、実装に合わせて直した（カーソルと wait は受理の時点では書かない。work item の追加が含まれる）。挙動は変わらない。

**Version 1.10.0（2026-12-14）**: 分岐の合流の後の Action の途中で止まった親を、引き継いだ Worker が合流からやり直すようにした。合流の後に実行が残る既知の制約を外した。

**Version 1.9.1（2026-12-14）**: 1 つの Worker のプロセスの中で、同じ実行の所有を獲得してから解除するまでの処理を 1 つにした。同じプロセスの 2 つの並列の処理枠が同じ実行を処理すると、先に終わったほうの解放で所有の持ち主が空になっていた。

**Version 1.9.0（2026-12-13）**: 所有の獲得・延長・checkpoint の保存・解除を、世代を条件にした DB 上の 1 文にした。同じ世代で 2 つの Worker が所有しうる不具合を直し、所有を失った Worker が実行の状態を書かないようにした。

**Version 1.8.0（2026-12-11）**: 計画的な停止で、Worker が処理中の実行を待機か終端まで進めてから止まるようにした（ドレイン）。突然の停止との違いを書いた。

**Version 1.7.0（2026-12-10）**: HTTP の再開・イベント送信も `Resume` の work item に載せ、Worker が所有つきで動かすようにした。Service API が止まると実行が残る既知の制約を外した。

**Version 1.6.0（2026-12-09）**: 最初の待機より前でプロセスが止まった実行は、開始の work item を取り直したときに `Failed` にし、途中だったノードに失敗理由 `execution.interrupted` を残す。プロセスが止まったときの扱いを経路ごとに書いた。

**Version 1.5.8（2026-09-18）**: 未完了 work item が無い Claim は書き込みトランザクションを開かない。

**Version 1.5.7（2026-09-17）**: 終端では所有中でも runtime checkpoint 行を削除する。Wait / 物理 Join が無いステップ完了では KeepLoaded 書き込みを省略する。

**Version 1.5.6（2026-09-08）**: 暫定容量指針と負荷計測ガイドへの導線を追加。

Statevia は実行の進行を **PostgreSQL** 上の実行の記録と **event_store** で支えます。Engine 自体はインメモリで動きますが、Service API がトランザクション境界を持ち、開始・キャンセル・publish 等のミューテーションを durable に記録します。Wait で停止した実行はランタイムチェックポイントから hydrate でき、非同期の再開要求は耐久ワークキューで配送します。

チェックポイント本体は Application の **`IExecutionCheckpointStore`**（文書キー = `executionId`）経由でのみ扱います。現行実装は Postgres テーブル `execution_runtime_checkpoints` ですが、契約は RDB 行ではなく文書ストアとして定義しており、将来 MongoDB / DynamoDB 等へ差し替え可能な境界にしています。

## 何が正本か

- **実行の状態**（一覧・GET execution）: 実行の記録（`executions`）。待機（`execution_waits`）・checkpoint・work item も実行の記録で、実行を進める判断はこれだけを根拠にします
- **実行グラフ**（GET graph）: 投影（`execution_graph_snapshots`）。実行の記録から作る表示用の写しで、実行の状態より遅れることがあります。追いついたかは `GET /v1/executions/{executionId}` の `graphUpToDate` で分かります
- **定義**: `definitions` / `definition_versions`（immutable 版）
- **イベント履歴**: `event_store` への append（同一トランザクション内で実行の記録と整合）
- **Hosted Fork の親子リンク / Join 充足**: `execution_branches`（親の durable Wait ではない）

in-process の `GetSnapshot` はデバッグやコールバック経路向けであり、HTTP API の正本ではありません。

親の `GET …/graph` / `GET …/events` は、物理子を論理 1 実行に見せるため **GET 時合成**する。永続 snapshot / `event_store` への親への二重書き込みはしない（契約の詳細は [fork-join.md](../specifications/execution/fork-join.md)）。

## 開始とミューテーション

**Start** の受理は、ReadCommitted の 1 トランザクションで executions・空のグラフのスナップショット・event_store の `WorkflowStarted`・開始の work item（と必要なら command_dedup）をまとめて commit します。待機はこの時点では書かず、受理のあと Worker が queued Start を処理し、待機に着いたときに実行の記録として書きます（durable Wait が無ければ書きません）。同じ work item を取り直したときは、保存済みのステップ（`checkpoint_seq` が 1 以上の checkpoint）があれば、開始をやり直さずにそこから続け、無ければ最初から始めます。グラフはこの判断に使いません。

**Cancel** の受理は、Cancel を受け付けたフラグ（`cancel_requested`）と Cancel の work item を 1 つのトランザクションで書き、実行の状態とグラフは書きません。受理は所有を持たないので、書くと、並行する Worker が書いた終端を古い状態に戻しうるためです。終端は、work item を処理した、所有を持つ Worker が実行の記録として書きます（「待機とグラフ」の節の所有の説明）。待機の再開も、受理の後は work item を通して Worker が記録します。詳細な順序とフィールドは Specification を参照してください。

## プロセスが止まったとき

Engine はインメモリで動くので、実行を動かしているプロセス（専用の Worker か、Worker を内蔵した Service API）が止まると、途中だった Action も止まります。止まり方で、実行への影響が変わります。

| 止まり方 | 例 | 途中だった Action |
| --- | --- | --- |
| 計画的な停止（ドレインの上限時間の内に終わる） | デプロイ、台数を減らす | 最後まで動く |
| 計画的な停止（ドレインの上限時間を過ぎる） | 上限時間より長い Action の途中でのデプロイ | 途中で打ち切られ、ほかの Worker がすぐに引き継ぐ |
| 突然の停止 | 強制終了、プロセスやマシンの障害 | 途中で止まり、lease が切れた後にほかの Worker が引き継ぐ |

### 計画的な停止（ドレイン）

停止の合図（SIGTERM。`docker stop` など）を受けた Worker は、すぐには止まらず、次の順で処理中の実行を片付けてから止まります。これをドレインと呼びます。

1. 新しい work item を取るのをやめる。待っている work item は、ほかの Worker が処理する。
2. 動かしている実行を、待機（分岐の子を待つ親も含む）か終端まで進める。この間も、動かしている実行へのキャンセルは受け付ける。待機の再開は適用しない（新しい Action が始まり、ドレインが延びるため）。実行が降りるか所有を手放した後に、ほかの Worker が適用する。
3. 全部終わったら止まる。処理中の実行が無ければ、すぐに止まる。

待つのはドレインの上限時間（`Statevia:Runtime:Worker:DrainTimeout`、既定 5 分）までです。過ぎたら、残りの実行を打ち切り、所有と work item を手放してから止まります。ほかの Worker は lease が切れるのを待たずに引き継ぎます。引き継いだ後の扱いは、次の「途中で止まった実行の扱い」と同じです。

停止の設定と手順は [operations-docker.md](../guides/operations-docker.md#worker-を安全に止める) にあります。

### 途中で止まった実行の扱い

ドレインの上限時間を過ぎたときと、突然止まったときの扱いです。Worker は 1 ステップ進むたびに checkpoint を保存してから次の Action を呼ぶので、どこで止まっても、別の Worker が最後に保存したステップから続けます。

| 止まった時点 | 止まった後 |
| --- | --- |
| 開始を受け付けた後、最初のステップを保存する前 | Action はまだ 1 つも呼ばれていない。開始の work item を取り直した Worker が、最初から始める |
| ステップを保存した後、次の Action の結果を保存する前 | 保存済みの Action はやり直さない。結果の分からない Action だけを、同じ入力と同じ冪等キーでもう一度呼ぶ。`no-redeliver` の Action は呼ばず、結果不明の `Failed` にする |
| 待機を再開した後 | 再開を保存していれば、その続きから進む。再開は 1 回だけ適用され、監査イベント（`EventPublished`）も 1 件になる |
| 分岐を保存した後、子を作る前か途中 | 子の作成をやり直す。作成済みの子は作り直さないので、子は枝の数だけになる |
| 分岐の子が終わり、親が合流した後 | 合流を保存していれば、合流の続きから進む。合流は 1 回だけ起きる |
| キャンセルを受け付けた後 | Action を呼び直さずに `Cancelled` にする |

引き継ぐのは、lease が切れた後です（最大 1 分）。ドレインの上限時間を過ぎて止まった Worker は所有と work item を手放すので、すぐに引き継がれます。

止まった瞬間に動いていた Action は、もう一度動くことがあります。外部に副作用を残す Action は冪等に作るか、`no-redeliver` を宣言してください（[Action と Module の「Action が 2 回動く場合」](actions.md#action-が-2-回動く場合)）。

### checkpoint から再開するとき

Worker は、保存した checkpoint を確かめてから Engine に戻し（Restore）、受け付け済みのキャンセルがあれば先に反映して、続きを進めます（Run）。

- checkpoint に完了と記録された Action はやり直しません。
- 遷移と、保存済みの入力は評価し直しません。`now` を使う条件でも、止まる前に決まった遷移は変わりません。
- checkpoint に結果が無い Action は、保存した入力と同じ冪等キーで呼び直します。`no-redeliver` を宣言した Action は呼び直さず、結果不明（`action.outcome_unknown`）で実行を `Failed` にします（[execution-guarantees.md](../specifications/actions/execution-guarantees.md)）。

### 続けられない実行の扱い

checkpoint から続けられないときは、理由によって扱いを変えます。

| 理由 | 扱い | 失敗理由 |
| --- | --- | --- |
| 形式の版（`schemaVersion`）が、この Worker より新しい | 実行を変えず、試行に数えずに work item を戻す。新しい版の Worker が続ける（ログ `70022`） | なし |
| checkpoint が壊れている、形式の版が古い、定義の要約（`graphHash`）が、実行を受け付けたとき・checkpoint・いま読み込んだ定義の版の 3 つで一致しない。最初の開始では checkpoint を除いた 2 つを比べ、Action を呼ぶ前に止める | すぐに `Failed` にする | `execution.restore_failed` |
| 実行を開始したときの定義の版を戻せない | すぐに `Failed` にする | `execution.restore_failed` |
| Action の配送ポリシーを確かめられない（Module が読み込まれていないなど） | Action を呼ばずに work item を戻し、試行に数えて試し直す。上限に達したら `Failed` にする | `execution.restore_limit_exceeded` |
| 復元しても進まないことが続いた（Action が Worker のプロセスごと落とすなど） | 続けて 10 回（`Statevia:Runtime:Worker:MaxConsecutiveRestores`）復元しても、ノードが 1 つも新しく完了しなければ、次の復元をせずに `Failed` にする | `execution.restore_limit_exceeded` |
| そのほかの例外が続いた | work item の試行が 20 回（`Statevia:Runtime:Worker:MaxAttempts`）に達したら `Failed` にする | `execution.restore_limit_exceeded` |

- 失敗理由は、途中だったノードに付きます。途中のノードが無ければ、ログ（`30025`）にだけ残ります。
- キャンセルを受け付けていれば、どの理由でも `Failed` ではなく `Cancelled` にします。
- 分岐の子なら、同じトランザクションで親へ知らせます。親は、子の Action が失敗したときと同じく、終わっていない兄弟をキャンセルして `Failed` になります。
- 復元の回数は、ノードが新しく完了すると 0 に戻ります。待機か分岐の合流待ちだけが残っている実行の復元は、Action を呼び直さないので数えません。

形式の版が変わる更新では、先に実行を終わらせてください（[手順](../guides/operations-docker.md#checkpoint-の形式が変わる版へ更新する)）。

### 保存に失敗したとき

ノードが完了するたびに、Worker は checkpoint を保存してから次の Action を始めます。この保存が DB の障害などで失敗したら、次の Action を始めずに、間隔を空けて 4 回までやり直します（間隔の合計は約 9 秒。接続の時間切れを待つ分だけ延びることがある。ログ `70413`）。

やり直しても失敗したら、Worker はその実行を打ち切って Engine から降ろします（ログ `70414`・`70021`）。所有と work item は手放さず、lease が切れるのを待ちます（最大 1 分）。その後の扱いは「突然の停止」と同じで、別の Worker が最後に保存したステップから続けます。保存できなかった Action は、もう一度動くことがあります。

実行が終端に着いたときの保存と、グラフの更新の失敗は、この扱いになりません。

## 待機とグラフ

`execution_waits`（EventWait の durable wait）は、実行の状態・checkpoint と**同一トランザクション**で書きます。中身は checkpoint の待機から作り、グラフからは作りません。待機が変わるステップで書き、再開した待機と終端の実行の待機は消します。待機が変わらないステップでは、実行の状態と checkpoint だけを 1 つの文で書きます。

グラフ（`execution_graph_snapshots`）は表示用の投影で、このトランザクションには入れません。コミットの後に、投影が保存済みの checkpoint だけから書きます。Engine のメモリからは作らないので、Worker が止まっても、画面のグラフが保存された事実より先へ進んでいることはありません。発行する Action は呼ぶ前に保存されるので、動いている Action のノードもグラフに出ます。待機に着いた直後や再開した直後は、画面のグラフが実行の状態より少し遅れることがあります。グラフの書き込みが失敗し続けても、待機・再開・分岐・合流は進み、実行は終端になります。グラフを実行の記録と一緒に書くのは、開始を受け付けたときの空のグラフと、Engine の終端を通らずに終端にするとき（開始前の Cancel、続けられない実行）だけです。

`execution_work_items` の kind は **Start / Resume / Cancel** です（Delay 期限も `Resume` + `mode=event`）。複数の API プロセスは PostgreSQL の `FOR UPDATE SKIP LOCKED` により同一項目を同時処理しません。未完了 item が無い Claim は EXISTS のみで、空の UPDATE トランザクションは開きません。1 ワーカープロセスは `Statevia:Runtime:Worker:MaxConcurrency`（既定 1）まで Start / Resume を同時処理し、Cancel は独立ループです。同一プロセスが Engine に載荷済みなら Cancel は先に Engine `CancelAsync`（Action CT と次遷移抑制）を呼び、その後 AwaitLoad を IRQ します。処理中は work item lease と checkpoint 所有 lease を heartbeat 延長します。非 Wait Running が無い無進捗が `NoProgressTimeout` を超えると Unload し work item を Complete します（実行行は当面 Running）。続けられない実行は「続けられない実行の扱い」のとおり終端にして work item を Complete し、未分類の例外は `MaxAttempts`（既定 20）で止めます。所有獲得失敗は上限に含めず、claim で増えた `attempts` を戻して Release します。所有を取る前の例外（テナントの解決や所有の獲得での DB の障害など）も同じく上限に含めず、実行を `Failed` にせずに戻します（ログ `70019`）。回数の上限は無く、5 秒ごとに試し直し、そのたびにログ `70019` が出ます。毎回同じ例外になる場合（DB の障害ではなくデータの不整合など）は止まらないので、同じ work item の `70019` が続くときは原因を調べてください。`Failed` を書けるのは、所有を持つ Worker だけです。テナントが一時停止中の Start / Resume は、試行回数に数えずに保留し、解除の後に適用します。アーカイブ済みなら適用せずに終え、Cancel はどちらでも適用します（[security-runtime.md](../specifications/platform/security-runtime.md#受け付け済みの処理非-active)）。投影キューは現状グローバル直列です。

実行中の所有正本は `execution_runtime_checkpoints` の `owner_worker_id` / `lease_until` / `owner_generation` です。`lease_until` は recovery 検討のトリガに過ぎず、排他は **`owner_generation`（世代）を条件にした更新（fencing）** で担保します。所有の操作は、どれも DB 上の条件付きの 1 文です。

- **獲得**: 所有者がいない、自分が所有者、または lease が切れているときだけ所有者を書き、世代を 1 上げる。2 つの Worker が同時に獲得しようとしても、後の文は先の文のコミットを待ってから条件を評価し直すので、同じ世代で 2 つの Worker が所有することはありません。所有者はプロセスで共通の Worker の識別子なので、同じプロセスの中の重なりは DB では止められません。Worker はプロセスの中で、同じ実行の所有を獲得してから解除するまでの処理を 1 つだけにし、同じプロセスのほかの並列の処理枠（`MaxConcurrency` で決まる）が同じ実行を処理中なら、獲得せずに work item を試行回数に数えずに戻します（ログ `70017`。同じ親への `child.completed` が続けて届いたときなど）
- **延長・checkpoint の保存・解除**: 手元の世代と DB の世代が一致するときだけ書く。一致しなければ何も書かず、失敗として返す
- **recovery**: `ExecutionOwnershipRecoveryHostedService` が、lease の切れた所有を `FOR UPDATE SKIP LOCKED` で取り、同じ文で所有者を外して世代を 1 上げ、`Resume mode=recovery` を enqueue します（Wait イベントは消費しない）

ハートビートが失敗した Worker はローカル実行を即停止します。所有中の Worker が実行の記録（実行の状態・待機・checkpoint）を書く経路（ステップごとの保存、Fork の展開の保存、合流した親の更新、開始前の実行を `Cancelled` にするとき、続けられない実行を終端にするとき、物理 Fork の親を合流の失敗や展開の上限で終端にするとき）は、同じトランザクションの中で、コミットの前に世代を確かめて所有の行をロックします。世代が変わっていれば（ほかの Worker が引き継いだ後なら）トランザクションをまるごと戻し、ローカル実行を捨てて work item を試行回数に数えずに戻します（ログ `70016`）。これらの経路では、所有を持ち続けている間に世代が変わっても、引き継いだ Worker の記録が元の Worker の書き込みで上書きされることはありません。Engine に載っている実行の Cancel と、Worker が見つけた終端の記録も、書き込みのトランザクションの最初に、実行の行と所有の行をこの順でロックして確かめます。

- Worker の Cancel は、処理の入口で所有の世代を控えます。所有が無ければ、子への Cancel の連鎖も Engine の変更もせずに、work item を試行回数に数えずに戻します（ログ `70016`）。
- 実行が終端でなく世代が一致すれば、終端を書きます。終端でないのに世代が違うか、所有の行が無ければ、所有を失ったものとして何も書きません。
- 実行が既に終端で、所有の行が無いか世代が違えば、後始末は済んだか、別の持ち主か投影が行うので、状態と待機は変えません。Cancel は、状態が `Cancelled` で `WorkflowCancelled` がまだ無いときだけ、監査イベントを足します。同じ Worker の終端の記録が先に `Cancelled` を書いた場合に、監査イベントを失わないためです。
- 待機の再開の記録、物理 Join の完了、recovery の復元で Engine が終端まで進んでいたときも、終端を書く前に同じ確かめをします。実行が既に終端なら状態は書き直さず、受け付けた再開の監査イベント（`EventPublished`）だけを残します。このとき所有の行が無くても、世代が違っても、所有を失ったとはみなしません。別の経路が先に終端を書き、checkpoint まで消えている場合があるからです。
- 待機の再開を Engine に適用した後の記録は、同じ Worker に届いた同じ実行への Cancel では打ち切りません。記録を終えてから Cancel を適用し直します。記録には上限時間（ドレインの上限時間で打ち切るときの後片付けと同じ 10 秒）があり、超えたら試行回数に数えて work item を戻します。
- 動いている実行への待機の再開は、所有している Worker だけが適用します。ほかの Worker は、所有の lease が有効な間、その実行の `Resume` の work item を取りません。再開の work item は、待機を閉じたステップを保存してから終えるので、途中で Worker が止まっても再開は失われません（[wait-cancel.md](../specifications/execution/wait-cancel.md)）。
- 終端で Engine に載っていない実行の Cancel は、Engine に載せずに終えます。所有の獲得が作った空の checkpoint は、所有を手放すときに消えます。
- 終端の記録は、実行の状態、待機の削除、終端の checkpoint、親への通知を、1 つのトランザクションで書きます。グラフは書きません。記録が済んだら Engine から降ろし、終端の checkpoint からの投影をキューに積みます。投影は、最後のグラフを書いたトランザクションで checkpoint の行を消します。その前にプロセスが止まっても、追いつきが仕上げます。
- Cancel を記録した後に、動いていた Action のノードが終わることがあります。Worker は、所有を手放す前に、動いているノードと、取り消しで閉じている途中の待機が終わるのを最長 3 秒待ち、終端の checkpoint を取り直して、その結果も最後のグラフに残します。取り消しに応じない Action が 3 秒を過ぎても動いていれば、結果が分からないので、そのノードは未完了のまま残ります（ログ `30035`）。同じ所有の間に別の経路が違う終端（合流の失敗の `Failed` など）を書いていたら、取り直さず、先に書かれた終端とグラフを残します。
- 失敗などで所有を手放した後も Engine に残った実行は、同じ Worker がすぐ次の世代で取り直したときだけ続きに使います。間に別の所有が入っていれば降ろし、保存済みの checkpoint から載せ直します（ログ `30037`）。取り直されないまま 10 分を過ぎたものは、Worker が 1 分ごとの掃除で降ろします。残っている間に待機に着いたときは、手放したときの世代のままなら保存し、別の所有が入っていれば何も書かずに降ろします。途中の進みは投影しません。
- 待機の再開を適用した後、次の待機で休止したか Fork に着いて、先に Engine を降ろしていれば、その保存を正とし、状態は書き直しません。降りた Engine の保存済みの checkpoint や、まだ動いている Engine が、再開した待機を未完了のまま持っていれば、再開の結果はどこにも残っていないので、適用済みとは記録せず、保存済みの断面からやり直します（ログ `30040`）。
- 合流の失敗と、Fork の展開の上限で親を終端にするときは、読んだグラフを書き戻しません。まだグラフに反映していない checkpoint があれば、終端を書く前に反映します。反映に失敗しても、ログ（`30039`）に残して終端にします。このときグラフは古いまま残ります。

開始前の Cancel では、同じトランザクションで、実行が終端でないことと、正当な runtime checkpoint が無いことも確かめ直します。開始前でなくなっていれば何も書かず、終端ならその扱いに、動いていれば Engine に載せてから行う Cancel に進みます（ログ `30030`）。

DelayWait 期限は `DelayWaitSchedulerHostedService` が `FOR UPDATE SKIP LOCKED` で wait を排他 claim し、同一トランザクションで wait 削除と `Resume mode=event` を投入します。これらの HostedService は既定では Service API 内で動きますが、`Statevia:Runtime` で無効化し `dotnet/service/runtime` の Scheduler / Worker へ分離できます。

checkpoint はステップごとに保存します。Unload は、休止（待機か Join 待ちだけが残る）・打ち切り・終端に限定します。待機に着いても、ほかの Action が動いていれば降ろしません。終端では、最後の断面を checkpoint に保存し、投影がグラフを書いた後に行を削除します。結果の分からない Action は再実行されうるので、Action 側の冪等（または適用済み検知）を前提とします。

## runtime checkpoint の保存と寿命

ノードが完了するたび、待機に着くたび、再開・合流のたびに保存します。保存が終わるまで、次の Action は呼びません。

- **OwnedLease（Worker 所有）は同列にしない**。行を消すのは、実行が終端のときの次の 3 つだけで、どれも Engine の今の状態では決めない。(1) 終端の checkpoint のグラフが反映済みだと確かめた投影（持ち主がいなくて、読んだ後に保存し直されていないとき）。(2) 終端の実行の所有を手放すとき（世代が一致し、中身を保存していないとき。所有の獲得が作った空の行を残さないため）。(3) Engine の終端ではない終端（開始前の Cancel、続けられない実行、合流の失敗、展開の上限）を書いたトランザクション。終端の実行に残る行は、必ず終端の checkpoint になる。`Running` の間は行を消さない。行は所有の情報も持つので、消えると、所有を失ったのと見分けられないため。

Hosted Fork の詳細は [fork-join.md](../specifications/execution/fork-join.md)。

## Hosted Fork と耐久

- Fork 展開・子 Start・親子リンクは `execution_branches` と work item で耐久化する。展開一時失敗はリトライし、上限後に親 Failed。
- 子終端は親向け予約 Resume（`statevia.event.child.completed`）で起こし、Join を再評価する。
- ネスト Fork も同一経路で再帰分割する。
- 親の runtime checkpoint の寿命は上の節に従う。`BeginOwnedSession` の seed `{}` は lease 用であり hydrate 正本にしない。未 Start の Cancel はこの seed / 欠落 checkpoint を Import せず、投影を `Cancelled` にして残 Start work item を Complete する。
- 合成読みモデルの辺規則（枝先頭のみ Fork、内側 Join→外側は Next）は [fork-join.md](../specifications/execution/fork-join.md) を正とする。

## 次に読むもの

- データ連携契約: [specifications/data-integration.md](../specifications/data-integration.md)
- Fork / Join（物理子・合成読みモデル）: [specifications/execution/fork-join.md](../specifications/execution/fork-join.md)
- DB スキーマ参照: [reference/database-schema.md](../reference/database-schema.md)
- Event Store の設計判断: [decisions/event-store.md](../decisions/event-store.md)
- 暫定容量指針: [reference/service-capacity.md](../reference/service-capacity.md)
- 負荷・耐久計測: [guides/capacity-load-testing.md](../guides/capacity-load-testing.md)
