namespace Statevia.Infrastructure.Modules.Manifests;

/// <summary>読んでいる途中の値の位置。違反を報告するときだけ文字列にする。</summary>
/// <remarks>深い値の 1 つずつに位置の全体の文字列を作ると、小さなファイルでも大量のメモリを使うため。</remarks>
/// <param name="Parent">親の位置。ルートは <see langword="null"/>。</param>
/// <param name="Key">マップのキー。配列の要素なら <see langword="null"/>。</param>
/// <param name="Index">配列の中の番号。マップの値なら使わない。</param>
internal sealed record ManifestPath(ManifestPath? Parent, string? Key, int Index = 0)
{
    /// <inheritdoc />
    public override string ToString()
    {
        var parent = Parent?.ToString() ?? string.Empty;
        return Key is null ? $"{parent}[{Index}]" : ManifestLocation.Append(parent, Key);
    }
}

/// <summary>違反の位置の表記（例: <c>actions[0].execution.runtime</c>）を組み立てる。</summary>
internal static class ManifestLocation
{
    /// <summary>1 つのキーを位置に載せる長さの上限。作者の書いた長いキーでログが膨らむのを防ぐ。</summary>
    private const int MaxKeyLength = 64;

    /// <summary>位置にキーを足す。</summary>
    /// <param name="parent">親の位置。ルートは空文字。</param>
    /// <param name="key">キー。制御文字は <c>?</c> に置き換え、長すぎる部分は切る（ログの偽装と膨張を防ぐ）。</param>
    /// <returns>キーを足した位置。</returns>
    public static string Append(string parent, string key)
    {
        var safeKey = string.Concat(key.Take(MaxKeyLength).Select(character => char.IsControl(character) ? '?' : character));
        return parent.Length == 0 ? safeKey : $"{parent}.{safeKey}";
    }
}
