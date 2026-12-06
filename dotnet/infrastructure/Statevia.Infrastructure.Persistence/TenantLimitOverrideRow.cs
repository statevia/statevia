namespace Statevia.Infrastructure.Persistence;

/// <summary>テナント上限（ソフトリミット）のテナント上書き。上書きのあるキーだけを疎に保存する。</summary>
/// <remarks>
/// <para>主キーは <see cref="TenantId"/> と <see cref="LimitKey"/> の組で、同じテナントの同じキーは 1 つだけ。行が無いキーの実効値はデプロイ既定になる。</para>
/// <para>DB はキーの名前も値の窓も検査せず、書き込む側がテナント上限のカタログ・コード窓・デプロイ天井で検証する。カタログはコードの閉じた一覧で、キーを足すたびに制約を変えないため。</para>
/// <para>更新者は置かない。テナント削除は他のテナント外部キーと同じ Restrict で、この行が残っているテナントは削除できない。</para>
/// </remarks>
internal sealed class TenantLimitOverrideRow
{
    /// <summary>上書きを持つテナント。主キーの一部。</summary>
    public Guid TenantId { get; set; }

    /// <summary>テナント上限のカタログのキー（<c>sandbox.memoryMiB</c> など）。主キーの一部。最大 64 文字。</summary>
    public string LimitKey { get; set; } = "";

    /// <summary>上書きの値。小数第 2 位まで。整数のキーは小数部が 0 の値だけを保存する。</summary>
    public decimal ValueNumeric { get; set; }

    /// <summary>最終更新時刻（UTC）。</summary>
    public DateTime UpdatedAt { get; set; }
}
