namespace Statevia.Core.Application.Contracts.Auditing;

/// <summary>監査記録のペイロードで、項目の変更前と変更後の値。</summary>
/// <remarks>秘密の項目には使わない。秘密の項目は <see cref="AuditChangedFields"/> で名前だけを残す。</remarks>
/// <param name="Before">変更前の値。</param>
/// <param name="After">変更後の値。</param>
public sealed record AuditValueChange(object? Before, object? After);

/// <summary>値を残さず、変えた項目の名前だけを残すペイロード（パスワードなど秘密の項目）。</summary>
/// <param name="ChangedFields">変えた項目の名前。</param>
public sealed record AuditChangedFields(IReadOnlyList<string> ChangedFields);

/// <summary>値を残す項目の前後と、値を残さず名前だけを残す項目を一緒に持つ更新のペイロード。</summary>
/// <remarks>
/// 秘密か個人情報を含みうる項目（SMTP のパスワード・ユーザー・既定 From、Action の別名の値、定期実行の開始 input）は
/// <see cref="ChangedFields"/> に名前だけを入れる。どちらも変わった項目だけを入れ、無ければ空にする。
/// </remarks>
/// <param name="Changes">値を残す項目の変更前と変更後。</param>
/// <param name="ChangedFields">値を残さない、変えた項目の名前。</param>
public sealed record AuditChangeSet(
    IReadOnlyDictionary<string, AuditValueChange> Changes,
    IReadOnlyList<string> ChangedFields);

/// <summary>決まった形の監査記録のペイロード。</summary>
public static class AuditPayloads
{
    /// <summary>パスワードを変えた（平文もハッシュも残さない）。</summary>
    public static AuditChangedFields PasswordChanged { get; } = new(["password"]);
}
