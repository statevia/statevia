using Microsoft.Extensions.Options;
using Statevia.Infrastructure.Modules;
using Statevia.Infrastructure.Modules.Manifests;

namespace Statevia.Service.ActionHost.Modules;

/// <summary>filesystem 上の Action Module を ALC load し実行レジストリへ登録する。</summary>
/// <remarks>
/// <para>
/// Service API の ModuleHost と同じ <c>module.yaml</c> の読み取りと起動口の検証を使う。
/// 登録のときに Module のコードは動かさない。<c>module.yaml</c> が無いか Module の違反があれば Module 全体を、
/// Action の違反ならその Action だけを、理由をログに残して登録しない。
/// </para>
/// <para>署名は検査しない。Service API が登録のときに検査し、Policy が隔離の強さを決めている。</para>
/// </remarks>
internal sealed class ActionHostModuleLoader
{
    private readonly ActionHostActionRegistry _registry;
    private readonly FilesystemModuleDiscoverer _discoverer;
    private readonly IServiceProvider _serviceProvider;
    private readonly IHostEnvironment _hostEnvironment;
    private readonly IOptions<ActionHostOptions> _options;
    private readonly ILogger<ActionHostModuleLoader> _logger;

    /// <summary>新しいインスタンスを初期化する。</summary>
    /// <param name="registry">load した Action を登録する実行レジストリ。</param>
    /// <param name="discoverer">modules ルート配下の Module ディレクトリを探す。</param>
    /// <param name="serviceProvider">実行器のファクトリの引数に渡すホストの DI ルート。Module のコードには渡らない。</param>
    /// <param name="hostEnvironment">modules ルートの相対パスを解決する基準（ContentRoot）。</param>
    /// <param name="options">Action Host の設定（modules ルートなど）。</param>
    /// <param name="logger">ロガー。</param>
    public ActionHostModuleLoader(
        ActionHostActionRegistry registry,
        FilesystemModuleDiscoverer discoverer,
        IServiceProvider serviceProvider,
        IHostEnvironment hostEnvironment,
        IOptions<ActionHostOptions> options,
        ILogger<ActionHostModuleLoader> logger)
    {
        _registry = registry;
        _discoverer = discoverer;
        _serviceProvider = serviceProvider;
        _hostEnvironment = hostEnvironment;
        _options = options;
        _logger = logger;
    }

    /// <summary>modules ルートを scan し未登録 Action を load する。</summary>
    /// <param name="cancellationToken">キャンセル。</param>
    public void LoadAll(CancellationToken cancellationToken)
    {
        var modulesRoot = ResolveModulesRoot();
        var discovered = _discoverer.Discover(modulesRoot, cancellationToken);

        foreach (var module in discovered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                LoadModule(module);
            }
            catch (Exception ex) when (ex is InvalidOperationException
                or ArgumentException
                or IOException
                or UnauthorizedAccessException
                or BadImageFormatException
                or TypeLoadException)
            {
                // 1 つの Module の失敗で、ほかの Module と Action Host の起動を止めない。
                ActionHostModuleLoaderLog.ModuleLoadFailed(_logger, ex, module.ModuleDirectory);
            }
        }
    }

    private string ResolveModulesRoot()
    {
        var configuredPath = _options.Value.ModulesPath;
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var trimmed = configuredPath.Trim();
            return Path.IsPathRooted(trimmed)
                ? Path.GetFullPath(trimmed)
                : Path.GetFullPath(Path.Combine(_hostEnvironment.ContentRootPath, trimmed));
        }

        return ModulePathResolver.Resolve(
            _hostEnvironment.ContentRootPath,
            Environment.GetEnvironmentVariable(ModulePathResolver.EnvironmentVariable),
            configurationPath: null);
    }

    private void LoadModule(DiscoveredModule discoveredModule)
    {
        var result = ModuleManifestReader.Read(discoveredModule.ModuleDirectory);
        if (!result.IsValid)
        {
            foreach (var violation in result.Violations)
            {
                ActionHostModuleLoaderLog.ManifestRejected(
                    _logger,
                    discoveredModule.ModuleDirectory,
                    violation.Reason,
                    violation.Location,
                    violation.Detail);
            }

            return;
        }

        var manifest = result.Manifest;
        LogRejectedActions(manifest.ModuleId, result.RejectedActions);

        var resolver = new ActionEntrypointResolver(discoveredModule.ModuleDirectory);
        var registeredCount = manifest.Actions.Count(action => TryRegisterAction(manifest.ModuleId, action, resolver));
        ActionHostModuleLoaderLog.ModuleLoaded(
            _logger,
            manifest.ModuleId,
            manifest.Version,
            discoveredModule.ModuleDirectory,
            registeredCount);
    }

    private bool TryRegisterAction(string moduleId, ModuleManifestAction action, ActionEntrypointResolver resolver)
    {
        var resolution = resolver.Resolve(action.Execution.Entrypoint);
        if (!resolution.IsResolved)
        {
            ActionHostModuleLoaderLog.EntrypointRejected(
                _logger, resolution.Exception, action.ActionId, moduleId, resolution.Rejection.Value);
            return false;
        }

        var executorFactory = resolution.ExecutorFactory;
        var registered = _registry.TryRegister(
            new LoadedActionRegistration(action.ActionId, () => executorFactory(_serviceProvider), moduleId));
        if (!registered)
        {
            ActionHostModuleLoaderLog.DuplicateActionSkipped(_logger, action.ActionId, moduleId);
        }

        return registered;
    }

    private void LogRejectedActions(string moduleId, IReadOnlyList<RejectedManifestAction> rejectedActions)
    {
        var violations = rejectedActions.SelectMany(
            action => action.Violations,
            (action, violation) => (action.ActionId, Violation: violation));
        foreach (var (actionId, violation) in violations)
        {
            ActionHostModuleLoaderLog.ManifestActionRejected(
                _logger, actionId, moduleId, violation.Reason, violation.Location, violation.Detail);
        }
    }
}

/// <summary><see cref="ActionHostModuleLoader"/> 用のログ（<see cref="LoggerMessageAttribute"/>）。</summary>
internal static partial class ActionHostModuleLoaderLog
{
    [LoggerMessage(EventId = 62001, Level = LogLevel.Warning, Message = "Skipping module '{ModuleDirectory}': module.yaml violation {Reason} at '{Location}': {Detail}")]
    public static partial void ManifestRejected(
        ILogger logger, string moduleDirectory, ModuleManifestViolationReason reason, string location, string detail);

    [LoggerMessage(EventId = 62002, Level = LogLevel.Warning, Message = "Skipping action '{ActionId}' from module {ModuleId}: module.yaml violation {Reason} at '{Location}': {Detail}")]
    public static partial void ManifestActionRejected(
        ILogger logger, string? actionId, string moduleId, ModuleManifestViolationReason reason, string location, string detail);

    [LoggerMessage(EventId = 62003, Level = LogLevel.Warning, Message = "Skipping duplicate action '{ActionId}' from module {ModuleId}")]
    public static partial void DuplicateActionSkipped(ILogger logger, string actionId, string moduleId);

    [LoggerMessage(EventId = 62004, Level = LogLevel.Information, Message = "Loaded module {ModuleId} v{Version} from {ModuleDirectory} ({RegisteredCount} action(s))")]
    public static partial void ModuleLoaded(
        ILogger logger,
        string moduleId,
        string version,
        string moduleDirectory,
        int registeredCount);

    [LoggerMessage(EventId = 62005, Level = LogLevel.Error, Message = "Failed to load module from {ModuleDirectory}")]
    public static partial void ModuleLoadFailed(ILogger logger, Exception exception, string moduleDirectory);

    [LoggerMessage(EventId = 62006, Level = LogLevel.Warning, Message = "Skipping action '{ActionId}' from module {ModuleId}: entrypoint rejected ({Reason})")]
    public static partial void EntrypointRejected(
        ILogger logger, Exception? exception, string actionId, string moduleId, ActionEntrypointRejection reason);
}
