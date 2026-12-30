using Statevia.Infrastructure.Modules.Manifests;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Statevia.Infrastructure.Modules;

/// <summary>ファイル一覧。Module ディレクトリの全ファイルの相対パスと SHA-256 を持つ。署名の対象と、ロード記録の SHA-256 の元になる。</summary>
/// <remarks>
/// <para>
/// 文字列の形は <c>sha256sum</c> の出力と同じ（<c>{64 桁の 16 進}  {相対パス}</c>）。区切りは <c>/</c> で、サブディレクトリの中も含む。
/// ファイル一覧のファイルと署名ファイルは、互いを含められないので除く。
/// </para>
/// <para>
/// セキュリティ: Module ディレクトリ自体と、その中のリンク（シンボリックリンクとジャンクション）は、Module の外を指せるので <see cref="ContainsLink"/> で知らせる。
/// リンクの先は読まない。リンクの項目には、リンク先のパスの文字列のハッシュを入れる。
/// </para>
/// </remarks>
internal sealed class ModuleFileList
{
    private const int HashHexLength = 64;

    /// <summary>ハッシュとパスの間の文字数。<c>sha256sum</c> は空白 2 つ、バイナリモードでは空白と <c>*</c> を書く。</summary>
    private const int SeparatorLength = 2;

    private static readonly EnumerationOptions AllEntries = new()
    {
        AttributesToSkip = FileAttributes.None,
        IgnoreInaccessible = false,
    };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly IReadOnlyDictionary<string, string> _hashes;

    private ModuleFileList(IReadOnlyDictionary<string, string> hashes, bool containsLink)
    {
        _hashes = hashes;
        ContainsLink = containsLink;
    }

    /// <summary>Module ディレクトリ自体か、その中にリンクがあるか。<see cref="TryParse"/> で読んだ一覧では常に <see langword="false"/>。</summary>
    public bool ContainsLink { get; }

    /// <summary>ファイル一覧のファイルのパスを返す。</summary>
    /// <param name="moduleDirectory">Module ディレクトリの絶対パス。</param>
    /// <returns><c>{moduleDirectoryName}.files.sha256</c> の絶対パス。</returns>
    public static string GetFilePath(string moduleDirectory) =>
        Path.Combine(moduleDirectory, $"{GetDirectoryName(moduleDirectory)}.files.sha256");

    /// <summary>署名ファイルのパスを返す。</summary>
    /// <param name="moduleDirectory">Module ディレクトリの絶対パス。</param>
    /// <returns><c>{moduleDirectoryName}.signature.json</c> の絶対パス。</returns>
    public static string GetSignaturePath(string moduleDirectory) =>
        Path.Combine(moduleDirectory, $"{GetDirectoryName(moduleDirectory)}.signature.json");

    /// <summary>ディレクトリの中身から一覧を作る。</summary>
    /// <param name="moduleDirectory">Module ディレクトリの絶対パス。</param>
    /// <returns>一覧。</returns>
    /// <exception cref="IOException">ディレクトリかファイルを読めないとき。</exception>
    /// <exception cref="UnauthorizedAccessException">ディレクトリかファイルを読む権限が無いとき。</exception>
    public static ModuleFileList FromDirectory(string moduleDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleDirectory);

        var excluded = new HashSet<string>(StringComparer.Ordinal)
        {
            Path.GetFileName(GetFilePath(moduleDirectory)),
            Path.GetFileName(GetSignaturePath(moduleDirectory)),
        };
        var root = new DirectoryInfo(moduleDirectory);
        var entries = EnumerateEntries(root)
            .Select(entry => (
                Entry: entry,
                Path: Path.GetRelativePath(moduleDirectory, entry.FullName).Replace(Path.DirectorySeparatorChar, '/')))
            .ToList();

        var hashes = entries
            .Where(item => item.Entry is FileInfo && !excluded.Contains(item.Path))
            .ToDictionary(item => item.Path, item => ComputeHash(item.Entry), StringComparer.Ordinal);
        return new ModuleFileList(hashes, IsLink(root) || entries.Any(item => IsLink(item.Entry)));
    }

    /// <summary><c>sha256sum</c> の形の一覧を読む。</summary>
    /// <remarks>重複したパス、絶対パス、<c>..</c>・<c>\</c>・<c>:</c> を含むパス、形の違う項目が 1 つでもあれば読まない。</remarks>
    /// <param name="content">ファイル一覧のバイト列。</param>
    /// <returns>一覧。形が正しくなければ <see langword="null"/>。</returns>
    public static ModuleFileList? TryParse(ReadOnlySpan<byte> content)
    {
        string text;
        try
        {
            text = StrictUtf8.GetString(content);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        var allValid = text
            .Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => line.Length > 0)
            .All(line => TryParseLine(line, out var path, out var hash) && hashes.TryAdd(path, hash));

        return allValid ? new ModuleFileList(hashes, containsLink: false) : null;
    }

    /// <summary>この一覧（発行者が書いたもの）と、ディレクトリの実際の中身を比べる。</summary>
    /// <param name="actual">ディレクトリから作った一覧。</param>
    /// <returns>最初に見つかった違いの種類。同じなら <see langword="null"/>。</returns>
    public ModuleFileListDifference? FindDifference(ModuleFileList actual)
    {
        ArgumentNullException.ThrowIfNull(actual);

        if (actual._hashes.Keys.Any(path => !_hashes.ContainsKey(path)))
        {
            return ModuleFileListDifference.UnlistedFile;
        }

        if (_hashes.Keys.Any(path => !actual._hashes.ContainsKey(path)))
        {
            return ModuleFileListDifference.MissingFile;
        }

        return _hashes.Any(item => actual._hashes[item.Key] != item.Value)
            ? ModuleFileListDifference.ContentMismatch
            : null;
    }

    /// <summary>一覧全体の SHA-256 を計算する。</summary>
    /// <remarks>パスの文字コード順に並べ、LF で終わる <c>sha256sum</c> の形にした文字列のハッシュ。どのファイルが変わっても値が変わる。</remarks>
    /// <returns>16 進の大文字。</returns>
    public string ComputeSha256()
    {
        var lines = _hashes
            .OrderBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => string.Create(CultureInfo.InvariantCulture, $"{item.Value.ToLowerInvariant()}  {item.Key}\n"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(lines))));
    }

    private static bool TryParseLine(string line, out string path, out string hash)
    {
        path = string.Empty;
        hash = string.Empty;
        if (line.Length <= HashHexLength + SeparatorLength
            || line[HashHexLength] != ' '
            || line[HashHexLength + 1] is not (' ' or '*')
            || !line.Take(HashHexLength).All(char.IsAsciiHexDigit))
        {
            return false;
        }

        path = line[(HashHexLength + SeparatorLength)..];
        hash = line[..HashHexLength].ToUpperInvariant();
        return ModuleRelativePath.IsValid(path);
    }

    /// <summary>ディレクトリの中のファイルとリンクを、サブディレクトリの中まで列挙する。リンクの先はたどらない。</summary>
    private static IEnumerable<FileSystemInfo> EnumerateEntries(DirectoryInfo directory) =>
        directory.EnumerateFileSystemInfos("*", AllEntries)
            .SelectMany(entry => entry is DirectoryInfo child && !IsLink(child) ? EnumerateEntries(child) : [entry]);

    private static bool IsLink(FileSystemInfo entry) => entry.LinkTarget is not null;

    private static string ComputeHash(FileSystemInfo entry)
    {
        if (entry.LinkTarget is { } linkTarget)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(linkTarget)));
        }

        using var stream = File.OpenRead(entry.FullName);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string GetDirectoryName(string moduleDirectory) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(moduleDirectory));
}

/// <summary>ファイル一覧とディレクトリの中身の違いの種類。</summary>
internal enum ModuleFileListDifference
{
    /// <summary>一覧に無いファイルがディレクトリにある。</summary>
    UnlistedFile,

    /// <summary>一覧にあるファイルがディレクトリに無い。</summary>
    MissingFile,

    /// <summary>ファイルの中身が一覧の SHA-256 と違う。</summary>
    ContentMismatch,
}
