# Action Module 署名の運用フロー（発行者・運用者）

| 項目 | 値 |
| --- | --- |
| 種別 | Guide |
| Version | 2.0 |
| 更新日 | 2026-12-30 |
| 関連 | [module-zip-layout.md](../specifications/actions/module-zip-layout.md), [operations-docker.md](operations-docker.md) |

---

**Version 2.0（2026-12-30）**: 署名の対象を、entry DLL からファイル一覧（`{moduleDirectoryName}.files.sha256`）に変えた。以前の署名は `Untrusted` になるので、署名し直す（§3）。

Action Module の署名検証は、Module の **改ざん検知**（Signed）と **運営による信頼**（Verified）を分離する。本書は発行者と運用者の責務と手順を示す。

関連:

- zip 構成・署名ファイル配置: [module-zip-layout 仕様](../specifications/actions/module-zip-layout.md)
- 配置・reload 手順: [operations-docker.md](operations-docker.md)
- 設定キー: `AGENTS.md`（`Statevia:Modules:Signing`）
- 実装: `dotnet/infrastructure/Statevia.Infrastructure.Modules/ModuleSignatureVerifier.cs`

---

## 1. 責務の分離

| ロール | 担うこと | 担保される性質 |
|--------|----------|----------------|
| **発行者** | 鍵ペア生成・ファイル一覧の作成と署名・2 つのファイルの同梱 | 改ざんされていないこと（`Signed`） |
| **運用者** | 信頼するフィンガープリントの登録（`TrustedSignerFingerprints`） | 運営が信頼した署名者であること（`Verified`） |

**重要:** 発行者の手順だけでは `Signed` 止まりとなる。運用者がフィンガープリントを登録して初めて `Verified` に昇格する。`signature.json` 内の `signerName` は自己申告で、信頼判定には使われない（表示専用）。

---

## 2. 全体フロー

```mermaid
sequenceDiagram
    participant Pub as 発行者
    participant Ops as 運用者
    participant Api as Service API

    Pub->>Pub: 鍵ペア生成 (一度だけ)
    Pub->>Pub: ファイル一覧を作って署名 + signature.json 作成
    Pub->>Ops: module zip + 公開鍵を配布
    Ops->>Ops: 公開鍵からフィンガープリントを算出
    Ops->>Ops: 真正性を帯域外で確認 (公式サイト等)
    Ops->>Api: TrustedSignerFingerprints に登録 (appsettings)
    Ops->>Api: module install + reload
    Api->>Api: 署名検証 → TrustLevel 決定
    Note over Api: 登録済み=Verified / 未登録=Signed
```

---

## 3. 発行者の手順

前提: アルゴリズム `RSA-SHA256`、`publicKeyPem` は SubjectPublicKeyInfo（`BEGIN PUBLIC KEY`）、署名対象は **ファイル一覧 `{moduleDirectoryName}.files.sha256` のバイト列**。一覧には、`module.yaml` と依存 DLL を含む全ファイルの SHA-256 を並べる。

```bash
# 1) 鍵ペア生成（秘密鍵は厳重保管。CI のシークレットストア等）
openssl genrsa -out signer-private.pem 2048
openssl rsa -in signer-private.pem -pubout -out signer-public.pem

# 2) ファイル一覧を作る（署名に関わる 2 つのファイルは除く。パスの先頭に ./ を付けない）
#    zip に入れる中身がすべてそろってから作る。後から足したファイルは Untrusted の原因になる
(
  cd order.module
  find . -type f ! -path './order.module.files.sha256' ! -path './order.module.signature.json' -printf '%P\0' \
    | LC_ALL=C sort -z | xargs -0 sha256sum
) > files.sha256
mv files.sha256 order.module/order.module.files.sha256

# 3) ファイル一覧に署名（SHA-256 + PKCS#1 v1.5）
openssl dgst -sha256 -sign signer-private.pem -out sig.bin order.module/order.module.files.sha256
base64 -w0 sig.bin > sig.b64

# 4) signature.json を module ディレクトリ直下に作成
#    ファイル名は {moduleDirectoryName}.signature.json
cat > order.module/order.module.signature.json <<EOF
{
  "algorithm": "RSA-SHA256",
  "publicKeyPem": "$(awk '{printf "%s\\n", $0}' signer-public.pem)",
  "signatureBase64": "$(cat sig.b64)",
  "signerName": "Acme Corp"
}
EOF
```

ファイル一覧は、改行を LF のままにする。署名した後に改行コードや中身を変えると、署名が合わなくなる。`find -printf` は GNU 版の機能なので、macOS では `findutils` を入れて `gfind` を使う。

その後、`docs/specifications/actions/module-zip-layout.md` の手順で zip 化し、**公開鍵（またはフィンガープリント）を別経路で**運用者へ伝える。秘密鍵は配布しない。

---

## 4. 運用者の手順

```bash
# 1) 受け取った公開鍵のフィンガープリント（SubjectPublicKeyInfo(DER) の SHA-256）を算出
openssl pkey -in signer-public.pem -pubin -pubout -outform DER | openssl dgst -sha256
#   例) SHA256(stdin)= 9f86d081...（大小文字・コロン区切りは可。Service API 側で正規化）
```

2. **真正性の確認（帯域外）**: そのフィンガープリントが本当に意図した発行者のものか、公式サイト・契約・別経路で照合する。ここが信頼の起点であり、自動化しない。

3. **信頼登録**: appsettings の `Statevia:Modules:Signing` に登録する。

```json
{
  "Statevia": {
    "Modules": {
      "Signing": {
        "TrustedSignerFingerprints": [ "9F86D081884C7D659A2FEAA0C55AD015A3BF4F1B2B0B822CD15D6C15B0F00A08" ],
        "RequireSignature": false
      }
    }
  }
}
```

4. **配置と反映**:

```bash
statevia auth login --api-base http://localhost:8080 --tenant default --username ops
statevia module install ./order.module.zip --modules-path ./modules --api-base http://localhost:8080
# 新しい Module は内部 reload、置き換えた Module は Service API・Worker・Action Host の再起動で反映する
```

5. **確認**: `GET /v1/admin/modules`（テナント管理者 JWT または `modules.read`）で `status` と `message` を確認する。テナント管理者は Studio の `/admin/modules`（「アクションモジュール」）でも見られる。画面は reload しないので、反映は上の CLI の手順で行う。この一覧は TrustLevel を返さない。

---

## 5. TrustLevel と実行モード

| 状態 | TrustLevel | 本番の実行モード |
|------|------------|------------------|
| `signature.json` なし | `Community`（`RequireSignature=true` なら登録 skip） | OutOfProcess |
| 署名有効・フィンガープリント登録済み | `Verified` | OutOfProcess（開発は InProcess に緩和） |
| 署名有効・フィンガープリント未登録 | `Signed`（改ざんなしのみ保証） | OutOfProcess（緩和なし） |
| 署名不正・破損・未対応アルゴリズム、ファイル一覧が無い・中身と合わない | `Untrusted` | OutOfProcess（saas-shared は Container） |

UI / 一覧で `signerName` を表示する場合は、必ず `TrustLevel` とセットで提示する（例: `Acme Corp (Signed)` / `Acme Corp (Verified)`）。

---

## 6. 鍵ローテーション・失効

- **追加**: 新鍵のフィンガープリントを `TrustedSignerFingerprints` に追記する（旧鍵と一時併存可）。
- **降格**: 漏洩・廃止した鍵はフィンガープリントを配列から除去する。次回の起動で該当 Module は `Verified` → `Signed` に降格する。
- **将来拡張**: 即時の失効リスト（`RevokedSignerFingerprints`）は拡張ポイントとして設計済み（詳細は [actions/platform.md](../specifications/actions/platform.md)）。

---

## 7. セキュリティ上の要点

- 信頼の起点は **運用者の `TrustedSignerFingerprints` のみ**。`signature.json` 同梱の公開鍵・`signerName` は信頼判定に使わない。`signerName` を詐称しても未登録なら `Signed` 止まり。
- フィンガープリントは `publicKeyPem` から **Service API が再計算**した値で照合する（manifest 申告値は不採用）。
- 署名は Module ディレクトリの**全ファイル**に効く。`module.yaml` や依存 DLL の書き換え、足されたファイル、シンボリックリンクがあれば `Untrusted` になる。
- `Untrusted` でも登録はされ、隔離の強い実行モードで動く。登録を止める設定 `RequireSignature=true` が拒むのは、署名ファイルの無い Module だけである。
- 検査するのは登録のときだけで、常駐の Action Host は検査しない。登録した後の書き換えは、modules ディレクトリの権限で防ぐ。
- 秘密鍵は配布・コミットしない。署名は CI 等の保護された環境で行う。
