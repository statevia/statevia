namespace Statevia.Infrastructure.Modules;

/// <summary>ローカル filesystem から Action Module を発見する（load は行わない）。</summary>
/// <remarks>
/// <para>正本レイアウト: <c>{modulesRoot}/{tenantKey}/{moduleName}/</c>。</para>
/// <para>
/// テナントディレクトリの直下のディレクトリをすべて返す。<c>module.yaml</c> があるかは ModuleHost が確かめる。
/// 順番はディレクトリ名の昇順（序数比較）とする。同じ Module ID が複数あるときにどれを登録するかを、OS の列挙の順番に左右させない。
/// </para>
/// <para>
/// <see cref="ModuleDiscoveryContext.TenantKey"/> は必須。未設定時は空を返し discover しない。
/// </para>
/// </remarks>
internal sealed class FilesystemModuleSource : IModuleSource
{
    /// <summary>
    /// Filesystem Source の既定優先度。リモート Source（OCI 等）より高くも低くもない
    /// 中位値を採り、単独利用時の後方互換（従来挙動）を保つための基準点とする。
    /// </summary>
    internal const int DefaultPriority = 100;

    private readonly IResolvedModulePathProvider _pathProvider;
    private readonly ILogger<FilesystemModuleSource> _logger;

    /// <summary>新しいインスタンスを初期化する。</summary>
    /// <param name="pathProvider">解決済み modules ルート。</param>
    /// <param name="logger">ログ。</param>
    public FilesystemModuleSource(
        IResolvedModulePathProvider pathProvider,
        ILogger<FilesystemModuleSource> logger)
    {
        _pathProvider = pathProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public int Priority => DefaultPriority;

    /// <inheritdoc />
    public Task<IReadOnlyList<DiscoveredModule>> DiscoverAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var tenantKey = ModuleDiscoveryContext.TenantKey;
        if (string.IsNullOrWhiteSpace(tenantKey))
        {
            FilesystemModuleSourceLog.TenantKeyRequired(_logger);
            return Task.FromResult<IReadOnlyList<DiscoveredModule>>(Array.Empty<DiscoveredModule>());
        }

        var modulesRoot = _pathProvider.ModulesRoot;
        if (!Directory.Exists(modulesRoot))
        {
            FilesystemModuleSourceLog.ModulesRootMissing(_logger, modulesRoot);
            return Task.FromResult<IReadOnlyList<DiscoveredModule>>(Array.Empty<DiscoveredModule>());
        }

        var tenantDirectory = Path.GetFullPath(Path.Combine(modulesRoot, tenantKey));
        IReadOnlyList<DiscoveredModule> discovered = Directory.Exists(tenantDirectory)
            ? Directory.EnumerateDirectories(tenantDirectory)
                .Order(StringComparer.Ordinal)
                .Select(moduleDirectory => new DiscoveredModule(
                    Path.GetFileName(moduleDirectory),
                    moduleDirectory,
                    SourceLabel: "filesystem"))
                .ToList()
            : [];

        return Task.FromResult(discovered);
    }
}

/// <summary><see cref="FilesystemModuleSource"/> 用のログ（<see cref="LoggerMessageAttribute"/>）。</summary>
internal static partial class FilesystemModuleSourceLog
{
    [LoggerMessage(EventId = 60101, Level = LogLevel.Information, Message = "Modules root does not exist yet: {ModulesRoot}")]
    public static partial void ModulesRootMissing(ILogger logger, string modulesRoot);

    [LoggerMessage(
        EventId = 60103,
        Level = LogLevel.Warning,
        Message = "Filesystem module discover skipped: ModuleDiscoveryContext.TenantKey is required")]
    public static partial void TenantKeyRequired(ILogger logger);
}
