# Fork / Join 仕様

| 項目 | 値 |
| --- | --- |
| 種別 | Specification |
| Version | 1.8.4 |
| 更新日 | 2026-12-27 |
| 関連 | [fsm.md](fsm.md), [../definition.md](../definition.md), [wait-cancel.md](wait-cancel.md), [execution-graph.md](execution-graph.md), [../../concepts/durability.md](../../concepts/durability.md), [../../reference/database-schema.md](../../reference/database-schema.md) |

---

## Normative 要約

- **MUST**: 定義時、各 Fork 枝は **Fork（Start）–任意ノード–Join（End）の単一 Definition** である。兄弟 Body は互いに素。Join 供給は `next` / `wait.events` / `edges` の 1 経路（`error` は供給に数えない）。詳細は [definition.md](../definition.md) §2.2 / §4。
- **MUST**: Fork / Join は**制御ノード**であり、通常の状態（State）ではない。
- **MUST**: Fork / Join の契約（Join の成立・Context の引き継ぎとマージ・兄弟参照不可）は実行形態を問わない。Hosted Runtime と Engine 単体で同じ定義は同じ結果になる。
- **MUST**: Join は、Fork のすべての枝が Join に入るまで次へ進んではならない。`join.all` は待つ枝の先頭の状態名で、各枝は最後の状態が `next` などで Join に入った時点で記録される。2 ノード以上の枝でも、先頭の完了だけでは Join は成立しない。
- **MUST**: Join の input は「枝の先頭の名前 → Join に入った状態の output」の辞書である。
- **MUST**: **Hosted Runtime** では Fork 到達時に各分岐を**物理子 execution** として展開する（論理 Fork 互換フラグは設けない）。
- **MUST**: 各枝は、Fork 到達時点の親の `$.vars` / `$.states` を引き継ぐ。枝のどのノードからでも、Fork 前の値を親と同じパスで読める。
- **MUST**: **Join 前**は同一 Fork の兄弟分岐同士が互いの `$.states…` / `$.vars…` / Context を参照してはならない（兄弟が Join 前に書いた値は見えない）。
- **MUST**: **Join 後（成功）**は、各枝が**書いた** `vars` のパスと**完了した**状態だけを親 Execution Context へマージし、親の後続から `$.states.<Name>.output` 等を解決できること。引き継いだだけの値は戻さない。同じパス・重なるパスは**枝の完了順で後勝ち**（Failed にしない）。
- **MUST**: 枝の中の `$.sys.execution.id` は親（論理実行）の ID である。
- **MUST**: 親の `GET …/graph` / `GET …/events` は、UI が物理分割を意識しないよう **GET 時に論理 1 実行へ合成**する（永続への二重書き込みはしない）。
- **MUST**: `GET /v1/executions` の `items` と件数は、`execution_branches.execution_id` に無いルート execution のみとする。
- **SHOULD**: Fork は定義上で並列開始する状態集合を明示する。

---

## Fork

Fork は複数の状態を同時に開始します。

例：A -> Fork -> [B, C]

### Hosted Runtime（物理子 execution）

Hosted（Service API / Runtime Worker）では、親が Fork に到達すると Runtime が次を行う。

1. 各分岐先頭に対し子 `executionId` を作成し、親子リンクを **`execution_branches`** に永続化する。
2. 親の `ExecutionSecuritySnapshot` を子へ**継承**する（初版は再評価しない）。
3. 各子へ `Start` work item を enqueue する（`InitialState` = 分岐先頭、input は親の Context で評価済みの写像）。
4. 親は分岐本体を自インスタンスでは走らず、Join 待ちに入る（Unload 可）。

#### 識別子: `forkNodeId`（DB: `fork_node_id`）

Hosted 物理 Fork では、**1 回の Fork 到達（並列エピソード）**を相関する正本キーが `forkNodeId` である。第三の宇宙を増やさず、親実行グラフに既に存在する **Fork 到達ノードの `nodeId`** をそのまま使う。

| 識別子 | 何を指すか | 循環での性質 |
| --- | --- | --- |
| 定義の状態名（`nodeName` / `join_state` / `branch_state`） | DSL 上の Fork / Join / 枝先頭の種類 | 周回しても同じ |
| 実行 `nodeId`（一般） | 親グラフ上の 1 訪問実体（Fork・Wait・Action 等） | 到達のたびに新規 |
| **`forkNodeId`** | **当該並列エピソードの相関キー**＝その訪問の Fork の `nodeId` | 周回ごとに別値。枝行・Join 再評価・合成の単位 |
| Join の実行 `nodeId` | Join がグラフに載ったあとの訪問実体 | Fork 展開時点では未作成になりうる |

**役割（MUST）**

- **割り当て時点**: 親 Engine が Fork ノードを実行グラフへ追加したとき。値は親グラフの Fork `nodeId`。
- **永続**: `execution_branches` の主キー構成要素 `(parent_execution_id, fork_node_id, branch_state)`。同一親・同一 Fork 訪問の兄弟枝を束ねる。
- **Join 集約**: 子完了 Resume（`statevia.event.child.completed`）は payload の `forkNodeId` で枝集合を引き、充足・失敗伝播・冪等判定の単位とする。
- **未到達 Join**: Join の `nodeId` はまだ無くてよい。相関は常に `forkNodeId` 側が持つ。Join 実行後にグラフ上の Join `nodeId` へ写像する（合成・冪等投影用）。

**役割に含めないもの**

- 定義上の Fork / Join 状態名の代替ではない（種類の識別は `join_state` / 定義名）。
- 子 execution の ID ではない（子は `execution_id`）。
- Join 未到達時の「未来の Join `nodeId`」の先貸しではない。

枝行のその他列:

| 列 | 意味 |
| --- | --- |
| `join_state` / `branch_state` | 定義の状態名空間（Join 解決・子開始状態） |
| `execution_id` | 子 execution |
| `status` | 分岐完了事実の要約（Running / Completed / Failed / Cancelled） |

スキーマ詳細は [database-schema.md](../../reference/database-schema.md)（`execution_branches`）を参照。

展開の一時失敗では親をすぐ Failed にしない。**展開リトライ**し、試行上限超過後に残子を Cancel したうえで親を **Failed** にする。このとき runtime checkpoint は保存せずに Engine から Unload する（Engine に残る `Running` の断面で `Failed` を上書きしない）。展開成功後の子失敗は Join 規則に従う。

### Engine 単体（Fork 展開ハンドラなし）

Engine をライブラリとして使い、Fork 展開ハンドラを登録しない場合、枝は同じ execution の中で並行に走る。契約は Hosted と同じである。

- Fork 到達時に、親の Context を枝ごとに写す。枝の中の `input` 評価・条件遷移の `when.path`・`output: $.vars…` の代入・`$.states` の記録は、その枝の写しに対して行う。兄弟の枝の書き込みは見えない。
- 対になる Join は、`join.all` が Fork の枝の集合と一致するもの（定義の検証と同じ対応付け）。見つからない定義（検証を通らない定義を直接渡した場合）は、実行を Failed にする。
- 枝が Join に入った順（＝枝の完了順）を記録し、Join の成立時にこの順で各枝の書き込みを親の Context へマージする。マージ規則は Hosted の物理 Join と同じ実装を使う。
- Join の後の状態は親の Context で続く。ネストした Fork では、内側の Join の後は外側の枝の Context で続く。
- `ExportCheckpoint` は、Join がまだ成立していない枝の範囲（各枝の Context、Join に到着済みの枝と到着順）と、各ノードが属する範囲を含む。`Restore` は枝の Wait を同じ範囲と Context で戻し（待機は Waiting のまま）、`Run` が発行済みで結果の分からない Action を同じ入力と冪等キーで再発行する。枝の範囲を含まない checkpoint（枝が走っていないもの）はこれまでどおり読める。
- Join に入った後の値は、型を保ったまま親へマージされる（Hosted では子の終端の値が JSON を経由する）。

### ネスト

子の中の Fork も同一メカニズムで再帰的に物理分割する。

---

## Join

Join は Fork のすべての枝が Join に入るのを待ってから次に進みます。

例：Join(E) = all(B, C)。B と C は枝の先頭。枝 `B → B2 → E` では、B2 が E に入った時点で枝 B が記録され、Join の input の `B` は B2 の output になる。

### Hosted での集約

- Join 充足の正本は **`execution_branches`**（親を Engine の durable Wait に載せない）。
- 子が終端すると、親向け `Resume`（`mode=event`）に予約イベント名 **`statevia.event.child.completed`** を載せて enqueue する。
- 子の終端の通知は、子を終端にするのと同じトランザクションで行う。グラフの投影は待たない。Engine で終端に着いた子は、終端の output と、子が書いた states / vars も枝に書く。Engine を通らずに終端になる次の子でも行う。開始前に Cancel された子は `Cancelled`、開始できなかった子と中断した子は `Failed` として、子を終端にするのと同じトランザクションで枝の `status` を書き、親へ `child.completed` を enqueue する。親の Cancel が開始前の子へカスケードした場合も同じで、枝は `Running` のまま残らない。
- ネストした Fork では、子が自分の枝の親でもある。子が次の終わり方をしたときも、同じトランザクションで外側の枝の `status` を書き、外側の親へ `child.completed` を enqueue する。内側の Join が失敗した子は `Failed` / `Cancelled`、Fork の展開が試行上限を超えた子は `Failed`、物理 Join 待ちで Cancel された子は `Cancelled`。
- 通知は重なることがある（既に終端の子にもう一度 Cancel が届いた場合など）。終端になった枝の行は書き直さず、重なった Resume は Join を二重に進めない。
- Worker は当該予約イベントを Engine の通常 Wait Resume ではなく **Join 再評価**へ振る。
- 全必須分岐が Completed → Join 充足。いずれかが Failed / Cancelled → 親へ失敗／キャンセル伝播。伝える状態は、Failed の枝があれば Failed、無ければ Cancelled（兄弟の取り消しで失敗が取り消しに見えないようにする）。
- Join が失敗したら、当該親の未終端（Running）の子へ Cancel をカスケードしてから親を終端にする（親 Cancel と同じ経路）。親のグラフは書き戻さない。まだグラフに反映していない checkpoint があれば、checkpoint を消す前に反映する。取り消された兄弟の終端通知は、親が終端済みなので Join 再評価をしない。
- 物理 Join 待ち中の親は Engine の durable Wait を持たないため、runtime checkpoint の内容保持は寿命表の **`PendingPhysicalJoin`**（未終端 `execution_branches`）による。`PendingWaits` とあわせた内容寿命の正本は [durability.md](../../concepts/durability.md)。Worker 所有 lease は保持理由と同列にしない。
- hydrate 入力として欠落・`{}`・必須プロパティ欠落は不正とし、構造化ログのうえ一時失敗とする（lease 用 seed `{}` を Import しない）。
- 循環で同一 Join 状態名へ戻るとき、`CompletePhysicalJoin` は前回訪問の `startedJoins` / 観測事実をクリアしてから再実行する（残ると Join が無動作のまま Unload され停滞する）。
- Join 直後に、次の待機に着いた側が先に保存して Unload していたら、その保存を正とする。checkpoint に Wait / 終端が進んでいれば冪等完了。進んでいなければ一時失敗して `child.completed` を再処理する。
- `CompletePhysicalJoin` 後は `ActiveStates==0` ですぐ記録しない。Join ノードの完了・durable Wait 登録・Unload・終端のどれかまで待ち、Join の前の断面を記録しない。
- `child.completed` 再送の冪等は、親を runtime checkpoint から Engine に載せ、Engine の実行グラフで当該 Fork 訪問に対応する Join ノードが既に `fact=Joined`（または `completedAt`）なら Join 再実行しない。投影の `status` だけ見ると取りこぼし、同一訪問の Join が多重実行されて `pendingWaits` が積み上がる。投影のグラフでは判定しない。投影は Join の後の Action が終わる前に `Joined` になるが、checkpoint は Join の前の断面のまま残るので、その間に Worker が止まると引き継いだ Worker が何もせず終え、親が `Running` のまま残る。Engine のグラフで判定すれば Join からやり直し、Join の後の Action はもう一度動く。
- 同じ親の `child.completed` は、1 つの Worker プロセスの中で 1 件ずつ処理する。後の 1 件は先の 1 件の Join の後に、Engine のグラフで Join 済みと判断して何もしない。
- Resume（Again → Fork）の後に、Fork 展開の側が先に保存して Unload していたら、その保存を正とし、再開の監査イベントだけを残す。
- 同一実行の checkpoint Persist/Unload は直列化する。加えて、永続済みよりグラフのノードが少ない断面と、ノード数が同じで永続済みに `pendingWaits` があるのに空の Fork 待ち断面で上書きしようとした Persist は拒否する（遅延 Fork Unload が decide Wait を消す競合の防止）。ノードが増えた断面は拒否しない。循環で同じ Fork を 2 回訪れたときの 2 回目の Fork 展開は、decide Wait を再開して進んだ断面なので、この保存を拒むと 2 回目の Join が起きず `ACTIVE` のまま止まる。
- Fork 展開通知は非同期のため、`ExpandFork` 完了後の Persist が Join→decide より遅れることがある。Persist 開始時に加え、DB 書き込みのあと、所有を手放す前に同じトランザクションの中でもう一度見て、Engine に `activeStates` / `pendingWaits` がある、または当該 Fork 以降の Join が既に `Joined` なら、**所有を手放さず、Unload もしない**。書き込み中に進んだ次の Wait は残し、その後の Persist が古い断面を上書きする。既に Wait が無い Join 済みの実行を、この判定だけで decide まで進めることはしない。
- 親を checkpoint から復元しても、遷移は評価し直さないので、Fork 展開通知は出ない。親の checkpoint を保存するのは子を作った後なので、展開の済んでいない親が復元されることはない。子の終わりを待つだけの親を載せ直し、保存済みの checkpoint から何も進んでいなければ、Worker は保存せずに Unload して所有を手放す（ログ `30041`）。
- 最初の展開の処理が遅れて届いた Persist は、上の判定で止める。Fork の元 State は初期 State や Wait でもよいので、判定の対象はノード種別（`Fork`）ではなく **要求元ノードが完了済みか** で見分ける（Wait の Suspend や復旧の Persist は未完了の Wait ノードで呼ばれる）。止めないと Join → 後続 State の途中で Running の断面を書いて Unload し、実行の Completed が記録されずに `ACTIVE` のまま残る。
- 合流を処理している Worker は、その Fork の展開の処理が遅れて届いても、Persist も所有の解除もしない（ログ `30038`）。別の Fork の展開通知は通常どおり扱う。それでも所有を手放していたときに備え、合流を進める前と親の更新を書くときに所有を確かめ、手放していれば何も書かずに `child.completed` を積み直す（試行には数えない）。親の checkpoint は合流の前の断面のまま残る。所有なしで続けると、終端を記録できずに実行が `Running` のまま止まるため。
- 定義グラフ（Studio）の Join 辺は `joinTable` 依存のうち、当該 Join へ**直接**着くものだけを描く。Fork 状態、および枝内の内側 Fork へ進む action（`mid → inner.fork` など）は除外する。ネストの描画経路は InnerJoin→OuterJoin（transitions）とし、枝先頭→OuterJoin の幽霊辺を作らない。

### Context マージと兄弟参照

| 時点 | 契約 |
| --- | --- |
| 子の開始 | 枝の先頭の input 写像は Fork 到達時に親の Context で 1 回だけ評価し、子では評価し直さない。子の `$.input` は親のワークフロー開始 input。子の `$.vars` / `$.states` は Fork 到達時点の親の値の写しから始まる。子の `$.sys.execution.id` は親（論理実行）の ID |
| Join 前 | 兄弟分岐間の `$.states…` / `$.vars…` / Context 参照は**不可**。各枝は Fork 到達時点の同じ写しから始まり、以後は独立する |
| Join 後（成功） | 各子が書いた `vars` のパス（`output: $.vars.order.status` なら `order.status`）と、子で完了した状態だけを親 Context へマージする。引き継いだだけの値は戻さない。後続の `input.path: $.states.A.output` 等は親上で解決する。同じパス・重なるパスは枝の完了順の**後勝ち** |
| Join 失敗／Cancel 伝播 | 不完全な Context マージは必須としない |

表の契約は Engine 単体でも同じである（「子」を「枝」と読み替える。Engine 単体の仕組みは Fork の節の「Engine 単体」を参照）。

- 引き継いだ値は Start work item の payload に保存する。Worker が再起動しても、同じ値で子を開始する。子が Unload され checkpoint から再開しても、引き継いだ値と「書いたパス」の記録は残る。
- 引き継いだだけの値を戻さないのは、他の枝の結果を古い値で消さないためである。例: Fork 前の親の `$.vars.order` が `{ status: "new" }`。枝 A が `order` を `{ status: "charged" }` に書き換え、後に完了した枝 B は `order` に触れない。Join 後の親の `order` は A の値になる。
- パス単位でマージするので、枝 A の `order.status` と枝 B の `order.total` は両方残る。
- マージはパスの部分木の置き換えである。枝 A が `order.status`、後に完了した枝 B が `order` 全体を書くと、B の `order` が A の `order.status` を含めて上書きする。
- ネストした Fork では、孫は内側の Fork 到達時点の子の値（親から引き継いだ値を含む）を引き継ぐ。内側の Join で取り込んだ値は、子が書いた値として外側の Join へ戻る。`$.sys.execution.id` は根の論理実行の ID のままである。
- 引き継ぎを始める前に作られた子（work item に引き継ぎ値が無い、または checkpoint に「書いたパス」の記録が無い）は、引き継ぎ無しで開始し、`vars` の全トップレベルキーと全状態を書いたものとして親へ戻す。
- 親の `vars` / `states` は枝の数だけ複製して保存する。大きな output を持つ定義では、work item と checkpoint が大きくなる。

定義 DSL 上の候補 input 辞書（分岐キー → 子 output）の形は従来どおり維持する。詳細の記述例は [definition.md](../definition.md) の Fork/Join と input 節を参照。

---

## ルール

- Fork と Join は状態ではありません。
- Join は枝が Join に入るたびに評価されます。枝の途中の状態の完了では評価しません。
- 必須状態のいずれかが失敗またはキャンセルされた場合、Join は失敗します。
- 枝の output を枝の名前で包んだ Join の input が深さの上限を超えた場合も、Join は失敗します。分岐先の input が上限を超えた場合は、どの枝も始めずに実行を Failed にします（[execution-graph.md §4.2](execution-graph.md#42-値の深さの上限)）。
- **定義時の領域**: 枝は単一 Definition。Join 後の Again で同じ Fork に戻る循環は合法。枝内から Join 以外へ出る遷移、領域外からの侵入、兄弟 Body の共有は拒否する。`error` は枝内または当該 Join へ戻し、領域外へ出してはならない。
- Fork は実行順序を保証しません。
- 親 Cancel は未終端の物理子へ Cancel をカスケードする（[wait-cancel.md](wait-cancel.md)）。Join の失敗でも同じく未終端の兄弟を取り消す。
- 枝の中の状態が失敗しても、`error`（`on.Failed`）で枝内または当該 Join へ進めば子は Completed で終わり、Join は充足し得る（[fsm.md](fsm.md)「失敗事実と on.Failed」）。Engine 単体でも同じで、枝の先頭が失敗して `on.Failed` で枝の中を進んでも、Join に入った時点で記録される。
- 分岐上の Wait へのイベント配送は**子 execution** を正とする（親 ID への誤配送を解決または拒否する）。

---

## 読みモデル（UI は分割非認知）

クライアント／UI は物理子や `execution_branches` を意識しない。親の読み取り API が論理 1 実行に見せる。実行一覧も同じで、画面側では物理子を間引かない。

### 実行一覧（`GET /v1/executions`）

- 対象は `execution_branches.execution_id` に無いルートのみ。`items` と `totalCount` は同じ集合。
- ネスト Fork の中間親も子 ID として除外する。
- 子 ID を指定した `GET /v1/executions/{id}` は物理子を返す。

### 実行グラフ（`GET …/graph`）

- 永続 `execution_graph_snapshots` は親／子それぞれの**生グラフ**のまま。
- 親 GET 時に論理 Fork/Join へ**合成**する。
- 合成ノードの **`workerId`（必要なら `attempt`）は当該分岐を実行した子グラフから引き継ぐ**。
- Join 辺は Join 到達の実行 `nodeId` に固定する（状態名のみでは循環再到達で曖昧）。
- 親 Fork からの Fork 辺は `branch_state` ノードへだけ張り、親 Join への Join 辺は枝先頭状態の終端に限る。ネスト内側 Join → 外側 Join は Next とし、定義にない合流枝に見えないようにする。

詳細契約は [execution-graph.md](execution-graph.md)。

### イベントタイムライン（`GET …/events`）

- 親と再帰子孫の `event_store` を **GET 時合成**する（親への二重 append はしない）。
- 並び: `occurred_at` 昇順。同刻は親（ルート）優先 → `execution_id` → 永続 `seq`。
- 応答の `seq` は**合成通番**。`afterSeq` は合成 seq 基準のページング。
- **子孫**の `WorkflowStarted` / `WorkflowCancelled` は落とす。子孫の `EventPublished` と親のマップ対象型は残す。
- `GraphUpdated` の patch は合成グラフ由来。タイムライン上の `executionId` は親の displayId。

配送（子 ID 正本）と表示合成は別関心である。
