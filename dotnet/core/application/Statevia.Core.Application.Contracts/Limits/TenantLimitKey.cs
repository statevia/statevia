namespace Statevia.Core.Application.Contracts.Limits;

/// <summary>テナント上限の値の型。</summary>
public enum TenantLimitValueKind
{
    /// <summary>整数。小数部のある値は受け付けない。</summary>
    Integer,

    /// <summary>小数第 2 位までの小数。</summary>
    Decimal2,
}

/// <summary>
/// テナント上限のカタログの 1 キー。キー文字列、値の型、コード窓（下限と絶対天井）を持つ。
/// </summary>
/// <remarks>
/// <para>インスタンスは <see cref="TenantLimitCatalog"/> の静的プロパティだけが作る。カタログは閉じており、自由な文字列のキーは作れない。</para>
/// <para>テナント上書きとデプロイ天井はコード窓の内側だけを動く。コード窓は設定で広げられない。</para>
/// </remarks>
public sealed class TenantLimitKey
{
    /// <summary>カタログのキーを作る。<see cref="TenantLimitCatalog"/> からだけ呼ぶ。</summary>
    /// <param name="name">キー文字列。上書き表の <c>limit_key</c> に保存する。</param>
    /// <param name="kind">値の型。</param>
    /// <param name="minimum">コード下限。</param>
    /// <param name="maximum">コード絶対天井。</param>
    internal TenantLimitKey(string name, TenantLimitValueKind kind, decimal minimum, decimal maximum)
    {
        Name = name;
        Kind = kind;
        Minimum = minimum;
        Maximum = maximum;
    }

    /// <summary>キー文字列（例: <c>sandbox.timeoutSeconds</c>）。</summary>
    public string Name { get; }

    /// <summary>値の型。</summary>
    public TenantLimitValueKind Kind { get; }

    /// <summary>コード下限。</summary>
    public decimal Minimum { get; }

    /// <summary>コード絶対天井。デプロイ天井とテナント上書きはこれを超えられない。</summary>
    public decimal Maximum { get; }

    /// <summary>値がこのキーの型に合うかを返す。</summary>
    /// <param name="value">確かめる値。</param>
    /// <returns>整数キーなら小数部が 0、小数キーなら小数第 2 位までのとき true。</returns>
    public bool IsValidKind(decimal value) => Kind switch
    {
        TenantLimitValueKind.Integer => decimal.Truncate(value) == value,
        TenantLimitValueKind.Decimal2 => decimal.Round(value, 2) == value,
        _ => false,
    };

    /// <summary>値がコード窓（下限から絶対天井まで）の内側かを返す。</summary>
    /// <param name="value">確かめる値。</param>
    /// <returns>内側なら true。</returns>
    public bool IsWithinCodeWindow(decimal value) => value >= Minimum && value <= Maximum;

    /// <inheritdoc />
    public override string ToString() => Name;
}
