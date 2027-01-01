using Microsoft.Extensions.Options;
using Statevia.Infrastructure.Modules;
using Statevia.Infrastructure.Security;
using System.Reflection;

namespace Statevia.Service.Api.Hosting;

/// <summary>起動時 Module scan と add-only filesystem watcher。</summary>
/// <remarks>
/// 起動時は Active テナントごとに filesystem discover し、続けて remote Source を default テナントの所有として load する。
/// remote Source は全体で共有するので、default テナントが Active でなければ、ほかのテナントの所有にせず、読まずに警告を残す。
/// 設定の OwnerTenantId があるときは、テナントの状態を見ずに、すべてをその所有として load する。
/// watcher は作成パス先頭セグメントから tenant_key を推定し、当該テナントのみ reload する。
/// </remarks>
internal sealed class ModuleLoadHostedService : IHostedService, IDisposable
{
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(500);

    private readonly ModuleLoadHostedServiceDependencies _dependencies;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<ModuleHostOptions> _options;
    private readonly ILogger<ModuleLoadHostedService> _logger;
    private readonly object _watcherSync = new();
    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private readonly object _debounceSync = new();
    private string? _pendingReloadPath;
    private string? _configuredOwnerTenantId;
    private bool _disposed;

    /// <summary>新しいインスタンスを初期化する。</summary>
    /// <param name="dependencies">Module ホストと modules ルートのパスの組。</param>
    /// <param name="scopeFactory">スコープ付きのサービスを解決するためのファクトリ。</param>
    /// <param name="options">Module ホストの設定。</param>
    /// <param name="logger">ロガー。</param>
    public ModuleLoadHostedService(
        ModuleLoadHostedServiceDependencies dependencies,
        IServiceScopeFactory scopeFactory,
        IOptions<ModuleHostOptions> options,
        ILogger<ModuleLoadHostedService> logger)
    {
        _dependencies = dependencies;
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _configuredOwnerTenantId = NormalizeOptional(_options.Value.OwnerTenantId);
        await LoadAllTenantsAsync(cancellationToken).ConfigureAwait(false);
        StartWatcher();
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        StopWatcher();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopWatcher();
        _debounceTimer?.Dispose();
    }

    private async Task LoadAllTenantsAsync(CancellationToken cancellationToken)
    {
        // OwnerTenantId 固定時は DB 列挙不要（テスト / レガシー）。filesystem は default 配下のみ。
        // 所有者は運用者が明示した値で、default テナントの状態で変わらないので、リモートも読む。
        if (_configuredOwnerTenantId is not null)
        {
            await LoadTenantModulesAsync(
                    _configuredOwnerTenantId,
                    TenantRequestHeaders.DefaultTenantId,
                    discoverFilesystem: true,
                    discoverRemote: false,
                    cancellationToken)
                .ConfigureAwait(false);
            await LoadTenantModulesAsync(
                    _configuredOwnerTenantId,
                    TenantRequestHeaders.DefaultTenantId,
                    discoverFilesystem: false,
                    discoverRemote: true,
                    cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var platformDataAccess = scope.ServiceProvider.GetRequiredService<IPlatformDataAccess>();
        var tenants = await platformDataAccess.ListActiveTenantsAsync(cancellationToken).ConfigureAwait(false);
        if (tenants.Count == 0)
        {
            throw new InvalidOperationException(
                "No active tenants found. Ensure tenant bootstrap completed before module load.");
        }

        foreach (var tenant in tenants)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await LoadTenantModulesAsync(
                    tenant.TenantId.ToString("D"),
                    tenant.TenantKey,
                    discoverFilesystem: true,
                    discoverRemote: false,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var defaultTenant = tenants.FirstOrDefault(tenant =>
            string.Equals(tenant.TenantKey, TenantRequestHeaders.DefaultTenantId, StringComparison.Ordinal));
        if (defaultTenant is null)
        {
            ModuleLoadHostedServiceLog.RemoteSourcesSkippedWithoutDefaultTenant(_logger);
            return;
        }

        await LoadTenantModulesAsync(
                defaultTenant.TenantId.ToString("D"),
                defaultTenant.TenantKey,
                discoverFilesystem: false,
                discoverRemote: true,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private Task LoadTenantModulesAsync(
        string ownerTenantId,
        string filesystemTenantKey,
        bool discoverFilesystem,
        bool discoverRemote,
        CancellationToken cancellationToken) =>
        _dependencies.ModuleHost.LoadAsync(
            ownerTenantId,
            cancellationToken,
            filesystemTenantKey,
            discoverFilesystem,
            discoverRemote);

    private void StartWatcher()
    {
        var modulesRoot = _dependencies.PathProvider.ModulesRoot;
        Directory.CreateDirectory(modulesRoot);

        _watcher = new FileSystemWatcher(modulesRoot)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName,
            EnableRaisingEvents = true,
        };

        _watcher.Created += OnFilesystemCreated;
        _watcher.Changed += OnFilesystemChangedOrDeleted;
        _watcher.Deleted += OnFilesystemChangedOrDeleted;
        _watcher.Renamed += OnFilesystemRenamed;
    }

    /// <summary>監視を止める。停止処理と破棄が同時に呼んでも、片付けるのは 1 回だけ。</summary>
    private void StopWatcher()
    {
        lock (_watcherSync)
        {
            if (_watcher is null)
            {
                return;
            }

            _watcher.Created -= OnFilesystemCreated;
            _watcher.Changed -= OnFilesystemChangedOrDeleted;
            _watcher.Deleted -= OnFilesystemChangedOrDeleted;
            _watcher.Renamed -= OnFilesystemRenamed;
            _watcher.Dispose();
            _watcher = null;
        }
    }

    private void OnFilesystemCreated(object sender, FileSystemEventArgs e) =>
        ScheduleReload(e.FullPath);

    private void OnFilesystemChangedOrDeleted(object sender, FileSystemEventArgs e) =>
        ModuleLoadHostedServiceLog.ModuleChangeRequiresRestart(_logger, e.FullPath);

    private void OnFilesystemRenamed(object sender, RenamedEventArgs e) =>
        ModuleLoadHostedServiceLog.ModuleRenameRequiresRestart(_logger, e.OldFullPath, e.FullPath);

    private void ScheduleReload(string fullPath)
    {
        lock (_debounceSync)
        {
            _pendingReloadPath = fullPath;
            _debounceTimer ??= new Timer(
                static state => ((ModuleLoadHostedService)state!).TriggerDebouncedReload(),
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            _debounceTimer.Change(DebounceDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void TriggerDebouncedReload() =>
        _ = DebouncedReloadAsync();

    private async Task DebouncedReloadAsync()
    {
        string? path;
        lock (_debounceSync)
        {
            path = _pendingReloadPath;
            _pendingReloadPath = null;
        }

        if (path is null)
        {
            return;
        }

        try
        {
            await ReloadForPathAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException
            or ArgumentException
            or IOException
            or UnauthorizedAccessException
            or BadImageFormatException
            or FileNotFoundException
            or FileLoadException
            or DirectoryNotFoundException
            or ReflectionTypeLoadException
            or TypeLoadException
            or MissingMethodException
            or TargetInvocationException)
        {
            ModuleLoadHostedServiceLog.ModuleReloadFailed(_logger, ex);
        }
    }

    private async Task ReloadForPathAsync(string fullPath, CancellationToken cancellationToken)
    {
        var modulesRoot = _dependencies.PathProvider.ModulesRoot;
        var tenantKey = TryResolveTenantKeyFromPath(modulesRoot, fullPath);
        if (tenantKey is null)
        {
            ModuleLoadHostedServiceLog.UnscopedModulePathIgnored(_logger, fullPath);
            return;
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var platformDataAccess = scope.ServiceProvider.GetRequiredService<IPlatformDataAccess>();
        var tenant = await platformDataAccess
            .FindTenantByKeyAsync(tenantKey, cancellationToken)
            .ConfigureAwait(false);
        if (tenant is null)
        {
            ModuleLoadHostedServiceLog.UnknownTenantDirectory(_logger, tenantKey, fullPath);
            return;
        }

        var ownerTenantId = _configuredOwnerTenantId ?? tenant.TenantId.ToString("D");
        await _dependencies.ModuleHost
            .LoadAsync(
                ownerTenantId,
                cancellationToken,
                filesystemTenantKey: tenant.TenantKey,
                discoverFilesystem: true,
                discoverRemote: false)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 変更パスから tenant_key（先頭セグメント）を推定する。
    /// レイアウトは <c>{modulesRoot}/{tenantKey}/{module}/...</c> を前提とする。
    /// </summary>
    /// <remarks>
    /// テナントのディレクトリ自体の作成も対象にする。Linux では、テナントのディレクトリと中身を続けて作ると、
    /// 中身の作成が通知されないことがあり、ここで無視すると Module を読み込まないままになる。
    /// </remarks>
    /// <param name="modulesRoot">modules ルートの絶対パス。</param>
    /// <param name="fullPath">変更されたファイルの絶対パス。</param>
    /// <returns>tenant_key。modules ルートの外、modules ルート自体、modules ルート直下のファイルなら <see langword="null"/>。</returns>
    internal static string? TryResolveTenantKeyFromPath(string modulesRoot, string fullPath)
    {
        var relative = Path.GetRelativePath(modulesRoot, fullPath);
        if (string.IsNullOrWhiteSpace(relative)
            || relative == "."
            || relative.StartsWith("..", StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
        {
            return null;
        }

        var segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 2 || Directory.Exists(fullPath) ? segments[0] : null;
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary><see cref="ModuleLoadHostedService"/> の依存を束ねる。</summary>
internal sealed class ModuleLoadHostedServiceDependencies
{
    /// <summary>新しいインスタンスを初期化する。</summary>
    /// <param name="moduleHost">Module を load するホスト。</param>
    /// <param name="pathProvider">modules ルートのパスを返すプロバイダー。</param>
    public ModuleLoadHostedServiceDependencies(ModuleHost moduleHost, IResolvedModulePathProvider pathProvider)
    {
        ModuleHost = moduleHost;
        PathProvider = pathProvider;
    }

    /// <summary>Module load ホスト。</summary>
    public ModuleHost ModuleHost { get; }

    /// <summary>modules ルート。</summary>
    public IResolvedModulePathProvider PathProvider { get; }
}

/// <summary><see cref="ModuleLoadHostedService"/> 用のログ（<see cref="LoggerMessageAttribute"/>）。</summary>
internal static partial class ModuleLoadHostedServiceLog
{
    [LoggerMessage(EventId = 64001, Level = LogLevel.Warning, Message = "Module change detected at {Path}. Restart required for updates or removals.")]
    public static partial void ModuleChangeRequiresRestart(ILogger logger, string path);

    [LoggerMessage(EventId = 64002, Level = LogLevel.Warning, Message = "Module rename detected from {OldPath} to {NewPath}. Restart required.")]
    public static partial void ModuleRenameRequiresRestart(ILogger logger, string oldPath, string newPath);

    [LoggerMessage(EventId = 64003, Level = LogLevel.Error, Message = "Failed to load newly discovered modules")]
    public static partial void ModuleReloadFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 64004,
        Level = LogLevel.Warning,
        Message = "Skipping module reload for unknown tenant directory '{TenantKey}' at {Path}")]
    public static partial void UnknownTenantDirectory(ILogger logger, string tenantKey, string path);

    [LoggerMessage(
        EventId = 64005,
        Level = LogLevel.Warning,
        Message = "Ignoring module path outside tenant layout at {Path}; expected {{modulesRoot}}/{{tenantKey}}/{{module}}/")]
    public static partial void UnscopedModulePathIgnored(ILogger logger, string path);

    [LoggerMessage(
        EventId = 64006,
        Level = LogLevel.Warning,
        Message = "Skipping remote module sources at startup because the default tenant is not active. Restart this process after it becomes active; the Service API can instead reload modules as the default tenant.")]
    public static partial void RemoteSourcesSkippedWithoutDefaultTenant(ILogger logger);
}
