namespace Statevia.Infrastructure.Modules.Manifests;

/// <summary>Module の作者が書いた相対パスが、Module ディレクトリの中を指すかを確かめる。</summary>
/// <remarks>
/// 判定は文字列だけで行い、OS によらず同じ結果にする。区切りは <c>/</c> だけを認める。
/// <c>\</c> と <c>:</c> は、Windows では区切り・ドライブ・代替ストリームになるので、どの OS でも拒否する。
/// </remarks>
internal static class ModuleRelativePath
{
    /// <summary>Module ディレクトリの中を指す相対パスとして正しいか。</summary>
    /// <param name="path">確かめるパス。</param>
    /// <returns>
    /// 正しければ <see langword="true"/>。絶対パス、空の段、<c>.</c> か空白で終わる段（<c>.</c>・<c>..</c> を含む。Windows は末尾を落として読む）、
    /// <c>\</c>・<c>:</c>・制御文字を含むパスは <see langword="false"/>。
    /// </returns>
    public static bool IsValid(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        return !path.Any(character => character is '\\' or ':' || char.IsControl(character))
            && path.Split('/').All(segment => segment.Length > 0 && segment[^1] is not ('.' or ' '));
    }
}
