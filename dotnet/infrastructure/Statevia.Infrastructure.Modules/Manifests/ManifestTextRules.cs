using Statevia.Core.Actions.Abstractions.Catalog;

namespace Statevia.Infrastructure.Modules.Manifests;

/// <summary>Manifest に書く識別子・表示名・版・型名の形式。</summary>
/// <remarks>
/// これらの値は Catalog のキー、ロード記録、ログに載る。長さと文字を限り、ログの偽装と膨張を防ぐ。
/// </remarks>
internal static class ManifestTextRules
{
    /// <summary>識別子と表示名の長さの上限。一覧とログで扱える長さにする。</summary>
    private const int MaxTextLength = 256;

    /// <summary>型名の長さの上限。名前空間つきの型名として十分な長さにする。</summary>
    private const int MaxTypeNameLength = 512;

    /// <summary>moduleId・actionId として正しいか。英数字と <c>.</c>・<c>_</c>・<c>-</c> だけを認める。</summary>
    /// <remarks><c>.</c> で区切った段が空の値（<c>..</c> や先頭・末尾の <c>.</c>）は認めない。moduleId はディレクトリ名にも使われる形なので、パスとして特別な意味を持たせない。</remarks>
    /// <param name="value">確かめる値。</param>
    /// <returns>正しければ <see langword="true"/>。</returns>
    public static bool IsIdentifier(string value) =>
        value.Length <= MaxTextLength
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
        && value.Split('.').All(segment => segment.Length > 0);

    /// <summary>Statevia 本体の Builtin Action の名前空間に入る ID か。</summary>
    /// <remarks>
    /// Catalog は全テナントで共有する。Module がこの名前空間に別の版を登録すると、版を書かない Builtin の参照が
    /// 1 つに決まらなくなり、ほかのテナントの定義と実行まで失敗する。
    /// </remarks>
    /// <param name="value">moduleId か actionId。</param>
    /// <returns>Builtin の名前空間なら <see langword="true"/>。</returns>
    public static bool IsBuiltinNamespace(string value) =>
        $"{value}.".StartsWith("statevia.action.builtin.", StringComparison.OrdinalIgnoreCase);

    /// <summary>表示名として正しいか。制御文字を認めない。</summary>
    /// <param name="value">確かめる値。</param>
    /// <returns>正しければ <see langword="true"/>。</returns>
    public static bool IsDisplayText(string value) =>
        value.Length <= MaxTextLength && !value.Any(char.IsControl);

    /// <summary>Module の版として正しいか。</summary>
    /// <remarks>
    /// <see cref="ModuleVersion"/> で解析でき、戻した文字列が元と同じものだけを認める。
    /// 定義の import は解析した版を文字列に戻して Catalog を引くので、build metadata（<c>+</c> 以降）のように落ちる部分があると見つからない。
    /// </remarks>
    /// <param name="value">確かめる値。</param>
    /// <returns>正しければ <see langword="true"/>。</returns>
    public static bool IsVersion(string value) =>
        IsIdentifier(value)
        && ModuleVersion.TryParse(value, out var version)
        && string.Equals(version.ToString(), value, StringComparison.Ordinal);

    /// <summary>文書の URL として正しいか。<c>http</c> と <c>https</c> の絶対 URL だけを認める。</summary>
    /// <remarks>セキュリティ: API の利用者がリンクとして開く値なので、<c>javascript:</c> などのスクリプトが動く URL を載せない。</remarks>
    /// <param name="value">確かめる値。</param>
    /// <returns>正しければ <see langword="true"/>。</returns>
    public static bool IsDocumentationUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url)
        && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp);

    /// <summary>起動口の型名として正しいか。</summary>
    /// <remarks>
    /// セキュリティ: 型引数（<c>[</c>・<c>]</c>・<c>,</c>）を認めない。.NET は型名の入れ子を再帰で読むので、
    /// 深い入れ子を渡すとスタックを使い切り、例外として拾えずにプロセスごと落ちる。別の assembly を指定する口も閉じる。
    /// 入れ子の型の <c>+</c> は認める。
    /// </remarks>
    /// <param name="value">確かめる値。</param>
    /// <returns>正しければ <see langword="true"/>。</returns>
    public static bool IsTypeName(string value) =>
        value.Length is > 0 and <= MaxTypeNameLength
        && value.All(character => char.IsLetterOrDigit(character) || character is '.' or '_' or '+' or '`');
}
