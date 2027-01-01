using System.Security.Cryptography;
using System.Text;

namespace Statevia.Core.Application.Services;

/// <summary>
/// HTTP 冪等キーから <c>event_delivery_dedup.client_event_id</c> 用の GUID を決定する。
/// </summary>
internal static class ClientEventIdResolver
{
    /// <summary>
    /// <paramref name="idempotencyKey"/> が RFC 形式の GUID ならその値を返す。
    /// 非 GUID のときは SHA-256 先頭 16 バイトから名前空間付き UUID 風の値を生成する。
    /// キーが無いときは <paramref name="idGenerator"/> で新規 GUID を返す（再送単位の冪等は持たない）。
    /// </summary>
    /// <param name="idempotencyKey">冪等キー。null・空白なら新しい GUID を採番する。</param>
    /// <param name="idGenerator">キーが無いときに GUID を採番するジェネレーター。</param>
    /// <returns>クライアントイベント ID。キーがあれば、同じキーからは同じ値になる。</returns>
    public static Guid FromIdempotencyKey(string? idempotencyKey, IIdGenerator idGenerator)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            return idGenerator.NewSequentialGuid();

        var trimmed = idempotencyKey.Trim();
        if (Guid.TryParse(trimmed, out var parsed))
            return parsed;

        return FromText(trimmed);
    }

    /// <summary>再開の work item から、適用済みの記録のキーを決める。同じ work item からは、取り直しても同じ値になる。</summary>
    /// <remarks>専用の接頭辞を付けてハッシュにする。利用者が冪等キーに指定した GUID と重ならないようにするため。</remarks>
    /// <param name="workItemId">再開の work item の ID。</param>
    /// <returns>適用済みの記録のキー。</returns>
    public static Guid FromResumeWorkItem(Guid workItemId) => FromText($"resume-work-item:{workItemId:D}");

    private static Guid FromText(string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        Span<byte> bytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(bytes);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }
}
