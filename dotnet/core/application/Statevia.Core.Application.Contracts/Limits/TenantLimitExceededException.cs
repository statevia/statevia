using System.Globalization;

namespace Statevia.Core.Application.Contracts.Limits;

/// <summary>
/// テナント内の作成件数がテナント上限（ソフトリミット）の実効値に達していて、作成を拒否したときにスローする。HTTP 422 <c>TENANT_LIMIT_EXCEEDED</c> に写像する。
/// </summary>
/// <remarks>
/// <para>Project の作成、定義の作成と復元、定期実行の作成が、認可と入力の検証のあとに投げる。権限の無い呼び出し元には届かない。</para>
/// <para>持つのはキーの名前と上限の件数だけで、いま何件あるかは持たない。メッセージは英語の固定の文で、そのままクライアントへ返してよい。</para>
/// <para><see cref="ArgumentException"/> からは派生させない。入力の誤り（<c>VALIDATION_ERROR</c>）と区別して、画面が上限の案内を出せるようにするため。</para>
/// </remarks>
public sealed class TenantLimitExceededException : Exception
{
    /// <summary><see cref="TenantLimitExceededException"/> を生成する。</summary>
    /// <param name="key">達した上限のキー。</param>
    /// <param name="limit">そのテナントの実効値（上限の件数）。</param>
    public TenantLimitExceededException(TenantLimitKey key, int limit)
        : base(CreateMessage(key, limit))
    {
        LimitKey = key.Name;
        Limit = limit;
    }

    /// <summary>達した上限のキーの名前（例: <c>tenant.projects</c>）。</summary>
    public string LimitKey { get; }

    /// <summary>そのテナントの実効値（上限の件数）。</summary>
    public int Limit { get; }

    private static string CreateMessage(TenantLimitKey key, int limit)
    {
        ArgumentNullException.ThrowIfNull(key);
        return string.Create(CultureInfo.InvariantCulture, $"The tenant limit '{key.Name}' ({limit}) has been reached.");
    }
}
