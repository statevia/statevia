namespace Statevia.Infrastructure.Modules.Manifests;

/// <summary>Manifest の違反。作者が直せるように、理由の種類とキーの位置を持つ。</summary>
/// <remarks>
/// Manifest に書かれた値は入れない（秘密が書かれていてもログに出さないため）。
/// 位置には作者の書いたキーの名前が入るので、テナントに返す文には使わず、ログだけに出す。
/// </remarks>
/// <param name="Reason">理由の種類。</param>
/// <param name="Location">キーの位置（例: <c>actions[0].execution.runtime</c>）。YAML として読めないときと、キーが重複しているときは行番号。ファイル全体の違反は空文字。</param>
/// <param name="Detail">直し方の手がかりになる説明。値を含まない。</param>
public sealed record ModuleManifestViolation(
    ModuleManifestViolationReason Reason,
    string Location,
    string Detail);

/// <summary>Manifest の違反の理由の種類。</summary>
public enum ModuleManifestViolationReason
{
    /// <summary><c>module.yaml</c> が無い。</summary>
    ManifestMissing,

    /// <summary>ファイルを読めない（権限、I/O の失敗）。</summary>
    Unreadable,

    /// <summary>大きさの上限を超えている。</summary>
    TooLarge,

    /// <summary>YAML として読めない。UTF-8 でない、エイリアスを含む、深すぎる、複数の文書を含む場合もここに入る。</summary>
    InvalidYaml,

    /// <summary>同じキーが 2 回ある。</summary>
    DuplicateKey,

    /// <summary>スキーマに無いキーがある。</summary>
    UnknownKey,

    /// <summary>値の型が違う。</summary>
    InvalidType,

    /// <summary>必須の値が無い、または空である。</summary>
    MissingValue,

    /// <summary>値が許された範囲・選択肢に無い。</summary>
    InvalidValue,

    /// <summary>同じ actionId が 2 回ある。</summary>
    DuplicateActionId,

    /// <summary>actionId が <c>{moduleId}.{actionName}</c> の形でない。</summary>
    NamespaceMismatch,

    /// <summary>moduleId か actionId が、Module の使えない名前空間（Builtin）にある。</summary>
    ReservedNamespace,

    /// <summary>使えない runtime が書かれている。</summary>
    UnsupportedRuntime,

    /// <summary>パスが Module ディレクトリの中を指していない。</summary>
    PathOutsideModule,

    /// <summary>UI 情報の i18n キーが規則に合わない。</summary>
    InvalidUiMetadata,
}
