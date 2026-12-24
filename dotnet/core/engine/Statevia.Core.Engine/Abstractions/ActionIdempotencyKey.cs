using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Statevia.Core.Engine.Abstractions;

/// <summary>
/// Action の冪等キーを作る。同じ論理的な呼び出し（実行・State・Occurrence が同じ）には、常に同じキーを返す。
/// </summary>
/// <remarks>
/// <para>
/// 形式は <c>v1:</c> + base64url(SHA-256(<c>executionId</c> + <c>\n</c> + <c>stateName</c> + <c>\n</c> + <c>occurrence</c>))。
/// Restore の後の再発行でも、保存した Occurrence を使えば、停止の前と同じキーになる。
/// 外部のサービスは、このキーで再発行された呼び出しを見分けて、副作用を冪等にできる。
/// </para>
/// <para>
/// State 名は、大文字小文字を区別せずに同じキーになるよう、固定の規則（<see cref="string.ToUpperInvariant"/>）でそろえてから使う。
/// 定義の中の State 名は大文字小文字を区別しない辞書で引くので、遷移先を別の表記で書いてもキーは変わらない。
/// </para>
/// <para>
/// 利用者が付ける <c>X-Idempotency-Key</c> や <c>command_dedup</c> の冪等キーとは別の値である。
/// </para>
/// </remarks>
public static class ActionIdempotencyKey
{
    /// <summary>キー形式の版を表す接頭辞。</summary>
    public const string Prefix = "v1:";

    /// <summary>
    /// 冪等キーを作る。
    /// </summary>
    /// <param name="executionId">実行 ID。</param>
    /// <param name="stateName">State 名。大文字小文字の違いはキーに影響しない。</param>
    /// <param name="occurrence">同じ State を何回目に通るか（1 始まり）。</param>
    /// <returns>冪等キー（<c>v1:</c> で始まる文字列）。</returns>
    /// <exception cref="ArgumentException"><paramref name="executionId"/> か <paramref name="stateName"/> が空のとき。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="occurrence"/> が 1 未満のとき。</exception>
    public static string Create(string executionId, string stateName, int occurrence)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateName);
        ArgumentOutOfRangeException.ThrowIfLessThan(occurrence, 1);

        var material = string.Create(
            CultureInfo.InvariantCulture,
            $"{executionId}\n{stateName.ToUpperInvariant()}\n{occurrence}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Prefix + Base64Url.EncodeToString(hash);
    }
}
