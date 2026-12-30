using Statevia.Infrastructure.Modules.Manifests;
using System.IO.Compression;

namespace Statevia.Infrastructure.Modules;

/// <summary>
/// Action Module 配布 zip を modules ルート配下へ安全に展開するユーティリティ。
/// </summary>
/// <remarks>
/// <para>
/// CLI の <c>statevia module install</c> と、リモートの取得元（OCI / S3 / Git）から呼び出される。展開結果は
/// <c>{modulesRoot}/{moduleDirectoryName}/</c> となり、Service API の filesystem module scan の対象になる。
/// </para>
/// <para><b>置き換えの手順</b></para>
/// <list type="bullet">
/// <item>一時ディレクトリへ展開し、すべての検査に通ってから、既存の module ディレクトリを消して置き換える。拒否した zip は既存の Module に触れない。</item>
/// <item><c>module.yaml</c> は最後に書く。途中で発見されても、ファイルのそろわない Module を登録しないため。</item>
/// </list>
/// <para><b>module ディレクトリ名の決定</b></para>
/// <list type="bullet">
/// <item>zip 内のトップレベルが単一ディレクトリのみ（直下のファイルは無い） → その名前を使用。entry 先頭の同名プレフィックスは剥がして展開（二重ネスト防止）。</item>
/// <item>それ以外（ルート直下のファイル、複数トップレベル） → zip ファイル名（拡張子除く）を使用。</item>
/// </list>
/// <para><b>セキュリティ</b></para>
/// <list type="bullet">
/// <item>パストラバーサル（<c>..</c> / <c>.</c> セグメント、modules ルート外・module ディレクトリ外への脱出）を拒否。modules ルートそのものへの展開も、ほかの Module を消すので拒否。</item>
/// <item>zip bomb 対策として展開後サイズを制限（entry あたり 32 MiB、archive 合計 64 MiB）。中央ディレクトリと実展開バイトの乖離はストリーム読み込み中にも検証。</item>
/// <item>非圧縮サイズが未知（<see cref="ZipArchiveEntry.Length"/> &lt; 0）の entry は拒否。</item>
/// </list>
/// </remarks>
public static class ModuleZipInstaller
{
    /// <summary>
    /// zip の <c>module.yaml</c> を検査し、modules ルート配下へ配置する。
    /// </summary>
    /// <remarks>
    /// 検査は、assembly を load しなくても分かること（スキーマとパス）に限る。起動口の型は、ホストが登録のときに確かめる。
    /// 一部の Action だけの違反も拒否する。動いている Module を、Action の欠けた Module に置き換えないため。
    /// </remarks>
    /// <param name="zipFilePath">zip ファイルの絶対または相対パス。</param>
    /// <param name="modulesRoot">modules ルートの絶対または相対パス。存在しない場合は作成する。</param>
    /// <returns>展開先 module ディレクトリの絶対パス。</returns>
    /// <exception cref="ArgumentException"><paramref name="zipFilePath"/> または <paramref name="modulesRoot"/> が空。</exception>
    /// <exception cref="FileNotFoundException"><paramref name="zipFilePath"/> が存在しない。</exception>
    /// <exception cref="InvalidOperationException"><c>module.yaml</c> が無い・違反がある、空 zip、展開先の決定不能、パストラバーサル、サイズ上限超過。</exception>
    public static string Install(string zipFilePath, string modulesRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipFilePath);

        var fullZipPath = Path.GetFullPath(zipFilePath);
        if (!File.Exists(fullZipPath))
        {
            throw new FileNotFoundException($"Module zip not found: '{fullZipPath}'.", fullZipPath);
        }

        using var archive = ZipFile.OpenRead(fullZipPath);
        return ExtractAndReplace(archive, Path.GetFileNameWithoutExtension(fullZipPath), modulesRoot, EnsureManifestIsValid);
    }

    /// <summary>
    /// <c>module.yaml</c> を検査せずに、zip を modules ルート配下へ配置する。
    /// </summary>
    /// <remarks>
    /// リモートの取得元が使う。ここで拒否するとロード記録に残らないので、<c>module.yaml</c> の検査は ModuleHost に任せる。
    /// </remarks>
    /// <param name="zipContent">zip のバイト列。</param>
    /// <param name="defaultDirectoryName">zip が単一のトップレベルディレクトリを持たないときの、Module ディレクトリの名前。取得のたびに変わらない値を渡す。</param>
    /// <param name="modulesRoot">展開先の親ディレクトリ。存在しない場合は作成する。</param>
    /// <returns>展開先 module ディレクトリの絶対パス。</returns>
    /// <exception cref="ArgumentException"><paramref name="modulesRoot"/> が空。</exception>
    /// <exception cref="InvalidDataException">zip として読めない。</exception>
    /// <exception cref="InvalidOperationException">空 zip、展開先の決定不能、パストラバーサル、サイズ上限超過。</exception>
    internal static string Extract(byte[] zipContent, string defaultDirectoryName, string modulesRoot)
    {
        using var archive = new ZipArchive(new MemoryStream(zipContent, writable: false), ZipArchiveMode.Read);
        return ExtractAndReplace(archive, defaultDirectoryName, modulesRoot, static _ => { });
    }

    private static string ExtractAndReplace(
        ZipArchive archive,
        string defaultDirectoryName,
        string modulesRoot,
        Action<string> validate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modulesRoot);

        if (archive.Entries.Count == 0)
        {
            throw new InvalidOperationException("Module zip is empty.");
        }

        var fullModulesRoot = Path.GetFullPath(modulesRoot);
        var topLevelDirectoryName = FindSingleTopLevelDirectory(archive);
        var directoryName = topLevelDirectoryName ?? RequireDirectoryName(defaultDirectoryName);
        var targetDirectory = Path.GetFullPath(Path.Combine(fullModulesRoot, directoryName));

        // Windows は末尾のドットと空白を落とすので、"..." は modules ルートそのものを指す。OS に依らず拒否する。
        if (directoryName[^1] is '.' or ' ' || !IsInsideDirectory(fullModulesRoot, targetDirectory))
        {
            throw new InvalidOperationException("Resolved module directory escapes modules root.");
        }

        ValidateArchiveUncompressedSize(archive);

        var stagingDirectory = Directory.CreateTempSubdirectory("statevia-module-").FullName;
        try
        {
            ExtractEntries(archive, stagingDirectory, stripTopLevelPrefix: topLevelDirectoryName is not null);
            validate(stagingDirectory);
            ReplaceDirectory(stagingDirectory, targetDirectory);
        }
        finally
        {
            Directory.Delete(stagingDirectory, recursive: true);
        }

        return targetDirectory;
    }

    private static void ExtractEntries(ZipArchive archive, string destinationRoot, bool stripTopLevelPrefix)
    {
        var archiveBytesExtracted = 0L;
        foreach (var entry in archive.Entries.Where(IsFileEntry))
        {
            var relativePath = NormalizeEntryRelativePath(entry.FullName, stripTopLevelPrefix);
            var destinationPath = Path.GetFullPath(Path.Combine(destinationRoot, relativePath));
            if (!IsInsideDirectory(destinationRoot, destinationPath))
            {
                throw new InvalidOperationException($"Zip entry '{entry.FullName}' escapes module directory.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            ExtractEntrySafely(entry, destinationPath, ref archiveBytesExtracted);
        }
    }

    /// <summary>展開した <c>module.yaml</c> に、Module と Action のどちらの違反も無いことを確かめる。</summary>
    /// <param name="moduleDirectory">展開した Module ディレクトリ。</param>
    private static void EnsureManifestIsValid(string moduleDirectory)
    {
        var result = ModuleManifestReader.Read(moduleDirectory);
        var violations = result.Violations
            .Concat(result.RejectedActions.SelectMany(action => action.Violations))
            .Select(violation => violation.Location.Length == 0
                ? violation.Detail
                : $"{violation.Location}: {violation.Detail}")
            .ToList();
        if (violations.Count > 0)
        {
            throw new InvalidOperationException($"module.yaml is not valid. {string.Join(' ', violations)}");
        }
    }

    /// <summary>既存の module ディレクトリを消し、展開済みのファイルを写す。</summary>
    /// <remarks>一時ディレクトリは別のボリュームにあることがあるので、移動ではなく写す。</remarks>
    /// <param name="sourceDirectory">展開済みのディレクトリ。</param>
    /// <param name="targetDirectory">module ディレクトリ。</param>
    private static void ReplaceDirectory(string sourceDirectory, string targetDirectory)
    {
        if (Directory.Exists(targetDirectory))
        {
            Directory.Delete(targetDirectory, recursive: true);
        }

        Directory.CreateDirectory(targetDirectory);

        var relativePaths = Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(sourceDirectory, path))
            .OrderBy(path => string.Equals(path, ModuleManifest.FileName, StringComparison.Ordinal));
        foreach (var relativePath in relativePaths)
        {
            var destinationPath = Path.Combine(targetDirectory, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.Copy(Path.Combine(sourceDirectory, relativePath), destinationPath);
        }
    }

    /// <summary>パスが、ディレクトリそのものではなく、その中を指すか。</summary>
    private static bool IsInsideDirectory(string directory, string path) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>1 zip entry の展開後サイズ上限（32 MiB）。</summary>
    /// <remarks>Action Module（Module の assembly と私有依存）の実用的上限。zip bomb 対策。</remarks>
    private const long MaxEntryUncompressedBytes = 32L * 1024 * 1024;

    /// <summary>1 zip 全体の展開後サイズ上限（64 MiB）。</summary>
    /// <remarks>複数 entry の合算に対する zip bomb 対策。</remarks>
    private const long MaxArchiveUncompressedBytes = 64L * 1024 * 1024;

    /// <summary>中央ディレクトリに記録された非圧縮サイズの合計が archive 上限以内か検証する。</summary>
    /// <param name="archive">読み取り中の zip。</param>
    private static void ValidateArchiveUncompressedSize(ZipArchive archive)
    {
        long totalUncompressedBytes = 0;
        foreach (var entry in archive.Entries.Where(IsFileEntry))
        {
            var entryLength = entry.Length;
            if (entryLength < 0)
            {
                throw new InvalidOperationException($"Zip entry '{entry.FullName}' has unknown uncompressed size.");
            }

            if (entryLength > MaxEntryUncompressedBytes)
            {
                throw new InvalidOperationException($"Zip entry '{entry.FullName}' exceeds maximum allowed size.");
            }

            totalUncompressedBytes += entryLength;
            if (totalUncompressedBytes > MaxArchiveUncompressedBytes)
            {
                throw new InvalidOperationException("Module zip exceeds maximum allowed uncompressed size.");
            }
        }
    }

    /// <summary>
    /// 1 entry をストリーム展開し、entry / archive 双方のサイズ上限を逐次検証する。
    /// </summary>
    /// <param name="entry">展開対象 entry。</param>
    /// <param name="destinationPath">書き込み先ファイルパス。</param>
    /// <param name="archiveBytesExtracted">これまでに展開した archive 合計バイト数（呼び出し側で累積）。</param>
    private static void ExtractEntrySafely(ZipArchiveEntry entry, string destinationPath, ref long archiveBytesExtracted)
    {
        using var entryStream = entry.Open();
        using var fileStream = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            options: FileOptions.SequentialScan);

        var buffer = new byte[81920];
        long entryBytesExtracted = 0;
        int bytesRead;
        while ((bytesRead = entryStream.Read(buffer, 0, buffer.Length)) > 0)
        {
            entryBytesExtracted += bytesRead;
            if (entryBytesExtracted > MaxEntryUncompressedBytes)
            {
                throw new InvalidOperationException($"Zip entry '{entry.FullName}' exceeds maximum allowed size.");
            }

            archiveBytesExtracted += bytesRead;
            if (archiveBytesExtracted > MaxArchiveUncompressedBytes)
            {
                throw new InvalidOperationException("Module zip exceeds maximum allowed uncompressed size.");
            }

            fileStream.Write(buffer, 0, bytesRead);
        }
    }

    /// <summary>zip のすべての entry が 1 つのトップレベルディレクトリの中にあれば、その名前を返す。</summary>
    /// <param name="archive">読み取り中の zip。</param>
    /// <returns>ディレクトリ名。直下にファイルがあるか、トップレベルが複数あれば <see langword="null"/>。</returns>
    private static string? FindSingleTopLevelDirectory(ZipArchive archive)
    {
        var topLevelNames = archive.Entries
            .Select(entry => GetTopLevelSegment(entry.FullName))
            .Where(segment => !string.IsNullOrWhiteSpace(segment))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var hasRootFile = archive.Entries.Any(entry => IsFileEntry(entry)
            && !NormalizeSeparators(entry.FullName).Contains('/', StringComparison.Ordinal));

        return topLevelNames is [var name] && !hasRootFile ? name : null;
    }

    /// <summary>トップレベルが 1 つのディレクトリでない zip の、展開先のディレクトリ名を確かめて返す。</summary>
    private static string RequireDirectoryName(string directoryName) =>
        string.IsNullOrWhiteSpace(directoryName)
            ? throw new InvalidOperationException("Unable to determine module directory name from zip.")
            : directoryName.Trim();

    /// <summary>ファイルの entry か。区切りで終わる entry はディレクトリを表す。</summary>
    private static bool IsFileEntry(ZipArchiveEntry entry) => entry.FullName is not [.., '/' or '\\'];

    /// <summary>entry パスの区切りを <c>/</c> にそろえ、前後の区切りを除く。</summary>
    private static string NormalizeSeparators(string entryFullName) => entryFullName.Replace('\\', '/').Trim('/');

    /// <summary>entry パスの先頭セグメント（トップレベルディレクトリまたはファイル名）を返す。</summary>
    private static string GetTopLevelSegment(string entryFullName)
    {
        var normalized = NormalizeSeparators(entryFullName);
        var slashIndex = normalized.IndexOf('/', StringComparison.Ordinal);
        return slashIndex < 0 ? normalized : normalized[..slashIndex];
    }

    /// <summary>
    /// zip entry を module ディレクトリ内の相対パスへ正規化する。
    /// </summary>
    /// <param name="entryFullName">zip 内の entry フルパス。</param>
    /// <param name="stripTopLevelPrefix">先頭の module ディレクトリ名プレフィックスを除去するか。</param>
    /// <returns>OS パス区切りに変換した相対パス。</returns>
    /// <exception cref="InvalidOperationException"><c>.</c> または <c>..</c> セグメントを含む。</exception>
    private static string NormalizeEntryRelativePath(string entryFullName, bool stripTopLevelPrefix)
    {
        var normalized = entryFullName.Replace('\\', '/').TrimStart('/');
        if (stripTopLevelPrefix)
        {
            var slashIndex = normalized.IndexOf('/', StringComparison.Ordinal);
            if (slashIndex >= 0)
            {
                normalized = normalized[(slashIndex + 1)..];
            }
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment is "." or ".."))
        {
            throw new InvalidOperationException($"Zip entry '{entryFullName}' contains invalid path segments.");
        }

        return Path.Combine(segments);
    }
}
