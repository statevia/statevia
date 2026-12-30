using System.Diagnostics.CodeAnalysis;

namespace Statevia.Service.Cli.Infrastructure;

/// <summary><c>api-base</c>（Service API の基底 URL）の入力検証。</summary>
/// <remarks>
/// <para>受け付けるのは <c>http</c> と <c>https</c> の絶対 URL だけ。API を呼ぶサブコマンドと <c>config set</c> で共用する。</para>
/// <para>
/// <c>localhost:8080</c> のように <c>http://</c> を付け忘れた値も、<see cref="Uri"/> はスキームが <c>localhost</c> の絶対 URL として
/// 受け付ける。そのまま送ると <see cref="HttpClient"/> が <see cref="NotSupportedException"/> を投げるので、送る前に断る。
/// </para>
/// </remarks>
internal static class CliApiBaseUrl
{
    /// <summary>不正な値のエラーに添える、正しい形の案内。</summary>
    internal const string FormatHint = "Use an absolute http:// or https:// URL (e.g. http://localhost:8080).";

    /// <summary>API を呼ぶサブコマンドが不正な値に出すエラー。値を読んだ源泉の候補を並べ、直す場所が分かるようにする。</summary>
    internal const string InvalidMessage =
        "Invalid api-base URL (--api-base / STATEVIA_API_BASE / home config apiBase). " + FormatHint;

    /// <summary>値を基底 URL として解釈する。</summary>
    /// <param name="value">利用者入力または保存済みの値。</param>
    /// <param name="uri">成功時の絶対 URL。</param>
    /// <returns><c>http</c> か <c>https</c> の絶対 URL なら true。</returns>
    public static bool TryParse(string? value, [NotNullWhen(true)] out Uri? uri)
    {
        if (Uri.TryCreate(value?.Trim(), UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return true;
        }

        uri = null;
        return false;
    }
}
