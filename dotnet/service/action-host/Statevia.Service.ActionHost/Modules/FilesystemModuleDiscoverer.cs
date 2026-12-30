namespace Statevia.Service.ActionHost.Modules;

/// <summary>modules ルートから Module ディレクトリを列挙する（load は行わない）。</summary>
/// <remarks>
/// 直下はテナントディレクトリ、その子が Module ディレクトリである。データベースは見ない。
/// <c>module.yaml</c> があるかは <see cref="ActionHostModuleLoader"/> が確かめ、無ければ理由をログに残す。
/// </remarks>
internal sealed class FilesystemModuleDiscoverer
{
    private readonly ILogger<FilesystemModuleDiscoverer> _logger;

    /// <summary>新しいインスタンスを初期化する。</summary>
    /// <param name="logger">ログ。</param>
    public FilesystemModuleDiscoverer(ILogger<FilesystemModuleDiscoverer> logger) =>
        _logger = logger;

    /// <summary>テナントディレクトリの子から Action Module を発見する。</summary>
    /// <param name="modulesRoot">modules ルート絶対パス。</param>
    /// <param name="cancellationToken">キャンセル。</param>
    /// <returns>発見済み module 一覧。直下のテナントディレクトリ自体は含まない。</returns>
    /// <remarks>
    /// 配置は <c>{modulesRoot}/{tenantKey}/{moduleDirectoryName}/</c>。子ディレクトリのさらに下は見ない。
    /// 順番はディレクトリ名の昇順（序数比較）で、Service API と同じである。
    /// </remarks>
    public IReadOnlyList<DiscoveredModule> Discover(string modulesRoot, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modulesRoot);
        cancellationToken.ThrowIfCancellationRequested();

        if (!Directory.Exists(modulesRoot))
        {
            FilesystemModuleDiscovererLog.ModulesRootMissing(_logger, modulesRoot);
            return Array.Empty<DiscoveredModule>();
        }

        return Directory.EnumerateDirectories(Path.GetFullPath(modulesRoot))
            .Order(StringComparer.Ordinal)
            .SelectMany(tenantDirectory =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Directory.EnumerateDirectories(tenantDirectory).Order(StringComparer.Ordinal);
            })
            .Select(moduleDirectory => new DiscoveredModule(Path.GetFileName(moduleDirectory), moduleDirectory))
            .ToList();
    }
}

/// <summary><see cref="FilesystemModuleDiscoverer"/> 用のログ（<see cref="LoggerMessageAttribute"/>）。</summary>
internal static partial class FilesystemModuleDiscovererLog
{
    [LoggerMessage(EventId = 62101, Level = LogLevel.Information, Message = "Modules root does not exist yet: {ModulesRoot}")]
    public static partial void ModulesRootMissing(ILogger logger, string modulesRoot);
}
