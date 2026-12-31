# Action Module zip の構成と展開結果

| 項目 | 値 |
| --- | --- |
| 種別 | Specification |
| Version | 2.2 |
| 更新日 | 2026-12-31 |
| 関連 | [platform.md](platform.md), [guides/operations-docker.md](../../guides/operations-docker.md) |

---

**Version 2.2（2026-12-31）**: `deliveryPolicy` が停止後の再発行に効くようになった（§1.2）。

**Version 2.1（2026-12-30）**: `resources` が実行に効くようになった（§1.2）。

**Version 2.0（2026-12-30）**: Module の公開契約を `module.yaml`（Manifest）に移した。`module.yaml` の無い Module は登録しない。`IActionModule` と、ディレクトリ名から起動口の DLL を探す規則は廃止した。署名の対象を、全ファイルの SHA-256 を並べたファイル一覧に変えた。古い形の zip と署名は使えないので、作り直す。

## Normative 要約

- **MUST**: Module ディレクトリの直下に、正しい `module.yaml` があること（§1.2）。無い Module は登録しない。
- **MUST**: 起動口の DLL は `module.yaml` に書く。ホストは DLL の名前や数から推測しない。
- **MUST**: 登録のときに Module のコードを動かさない。ホストの DI も渡さない。
- **MUST**: パストラバーサル・サイズ上限を超えるエントリを拒否する（`ModuleZipInstaller`）。
- **MUST**: 展開後、Service API の filesystem scan が discover できる構成であること。
- **SHOULD**: install 後に、新しい Module は `POST /internal/modules/reload` で、置き換えた Module は再起動で反映する（§6）。

---

CLI の `statevia module install` は `ModuleZipInstaller`（`dotnet/infrastructure/Statevia.Infrastructure.Modules`）で zip を **modules ルート**配下へ展開する。  
展開後のディレクトリ構成が Service API の filesystem scan（`FilesystemModuleSource`）と一致している必要がある。

関連:

- 配置・reload 手順: [operations-docker.md](../../guides/operations-docker.md)
- modules ルート解決: `STATEVIA_MODULES_PATH` / `Statevia:Modules:Path`（[AGENTS.md](../../../AGENTS.md)）

---

## 1. 展開後の正しい構成（modules ルート基準）

展開が成功し **load まで通る**最小構成は次のとおり（**正本: テナント別レイアウト**）。

```text
{modulesRoot}/
└─ {tenantKey}/                    # tenants.tenant_key（例: default, acme-corp）
   └─ {moduleDirectoryName}/       # 1 module = 1 ディレクトリ
      ├─ module.yaml               # 必須: Manifest（§1.2）
      ├─ order.module.dll          # 必須: module.yaml の entrypoint が指す DLL（名前は自由）
      ├─ *.dll                     # 任意: 私有依存（ホスト未共有分のみ）
      ├─ order.module.deps.json    # 任意: 依存解決用（DLL と同じ名前）
      ├─ {moduleDirectoryName}.files.sha256    # 署名するとき: ファイル一覧（§3.1）
      └─ {moduleDirectoryName}.signature.json  # 署名するとき: ファイル一覧への署名（§3.1）
```

ルート直下（`{modulesRoot}/{module}/`）は discover 対象外。filesystem discover は常に `tenantKey` 必須で、必ず `{tenantKey}` 配下へ展開すること。

### 1.1 登録の順

1. 署名を検証して TrustLevel を決める（§3.1）。
2. `module.yaml` を読んで検証する。
3. Action ごとに DLL を load し、起動口の型を確かめる。型は生成しない。
4. 違反の無い Action を Catalog に登録する。

| 違反の場所 | 例 | 結果 |
| --- | --- | --- |
| Module 全体 | `module.yaml` が無い、YAML として読めない、知らないキー、値の型の違い、同じ `actionId` が 2 回、Module の外を指すパス | Module を登録しない（`Skipped`） |
| 1 つの Action | `actionId` が `{moduleId}.` で始まらない、`entrypoint` が無い、DLL や型が無い、型が `IState<,>` を実装していない、公開の引数なしコンストラクタが無い | その Action だけを登録しない |
| すべての Action の DLL を load できない | 壊れた DLL | `Failed` |

結果は `GET /v1/admin/modules` に出る。`message` に入るのは理由の種類だけで、キーの位置と直し方は Service API のログに残る。常駐の Action Host も同じ `module.yaml` を読み、同じ規則で登録する。

### 1.2 `module.yaml`（Manifest）

```yaml
moduleId: order.module
name: Order Module
version: "1.0.0"
execution:                       # 任意: 全 Action の既定
  runtime: dotnet
actions:
  - actionId: order.module.create
    execution:
      entrypoint:
        assembly: order.module.dll
        type: Acme.Order.CreateOrderState
      deliveryPolicy: no-redeliver
    publication:
      displayName: Create order
      category: Order
      inputSchema:
        type: object
        required: [orderId]
        properties:
          orderId: { type: string }
      outputSchema:
        type: object
```

| キー | 必須 | 内容 |
| --- | --- | --- |
| `moduleId` | 必須 | 英数字と `.` `_` `-`。256 文字まで。`statevia.action.builtin` とその下は使えない |
| `name` | 必須 | 表示名。256 文字まで |
| `version` | 必須 | `major.minor.patch`（`-prerelease` を付けてよい） |
| `execution` | 任意 | `runtime` / `resources` / `deliveryPolicy` の既定。Action に書いた項目が優先する |
| `actions[]` | 必須 | 1〜256 件 |
| `actions[].actionId` | 必須 | `{moduleId}.{actionName}`。`statevia.action.builtin` の下は使えない |
| `actions[].execution.runtime` | 必須（既定に書けば省ける） | `dotnet` だけ |
| `actions[].execution.entrypoint.assembly` | 必須 | Module ディレクトリからの相対パス。区切りは `/` |
| `actions[].execution.entrypoint.type` | 必須 | `IState<,>` を実装した型の、名前空間を含む名前。`internal` でもよい |
| `actions[].execution.deliveryPolicy` | 任意 | `redeliver`（既定）か `no-redeliver` |
| `actions[].execution.resources` | 任意 | 推奨するリソース。`cpu` / `memoryMiB` / `timeoutSeconds` |
| `actions[].publication` | 必須 | `displayName` と入出力の JSON Schema、UI 情報 |

- スキーマに無いキーは違反にする。綴りの誤りを見落とさないため。
- UTF-8 で 1 MiB まで。YAML のエイリアスは使えない。
- 起動口の型は、公開の引数なしコンストラクタを持つ。実行のたびに新しく生成するので、フィールドの値は次の実行に残らない。
- `deliveryPolicy` は、発行済みのまま残った Checkpoint から続けるときに効く。待機から再開した後の停止のように、効かない場合がある（[execution-guarantees.md §3](execution-guarantees.md#3-配送ポリシー)）。
- `resources` は推奨値で、テナントやデプロイの制限を広げない。Container では 3 つとも、OutOfProcess では `timeoutSeconds` だけが効き、InProcess では効かない（[platform.md §4.4](platform.md#44-作者が推奨するリソース)）。
- 秘密は書かない。シークレットは Action Binding で渡す。

### 対象フレームワーク

- ホスト（Service API・Action Host）は **.NET 10** で動く。新しく作る Module は `net10.0` でビルドする。
- `net8.0` でビルドして配布済みの Module は、作り直さずにそのまま読み込める。共有アセンブリ（§3）は、Module が同梱していてもホストの版が使われる。
- 2026-10-31 に、`net8.0` でビルドしたテスト用 Module とリファレンス Module（`statevia.action.reference.http` / `statevia.action.reference.notification`）を .NET 10 のホストに置き、読み込みと Catalog への掲載を確かめた（テスト用 Module は Action の実行まで）。

---

## 2. zip の入力パターン（展開前）

パス区切りは `/` でも `\` でもよい。ディレクトリのみの entry（末尾 `/`）は無視される。

### 2.1 パターン A — 単一トップレベルディレクトリ（推奨）

zip 内のトップレベルが **1 ディレクトリだけ** のとき、その名前が `{moduleDirectoryName}` になる。  
展開時に zip 内の **同名プレフィックスは剥がされる**（二重ネスト防止）。

**zip 内:**

```text
order.module.zip
└─ order.module/
   ├─ module.yaml
   ├─ order.module.dll
   ├─ SomePrivateLib.dll
   └─ order.module.deps.json
```

**展開後（`--modules-path ./modules` の例）:**

```text
modules/
└─ order.module/
   ├─ module.yaml
   ├─ order.module.dll
   ├─ SomePrivateLib.dll
   └─ order.module.deps.json
```

### 2.2 パターン B — ルート直下にファイル（フラット zip）

zip ルートにファイルがある、またはトップレベルが複数あるとき、  
**zip ファイル名（拡張子除く）** が `{moduleDirectoryName}` になる。リモートの取得元では、OCI はリポジトリ名の最後の段、S3 はキーのファイル名、Git は ModulePath のファイル名（拡張子除く）になる。

**zip 内:**

```text
notify.module.zip
├─ module.yaml
├─ notify.module.dll
└─ notify.module.deps.json
```

**展開後:**

```text
modules/
└─ notify.module/
   ├─ module.yaml
   ├─ notify.module.dll
   └─ notify.module.deps.json
```

### 2.3 パターン C — 複数トップレベルディレクトリ（使えない）

トップレベルディレクトリが複数あり、直下にファイルが無い zip は、`module.yaml` が Module ディレクトリの直下に来ないので拒否する。1 つの zip に入れられる Module は 1 つだけ。

---

## 3. zip に含めるファイル

| 種別 | 含める | 備考 |
|------|--------|------|
| `module.yaml` | **必須** | Module ディレクトリの直下（§1.2） |
| 起動口の DLL | **必須** | `module.yaml` の `entrypoint.assembly` が指すファイル |
| 私有 NuGet 依存の `*.dll` | 必要なら | 起動口の DLL と同じディレクトリ |
| 起動口の DLL と同名の `.deps.json` | publish 時にあれば | `AssemblyDependencyResolver` が参照 |
| `Statevia.Infrastructure.Modules` 等の共有アセンブリ | **不要** | ホスト ALC が Default から共有（同梱しても動作はするが冗長） |

ホストが共有するアセンブリ（同梱不要）:

- `Statevia.Infrastructure.Modules`
- `Statevia.Core.Actions.Abstractions`
- `Statevia.Core.Engine`
- `Microsoft.Extensions.DependencyInjection.Abstractions`

### Module が使ってよい Engine の範囲

`Statevia.Core.Engine` はホストと共有するアセンブリですが、中には Engine の内部向けの型も入っています。Module が依存してよいのは、`Statevia.Core.Engine.Abstractions` 名前空間の型（`IState<TInput, TOutput>`、`StateContext`、`Unit` など）だけです。Action の処理は `IState<,>` を実装して書きます。

- それ以外の Engine の型（`Statevia.Core.Engine.Engine`、`Statevia.Core.Engine.FSM`、`Statevia.Core.Engine.Execution` など）は、Engine の内部変更で予告なく変わります。Module から参照しないでください。
- Module からは、Action の契約（`Statevia.Core.Actions.Abstractions`）とこの範囲を使います。リファレンス Module（`statevia.action.reference.http` / `statevia.action.reference.notification`）も、この範囲だけを使っています（CI の依存方向テストで確かめています）。

---

## 3.1 署名ファイル（任意・Trust 判定用）

Module ディレクトリの直下に次の 2 つを置くと、Service API は登録時に署名を検証して信頼レベル（`TrustLevel`）を決める。署名ファイルが無い Module は `Community` として登録する。

- **ファイル一覧** `{moduleDirectoryName}.files.sha256`: この 2 つを除く全ファイル（サブディレクトリの中も含む）の SHA-256 とパス。`sha256sum` の出力と同じ形で、パスは Module ディレクトリからの相対、区切りは `/`。
- **署名ファイル** `{moduleDirectoryName}.signature.json`: ファイル一覧のバイト列への署名。

```text
0f5c…（64 桁の 16 進）  module.yaml
9ab1…（64 桁の 16 進）  order.module.dll
```

Service API は一覧への署名を確かめたあと、一覧と実際のファイルを突き合わせる。中身の変更、一覧に無いファイル、足りないファイルのどれでも `Untrusted` にする。署名された Module の中のシンボリックリンクも `Untrusted` にする。

発行者・運用者の運用手順は `docs/guides/action-module-signing.md` を参照。

```json
{
  "algorithm": "RSA-SHA256",
  "publicKeyPem": "-----BEGIN PUBLIC KEY-----\n...\n-----END PUBLIC KEY-----",
  "signatureBase64": "<ファイル一覧への署名(Base64)>",
  "signerName": "Statevia Official"
}
```

| フィールド | 必須 | 説明 |
|------------|------|------|
| `algorithm` | 必須 | 現状 `RSA-SHA256` のみ対応 |
| `publicKeyPem` | 必須 | 署名者公開鍵（SubjectPublicKeyInfo, PEM） |
| `signatureBase64` | 必須 | **ファイル一覧のバイト列**への RSA-SHA256（PKCS#1 v1.5）署名 |
| `signerName` | 任意 | **自己申告・表示専用**。信頼判定には使われない |

### 信頼レベルの決定

| 状態 | TrustLevel |
|------|------------|
| 署名ファイルなし | `Community`（`Statevia:Modules:Signing:RequireSignature=true` のときは登録 skip） |
| 署名有効・公開鍵フィンガープリントが許可集合内 | `Verified` |
| 署名有効・公開鍵フィンガープリントが許可集合外 | `Signed`（改ざんなしのみ保証） |
| 署名不正・破損・未対応アルゴリズム、ファイル一覧が無い・中身と合わない | `Untrusted` |

- 許可集合は `Statevia:Modules:Signing:TrustedSignerFingerprints`（公開鍵 SubjectPublicKeyInfo の SHA-256 フィンガープリント、16 進）。
- フィンガープリントは `publicKeyPem` から再計算した値を唯一の根拠とし、manifest 申告値は信頼しない。
- **`Signed` は「改ざんされていないこと」のみ保証**し、運営が署名者を信頼した状態（`Verified`）とは異なる。UI 表示時は `TrustLevel` とセットで提示する。

### 範囲と将来の拡張

- 署名を検査するのは Service API で、常駐の Action Host は検査しない。登録した後の modules ディレクトリの書き換えは、ファイルシステムの権限で防ぐ。
- 鍵漏洩時のローテーションに備え、将来 `RevokedSignerFingerprints`（失効リスト）を追加できる構造とする。

---

## 4. 展開サイズ上限

| 制限 | 値 |
|------|-----|
| 1 entry（1 ファイル）の展開後サイズ | **32 MiB** |
| zip 全体の展開後合計 | **64 MiB** |

超過時は `InvalidOperationException`。大容量モデルやメディアは module zip ではなく Object Storage 等へ置く。

---

## 5. 拒否される zip（展開失敗）

| 例 | 理由 |
|----|------|
| `module.yaml` が無い・違反がある | §1.2。1 つの Action だけの違反でも拒否する |
| 空 zip | エントリなし |
| `../escape.dll` | modules ルート外への解決 |
| トップレベルが `.` | modules ルートそのものを置き換えてしまう |
| `mod/./x.dll` / `mod/lib/../../x.dll` | `.` / `..` セグメント |
| 32 MiB 超の単一ファイル | entry 上限 |
| 合計 64 MiB 超 | archive 上限 |
| 非圧縮サイズ未知の entry | サイズ検証不能 |

拒否したときは、既存の Module ディレクトリに触れない。起動口の型は DLL を load しないと分からないので、install では確かめず、登録のときに確かめる。

リモートの取得元（OCI / S3 / Git）から取った zip は、`module.yaml` の違反では展開を止めない。理由を `GET /v1/admin/modules` に残すため、登録のときに `Skipped` にする。

---

## 6. 上書きと reload

- 同一 `{moduleDirectoryName}` が既にある場合、検査に通ってから **ディレクトリごと削除して**置き換える。
- 新しく置いた Module は、`POST /internal/modules/reload` か再起動で読み込む（`docs/guides/operations-docker.md`）。
- 読み込み済みの Module を置き換えたときは、**再起動するまで古い DLL と `module.yaml` のまま動く**。reload では入れ替わらない。Worker と常駐の Action Host も再起動する。

---

## 7. 作成例（パターン A）

```bash
# publish 成果物から zip を作る例（ディレクトリ名 = my.module）。module.yaml は csproj で出力へコピーするか、手で置く
dotnet publish path/to/MyModule.csproj -c Release -o ./publish/my.module
cd ./publish && zip -r ../my.module.zip my.module
statevia auth login --api-base http://localhost:8080 --tenant default --username ops
statevia module install ../my.module.zip --modules-path ./modules --api-base http://localhost:8080
```

Windows で zip ツールが無い場合は、エクスプローラで `my.module` フォルダを右クリック圧縮し、**ルートが `my.module/` 1 本**になるよう調整する。

---

## 8. 実装参照

| 処理 | 実装 |
|------|------|
| zip 展開・ディレクトリ名決定 | `dotnet/infrastructure/Statevia.Infrastructure.Modules/ModuleZipInstaller.cs` |
| `module.yaml` の読み取りと検証 | `dotnet/infrastructure/Statevia.Infrastructure.Modules/Manifests/ModuleManifestReader.cs` |
| 起動口の型の検証 | `dotnet/infrastructure/Statevia.Infrastructure.Modules/Manifests/ActionEntrypointResolver.cs` |
| 登録 | `dotnet/infrastructure/Statevia.Infrastructure.Modules/ModuleHost.cs` |
| ALC・共有アセンブリ | `dotnet/infrastructure/Statevia.Infrastructure.Modules/ModuleAssemblyLoadContext.cs` |
| 署名検証・Trust 判定 | `dotnet/infrastructure/Statevia.Infrastructure.Modules/ModuleSignatureVerifier.cs`、`ModuleFileList.cs` |
| 単体テスト（展開パターン） | `dotnet/infrastructure/Statevia.Infrastructure.Modules.Tests/ModuleZipInstallerTests.cs` |
