# Action 実行プラットフォーム

| 項目 | 値 |
| --- | --- |
| 種別 | Specification |
| Version | 1.15 |
| 更新日 | 2026-12-31 |
| Scope | Service API / ModuleHost / Action 実行 |
| 関連 | [module-zip-layout.md](module-zip-layout.md), [../../concepts/actions.md](../../concepts/actions.md), [../../guides/operations-tenant-bootstrap.md](../../guides/operations-tenant-bootstrap.md) |

---

Action Module の発見・登録・可視性・実行ポリシー・dispatch の Normative 概要。実装は `dotnet/core/actions/Statevia.Core.Actions.Abstractions` と Service API の composition root にある。

**Version 1.15（2026-12-31）**: Action に冪等キー・Occurrence・DeliveryCount・所有の世代を渡し、配送ポリシーを停止後の再発行に使うようにした（[execution-guarantees.md](execution-guarantees.md)）。

**Version 1.14（2026-12-31）**: 組み込み Action を実行モードの下限の対象外にした（§4）。

**Version 1.13（2026-12-31）**: Container のマウント元が Docker ホストに無いときは、ディレクトリを作らずに `SandboxTenantModulesUnavailable` で失敗させる（§4）。

**Version 1.12（2026-12-31）**: Container のマウント先を、コンテナの modules ルートの直下から `{ModulesContainerPath}/{tenantKey}` に直した（§4）。

**Version 1.11（2026-12-30）**: `module.yaml` の `resources` を、Container の制限と OutOfProcess の期限に使うようにした（§4.4）。

**Version 1.10（2026-12-30）**: 起動時に default テナントが Active でないときは、リモート Source を読まず、ほかのテナントの所有にしない（§2）。

**Version 1.9（2026-12-30）**: リモート Source の Module の所有テナントと、明示 reload でリモートを読むテナントを書いた（§2）。

**Version 1.8（2026-12-30）**: ModuleHost は `module.yaml` から Action を登録し、`module.yaml` の無い Module を登録しない（§2）。署名の対象をファイル一覧に変えた（§3）。

**Version 1.7（2026-12-08）**: テナント上限に、テナント内の作成件数の 3 キー（`tenant.projects`、`tenant.definitions`、`tenant.schedules`）を足した（§4.3）。上書きの無いテナントにも既定（200、2000、500）が効くので、既にそれより多く持つテナントは、上書きで上げるまで新しく作れない。拒否は Service API の Warning のログに残る。

**Version 1.6（2026-12-07）**: テナント上限（ソフトリミット）を §4.3 に追加した。Container のメモリ・CPU・タイムアウトと、実行リソース許可の件数を、テナントごとに上書きできる。変更はブートストラップ CLI だけが行う。

**Version 1.5（2026-10-15）**: 状態の `bindings` は input とは別フィールドで 1 回だけ渡す。InProcess は復号前に `ActionBindingRejected`。解決できないときは `ActionBindingUnavailable`。

**Version 1.4（2026-10-13）**: Container は実行テナントの modules ディレクトリだけを読み取り専用でマウントする。

**Version 1.3（2026-09-02）**: OutOfProcess の gRPC deadline と `http.request` の解決後 IP 検査を現行として書く。

## Normative 要約

- **MUST**: 認可済みでもテナント境界を跨いで Action / Module メタデータを返してはならない。
- **MUST**: Policy で要求された実行モードを満たせない場合、安全側に失敗する（例: `ActionHostNotConfigured`）。
- **MUST**: 定義 publish 時に参照 actionId が Catalog に存在すること。
- **SHOULD**: 運用環境では Community Module を InProcess で実行しない。

---

## 1. コンポーネント責務

| コンポーネント | 責務 |
| --- | --- |
| **IActionCatalog** | actionId 解決・メタデータ保持 |
| **IActionVisibilityResolver** | テナント境界による Action の可視性 |
| **IActionExecutionPolicy** | TrustLevel × Environment × 階層下限から実行モードを決定（緩和不可） |
| **IActionExecutor** | Policy 結果に応じたバックエンドへの dispatch |
| **ModuleHost** | filesystem / OCI 等の Source から Module をロードし Catalog へ登録 |

Engine は **IStateExecutor** のみを呼び出す。Catalog / Policy / ModuleHost は Engine 非依存とする。

## 2. Module 供給

- 複数 **IModuleSource** を **CompositeModuleSource** が `Priority` 昇順で集約する
- 同名 Module は高優先 Source が勝つ（同 Priority は `SourceLabel` で tie-break）
- `module.yaml` の無い Module は、優先度に関わらず同名の `module.yaml` のある Module に負ける
- ローカルの Module は、ディレクトリ名の昇順（序数比較）に読む。別のディレクトリの Module と Action が重複するときは、先に登録したものが残る。重複は、Service API では Module ID・版・Action の名前で、Action Host では `actionId` だけで判定する
- リモート Source（OCI 等）は acquire → cache → verify → extract → materialize の後、ローカル正本として discover する
- リモート Source は全体で共有し、読んだ Module は default テナントの所有になる。明示 reload では、default テナントが呼んだときだけリモートを discover する
- 起動時に default テナントが Active でなければ、リモートを discover せず、Service API と Worker のそれぞれが Warning のログ（EventId `64006`）に残す。default テナントを Active に戻したあと、Service API は default テナントの reload か再起動で、分離した Worker は再起動で読み込む
- `Statevia:Modules:OwnerTenantId` を設定したときは、リモートの Module もその値の所有になる。所有者は設定で決まりテナントの状態で変わらないので、起動時は default テナントが Active でなくてもリモートを discover する

ModuleHost は、署名の検証 → `module.yaml` の検証 → 起動口の型の検証 → Catalog への登録、の順に進める。登録のときに Module のコードは動かさない。`module.yaml` が無い、または Module の違反があれば登録せず、1 つの Action の違反ならその Action だけを登録しない。Service API・Worker・Action Host・CLI は同じ読み取りの実装を使う。形式と規則は [module-zip-layout.md §1](module-zip-layout.md) にある。

`TrustLevel`・所有テナント・Visibility は `module.yaml` に書けない。署名の検証結果と配置場所から、ホストが決める。

設定例は `AGENTS.md` の `Statevia:Modules:*` を参照。

## 3. TrustLevel と署名

| 状態 | TrustLevel（例） |
| --- | --- |
| 署名なし | Community |
| 署名有効・信頼フィンガープリント一致 | Verified |
| 署名有効・未信頼 | Signed |
| 検証失敗（ファイル一覧と中身の違いを含む） | Untrusted |

署名の対象は、Module ディレクトリの全ファイルの SHA-256 を並べたファイル一覧である（[module-zip-layout.md §3.1](module-zip-layout.md)）。

`Statevia:Modules:Signing:RequireSignature=true` のとき、署名なし Module の登録は skip する。

## 4. 実行モード

Policy が返しうるモード（実装状況はバージョンにより異なる）:

| モード | 概要 |
| --- | --- |
| InProcess | Service API プロセス内 ALC |
| OutOfProcess | Action Host（gRPC）。`Statevia:ActionHost:BaseUrl` 必須。作者が `timeoutSeconds` を推奨しているときだけ期限を付ける（§4.4）。無いときは CancellationToken のみ |
| Container | `ContainerProvider=docker` 時、短命 Action Host コンテナ（gRPC）。`Sandbox:Docker:Image` 等。未構成は `SandboxRuntimeNotConfigured` / `SandboxRuntimeUnavailable`。`ModulesHostPath` があるときは、実行テナントのディレクトリ `{ModulesHostPath}/{tenantKey}` だけを、コンテナの `{ModulesContainerPath}/{tenantKey}` へ読み取り専用でマウントし、解決できないときと、そのディレクトリが Docker ホストに無いときは、`SandboxTenantModulesUnavailable`。無いディレクトリは作らない。渡す環境変数は `ASPNETCORE_URLS` と `STATEVIA_MODULES_PATH`（値は `ModulesContainerPath`）だけである |
| Wasm | ランタイム未実装（正式リリース対象外）。未構成は `SandboxRuntimeNotConfigured` |
| Remote | 未登録時は UnsupportedExecutionMode |

テナントスコープの下限は `Statevia:ExecutionPolicy:Tenants:{tenantId}:MinimumMode` で設定可能。base より緩い指定は無視する。

下限は Module の Action だけに掛かる。組み込み Action（`statevia.action.builtin.*`）はプラットフォーム自身のコードで、Action Host には登録されないので、テナントスコープの下限に関わらず常に InProcess で動く。`action` を省略した状態に割り当てられる `execution.noop` も同じである。Module の Action は、TrustLevel が何であっても下限の対象になる。

リファレンス Action `http.request` の URL は **HTTPS 絶対 URL** のみ。リテラルの loopback / プライベート IP / `localhost` 等に加え、ホスト名は都度 DNS 解決し、返った A/AAAA に拒否対象が 1 つでもあれば失敗する。解決失敗・タイムアウト（2 秒）も拒否する。結果はキャッシュしない。

### 4.1 Sandbox / Docker ホスト上限（v1）

共有ホストでの資源占有を抑えるため、起動時検証（分類 A）で次を強制する。範囲外は `OptionsValidationException` で起動失敗。キー別の索引は [environment-variables.md](../../reference/environment-variables.md)。

| キー | 下限 | 上限 | 既定 | 備考 |
| --- | --- | --- | --- | --- |
| `Sandbox:TimeoutSeconds` | 10 | 3600 | 未設定（ランタイム既定） | 設定時のみ検証。コールドスタート実測床 5 秒＋余裕 |
| `Sandbox:MemoryLimitMiB` | 64 | 8192 | 未設定（ランタイム既定） | 設定時のみ検証。Echo 実測床 32 MiB＋余裕 |
| `Sandbox:CpuLimit` | 0.25 | 8.0 | 未設定（ランタイム既定） | コア数換算。設定時のみ検証 |
| `Sandbox:Docker:DefaultTimeoutSeconds` | 10 | 3600 | 60 | limits 未指定時の既定秒。同上 |
| `Sandbox:Docker:GrpcPort` | 1024 | 65535 | 5001 | well-known 帯は拒否 |
| `Sandbox:Docker:NetworkMode` | — | — | `bridge` | `none` は拒否。空白は Warning のうえ `bridge` |
| `Sandbox:Docker:Image` | — | — | 未設定 | 未設定でも起動継続（実行時 fail-safe） |

`Sandbox:TimeoutSeconds`、`Sandbox:MemoryLimitMiB`、`Sandbox:CpuLimit` はデプロイ全体の既定である。テナントごとの上書きとデプロイ天井は [§4.3](#43-テナント上限ソフトリミット)。

## 4.2 Action バインディング

テナント管理者は `/v1/admin/action-bindings` に変数とシークレットを保存する。定義は参照名だけを持ち、値は workflow input、定義 YAML、プロセス環境変数、コンテナ環境変数に置かない。

実行時は、その状態が参照した名前だけを実行テナントから解決する。OutOfProcess と Container では、解決後の canonical actionId が許可一覧にあるとき、gRPC の `bindings`（`input_json` とは別）でスロットを渡す。Action Host は呼び出しスコープを開き、終了時に閉じる。復号とデータベース参照は Action Host では行わない。

InProcess で参照がある状態は `ActionBindingRejected`（`Bindings are not available for InProcess execution.`）。名前が無い、種別が違う、許可外、復元できないときは `ActionBindingUnavailable`。メッセージはスロット名または参照名までとし、値は含めない。

## 4.3 テナント上限（ソフトリミット）

テナントごとに変えられる数値の上限。キーは次の 8 つだけで、設定や DB からは増やせない。

| キー | 意味 | 上書きが無いときの値（デプロイ既定） | 下限〜コード絶対天井 | デプロイ天井のキー |
| --- | --- | --- | --- | --- |
| `principal.grants.projects` | 1 Principal に付けられる project の許可件数 | 32 | 1〜32 | `PrincipalGrantProjects` |
| `principal.grants.definitions` | 1 Principal に付けられる definition の許可件数 | 128 | 1〜128 | `PrincipalGrantDefinitions` |
| `sandbox.memoryMiB` | Container のメモリ（MiB） | `Sandbox:MemoryLimitMiB` | 64〜8192 | `MemoryLimitMiB` |
| `sandbox.cpu` | Container の CPU（コア数。小数第 2 位まで） | `Sandbox:CpuLimit` | 0.25〜8.0 | `CpuLimit` |
| `sandbox.timeoutSeconds` | Container の打ち切りと停滞点検の秒 | `Sandbox:TimeoutSeconds`。無ければ `Sandbox:Docker:DefaultTimeoutSeconds` | 10〜3600 | `TimeoutSeconds` |
| `tenant.projects` | テナント内の Project の件数 | 200 | 1〜1000 | `TenantProjects` |
| `tenant.definitions` | テナント内の定義の件数（削除済みは数えない） | 2000 | 1〜10000 | `TenantDefinitions` |
| `tenant.schedules` | テナント内の定期実行の件数（削除済みとシステムの定期実行は数えない） | 500 | 1〜2000 | `TenantSchedules` |

実効値は `clamp(テナントの上書き ?? デプロイ既定, 下限, min(コード絶対天井, デプロイ天井))` である。上書きが無いテナントはデプロイ既定のままで、未設定を無制限にはしない。コード絶対天井は設定で上げられない。

**デプロイ天井**は `Statevia:ExecutionPolicy:LimitCeiling` の下に、上の表の名前で置く。テナントの上書きはこの天井を超えられない。天井キーが無いときは次の値になる。

| キー | 天井キーが無いときのデプロイ天井 |
| --- | --- |
| 許可件数の 2 キー | 32 と 128 |
| `sandbox.memoryMiB`、`sandbox.cpu` | `Sandbox:MemoryLimitMiB`、`Sandbox:CpuLimit` の値。それも無ければ 8192 と 8.0 |
| `sandbox.timeoutSeconds` | `Sandbox:TimeoutSeconds` の値。無ければ 3600（`Sandbox:Docker:DefaultTimeoutSeconds` は天井にしない） |
| 作成件数の 3 キー | 1000、10000、2000（コード絶対天井） |

メモリと CPU は、`Sandbox:*` のキーが無く天井キーだけがあるとき、その天井がデプロイ既定になる。どちらも無いときだけ、ランタイム既定（制限を渡さない）のままである。

作成件数の 3 キーには、既定を変える設定のキーが無い。既定は 200、2000、500 に固定である。天井キーを既定より小さくすると、上書きの無いテナントの実効値もその天井まで下がる。

Service API・Worker・Scheduler は、次のどれかに当たると起動しない。

- 天井キーが下限〜コード絶対天井の外にある（`CpuLimit` は小数第 3 位以下も不可）。
- `Sandbox:MemoryLimitMiB`、`Sandbox:CpuLimit`、`Sandbox:TimeoutSeconds` が、同じキーの天井キーを超えている。
- `Sandbox:TimeoutSeconds` が無く、`Sandbox:Docker:DefaultTimeoutSeconds` が天井キー `TimeoutSeconds` を超えている。

**変更の手段**はブートストラップ CLI の `limit set` / `limit unset` / `limit list` だけである（[operations-tenant-bootstrap.md §7](../../guides/operations-tenant-bootstrap.md#7-テナント上限の上書き)）。HTTP API と Studio には読み書きの口が無く、テナント管理者は変えられない。`users.is_platform_admin` はこの認可に使っていない。CLI の変更は監査記録に残らない。

**反映:** Service API・Worker・Scheduler は、それぞれ 30 秒ごとに全テナントの上書きを読み直す。上書きを書いてから 30 秒あまりが過ぎれば、DB が応答している限り、再起動なしで新しい値になる。読み直しに失敗したあいだは直前に読めた上書きを使い、起動後に一度も読めていないあいだはデプロイ既定を使う。どちらの場合もデプロイ天井は超えない。

**使われる場所:**

- **許可件数:** 実行リソース許可の置換（`PUT /v1/admin/users/{userId}/resource-grants` など）が、呼び出しテナントの実効件数で数える。超過は **422**。空配列は件数に関わらず受け付ける。上限を下げても保存済みの許可は消さず、次の置換が新しい件数を超えていれば拒否する。
- **Container の開始:** 開始のたびに、メモリ・CPU・タイムアウトを「テナントの上書き → `Sandbox:*` の設定 → 天井キー（メモリと CPU だけ）→ ランタイム既定」の順で決める。開始済みのコンテナには当て直さないので、動いている実行は開始時の制限のまま終わる。
- **停滞点検:** 点検（`stuck-execution-report`）の閾値は、そのテナントに `sandbox.timeoutSeconds` の上書きがあればその秒数、無ければ `Sandbox:TimeoutSeconds`（無ければ `Sandbox:Docker:DefaultTimeoutSeconds`）である。Container の打ち切りと同じ秒数を見る。
- **作成件数:** 次の 4 つの操作が、認可のあと、保存の前に、呼び出しテナントのいまの件数を実効値と比べる。件数が実効値以上なら **422**（`TENANT_LIMIT_EXCEEDED`、`error.details` は `{ "limitKey", "limit" }`）で、何も保存しない。

  | 操作 | キー | 数える範囲 |
  | --- | --- | --- |
  | `POST /v1/projects` | `tenant.projects` | そのテナントの Project の全件（Project に削除は無い） |
  | `POST /v1/definitions`、`POST /v1/definitions/{definitionId}/restore` | `tenant.definitions` | 削除していない定義。版は数えない |
  | `POST /v1/schedules` | `tenant.schedules` | 削除していない定期実行。無効にしたものは数え、システムの定期実行は数えない |

  - 更新、無効化、削除、定義の版の追加、定期実行の手動実行は、件数では止めない。システムの定期実行の作成と、ブートストラップ CLI によるテナントと既定の Project の作成も止めない。
  - 既にあるものは消さない。上限を下げたときも、既定より多く持っているテナントでも、読み取りと更新はそのまま通る。件数が実効値を下回るまで、新しく作れないだけである。定義と定期実行は、削除すればその分だけ作れる。
  - 上限と、ほかの拒否の理由が重なったときに、どちらを返すかは操作で違う。`POST /v1/projects` と定義の復元は、slug の重複より先に上限を見る。定義の作成は YAML の検証を、`POST /v1/schedules` は名前の重複と cron・タイムゾーンの検証を先に見て、そのあとに上限を見る。どの操作も、認可で拒否される呼び出しには上限の応答を返さない。
  - 拒否のたびに、Service API が Warning のログ（イベント ID `10102`）を 1 件残す。キーは `TenantId`、`ActorPrincipalId`、`LimitKey`、`Limit` で、いまの件数は出さない。監査記録（`audit_records`）には残さない。
  - Service API の起動直後、上書きを初めて読み終えるまでは、上書きの無いテナントと同じ既定で比べる（上の「反映」のとおり）。既定より上げてあるテナントは、そのあいだ既定の件数で拒否されることがある。応答の `limit` が上書きの値ではなく既定の値なら、時間を置いてやり直せば通る。通常は 1 秒に満たないが、初めての読み込みに失敗すると、次の読み直しまでの 30 秒あまり続く。
  - 件数の確認と保存のあいだはロックしない。同時に走った作成では、実効値を少し超えて保存されることがある。
  - 既定は上書きの無いテナントにも効く。既定より多く持たせるテナントには、先に `limit set` で上書きを書く（コード絶対天井とデプロイ天井まで）。

## 4.4 作者が推奨するリソース

Module の作者は、`module.yaml` の `execution.resources` に `cpu`・`memoryMiB`・`timeoutSeconds` を推奨値として書ける（[module-zip-layout.md §1](module-zip-layout.md)）。推奨値で制限が広がることはない。実行モードも変わらない。

| 実行モード | `cpu`・`memoryMiB` | `timeoutSeconds` |
| --- | --- | --- |
| InProcess | 使わない | 使わない |
| OutOfProcess | 使わない（Action Host のプロセスを複数の Action で共有するため） | 実行の期限にする |
| Container | 開始の制限に使う | 打ち切りに使う |

**Container** は、推奨値をコードの下限（64 MiB、0.25、10 秒）まで引き上げ、次に [§4.3](#43-テナント上限ソフトリミット) の順で決めた制限まで下げる。

- 推奨値の無い項目は、§4.3 で決めた制限のままである。
- メモリと CPU に制限が無いときは、コード絶対天井（8192 MiB、8.0）まで下げる。Docker は、ホストのコア数を超える CPU の指定を拒否する。コア数が 8 より少ないホストでは `Sandbox:CpuLimit` を設定する。
- タイムアウトは、上書きも `Sandbox:TimeoutSeconds` も無ければ `Sandbox:Docker:DefaultTimeoutSeconds` を制限にする。それより長く動かすには、運用者が `Sandbox:TimeoutSeconds` かテナントの上書きを上げる。
- 打ち切られた Action は `action.timeout` でノードが失敗する。コンテナの起動にかかる時間も打ち切りまでの時間に含む。
- 停滞点検の閾値には、推奨値を使わない。

**OutOfProcess** は、`timeoutSeconds` を Action Host へ送る時点からの期限にする。

- 3600 秒を超える値は 3600 秒にする。`timeoutSeconds` を書かなければ、期限は付かない。
- 期限には、空いている Action Host を待つ時間も含む。呼び出し側で空きを待っているあいだに期限が来ると `action.host.busy`、送った後に期限が来ると `action.timeout` でノードが失敗する。送った先で前の Action の終わりを待っていて、まだ始まっていないときも `action.timeout` になる。
- 期限が来ると Action の CancellationToken を取り消す。取り消しに応じない Action は、ノードが失敗した後も Action Host の中で動き続け、終わるまで、同じ Action Host へ送られた次の Action を待たせる。呼び出し側は、期限切れになった Action Host を後回しにし、ほかに空きがあればそちらへ送る。空きが無ければ塞がった Action Host にも送るので、`timeoutSeconds` の無い Action はそこで待ち続けることがある。終わらない Action があるときは、その Action Host を再起動する。
- テナント上限の `sandbox.timeoutSeconds` は、OutOfProcess には使わない。

## 5. MUST / SHOULD

- **MUST**: 認可済みでもテナント境界を跨いで Action / Module メタデータを返してはならない
- **MUST**: Policy で要求された実行モードを満たせない場合、安全側に失敗する（例: ActionHostNotConfigured）
- **MUST**: 定義 publish 時に参照 actionId が Catalog に存在すること（Compiler 照合）
- **MUST**: どの実行モードでも、Action に同じ冪等キー・Occurrence・DeliveryCount・所有の世代を渡す（[execution-guarantees.md §2](execution-guarantees.md#2-action-に届く識別情報)）
- **SHOULD**: 運用環境では Community Module を InProcess で実行しない（OutOfProcess 以上を Policy で強制）

## 6. 関連ドキュメント

- zip レイアウト: [module-zip-layout.md](module-zip-layout.md)
- 実行の保証: [execution-guarantees.md](execution-guarantees.md)
- 署名運用: [../../guides/action-module-signing.md](../../guides/action-module-signing.md)
- Action Host: [../../guides/action-host.md](../../guides/action-host.md)
- テナント上限の上書きの手順: [../../guides/operations-tenant-bootstrap.md](../../guides/operations-tenant-bootstrap.md)
- 設計判断: [../../decisions/action-module-signing.md](../../decisions/action-module-signing.md)
