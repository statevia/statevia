using Microsoft.Extensions.Options;
using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Infrastructure.Modules.Catalog;
using Statevia.Infrastructure.Modules.Manifests;

namespace Statevia.Infrastructure.Modules;

/// <summary>discover 結果の Action Module を load し Catalog へ登録する Service API 固定ホスト。</summary>
/// <remarks>
/// <para>
/// 登録の順は、署名の検査 → <c>module.yaml</c> の読み取り → 起動口の型の検証 → Catalog への登録。
/// 登録のときに Module のコードは動かさず、ホストの DI も渡さない。
/// </para>
/// <para>
/// Descriptor（TrustLevel・導入元・所有テナント・Visibility）は、署名の検証結果からホストが作る。Module からは指定できない。
/// </para>
/// <para>
/// <c>module.yaml</c> が無い、または Module の違反があれば <see cref="ModuleLoadStatus.Skipped"/> にする。
/// 1 つの Action の違反はその Action だけを登録せず、ほかの Action は登録する。
/// 登録した Module の中身を変えても、再起動まで反映しない（load した assembly を回収できないため）。
/// </para>
/// <para>
/// リモートの Source を読む load は、取得から登録までを 1 つずつ行う。並行に走らせると、後の load が、
/// 先に登録した Module のキャッシュを消して展開し直すため。効くのは 1 つのプロセスの中だけなので、
/// キャッシュルートは複数のプロセスで共有しない。
/// </para>
/// </remarks>
internal sealed class ModuleHost
{
    /// <summary><c>module.yaml</c> から版を読めないときに記録するバージョン表記。</summary>
    private const string UnknownVersion = "unknown";

    private readonly IModuleSource _moduleSource;
    private readonly IActionCatalog _catalog;
    private readonly ModuleLoadCatalog _loadCatalog;
    private readonly IModuleSignatureVerifier _signatureVerifier;
    private readonly ILogger<ModuleHost> _logger;
    private readonly object _sync = new();

    /// <summary>リモートの Source の取得から登録までを、同時に 1 つに限る。</summary>
    private readonly SemaphoreSlim _remoteLoadGate = new(1, 1);

    /// <summary>新しいインスタンスを初期化する。</summary>
    /// <param name="moduleSource">Module を discover する Source（filesystem とリモートの集約）。</param>
    /// <param name="catalog">load した Module の Action を登録するカタログ。</param>
    /// <param name="loadCatalog">Module ごとの load 結果を記録するカタログ。</param>
    /// <param name="signatureVerifier">Module の署名を検証し信頼レベルを決める検証器。</param>
    /// <param name="options">Module ホストの設定。現在の実装では値を読まない。</param>
    /// <param name="logger">ロガー。</param>
    public ModuleHost(
        IModuleSource moduleSource,
        IActionCatalog catalog,
        ModuleLoadCatalog loadCatalog,
        IModuleSignatureVerifier signatureVerifier,
        IOptions<ModuleHostOptions> options,
        ILogger<ModuleHost> logger)
    {
        _ = options;
        _moduleSource = moduleSource;
        _catalog = catalog;
        _loadCatalog = loadCatalog;
        _signatureVerifier = signatureVerifier;
        _logger = logger;
    }

    /// <summary>Module Source から discover し未 load の module を登録する。</summary>
    /// <remarks>
    /// <paramref name="discoverRemote"/> が <see langword="true"/> の load は、先に走っているリモートの load が終わるまで待つ。
    /// 待っている間もキャンセルできる。filesystem だけの load は待たない。
    /// </remarks>
    /// <param name="ownerTenantId">Module Action の所有者テナント ID（UUID 文字列）。</param>
    /// <param name="cancellationToken">キャンセル。</param>
    /// <param name="filesystemTenantKey">
    /// filesystem discover 対象の <c>tenant_key</c>。
    /// <paramref name="discoverFilesystem"/> が <see langword="true"/> のときは必須。
    /// </param>
    /// <param name="discoverFilesystem">filesystem Source を discover するか。</param>
    /// <param name="discoverRemote">リモート Source を discover するか。</param>
    /// <returns>discover と登録が終わると完了するタスク。</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="discoverFilesystem"/> が true なのに <paramref name="filesystemTenantKey"/> が空のとき。
    /// </exception>
    /// <exception cref="OperationCanceledException">待機中、discover 中、または登録の合間にキャンセルされたとき。</exception>
    public async Task LoadAsync(
        string ownerTenantId,
        CancellationToken cancellationToken,
        string? filesystemTenantKey = null,
        bool discoverFilesystem = true,
        bool discoverRemote = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerTenantId);
        if (discoverFilesystem)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(filesystemTenantKey);
        }

        if (!discoverRemote)
        {
            await DiscoverAndRegisterAsync(
                ownerTenantId, filesystemTenantKey, discoverFilesystem, discoverRemote, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _remoteLoadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await DiscoverAndRegisterAsync(
                ownerTenantId, filesystemTenantKey, discoverFilesystem, discoverRemote, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _remoteLoadGate.Release();
        }
    }

    /// <summary>指定した範囲の Source を discover し、見つかった Module を順に登録する。</summary>
    private async Task DiscoverAndRegisterAsync(
        string ownerTenantId,
        string? filesystemTenantKey,
        bool discoverFilesystem,
        bool discoverRemote,
        CancellationToken cancellationToken)
    {
        var previousTenantKey = ModuleDiscoveryContext.TenantKey;
        var previousFilesystem = ModuleDiscoveryContext.DiscoverFilesystem;
        var previousRemote = ModuleDiscoveryContext.DiscoverRemote;
        ModuleDiscoveryContext.TenantKey = filesystemTenantKey;
        ModuleDiscoveryContext.DiscoverFilesystem = discoverFilesystem;
        ModuleDiscoveryContext.DiscoverRemote = discoverRemote;

        IReadOnlyList<DiscoveredModule> discovered;
        try
        {
            discovered = await _moduleSource.DiscoverAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ModuleHostLog.ModuleDiscoveryFailed(_logger, ex);
            return;
        }
        finally
        {
            ModuleDiscoveryContext.TenantKey = previousTenantKey;
            ModuleDiscoveryContext.DiscoverFilesystem = previousFilesystem;
            ModuleDiscoveryContext.DiscoverRemote = previousRemote;
        }

        foreach (var module in discovered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LoadDiscoveredModule(module, ownerTenantId);
        }
    }

    /// <summary>単一 module を load する（watcher 用）。</summary>
    /// <param name="discoveredModule">発見済み module。</param>
    /// <param name="ownerTenantId">所有者テナント ID。</param>
    public void LoadDiscoveredModule(DiscoveredModule discoveredModule, string ownerTenantId)
    {
        ArgumentNullException.ThrowIfNull(discoveredModule);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerTenantId);

        lock (_sync)
        {
            if (_loadCatalog.IsLoaded(discoveredModule.ModuleDirectory))
            {
                return;
            }

            LoadDiscoveredModuleCore(discoveredModule, ownerTenantId);
        }
    }

    private void LoadDiscoveredModuleCore(DiscoveredModule discoveredModule, string ownerTenantId)
    {
        var record = new ModuleLoadRecord
        {
            ModuleId = discoveredModule.ModuleDirectoryName,
            Name = discoveredModule.ModuleDirectoryName,
            Version = UnknownVersion,
            Status = ModuleLoadStatus.Failed,
            Sha256 = string.Empty,
            SourceLabel = discoveredModule.SourceLabel,
            LoadedAtUtc = DateTimeOffset.UtcNow,
            ModuleDirectory = discoveredModule.ModuleDirectory,
            OwnerTenantId = ownerTenantId,
        };

        try
        {
            var files = ModuleFileList.FromDirectory(discoveredModule.ModuleDirectory);
            record = record with { Sha256 = files.ComputeSha256() };
            _loadCatalog.Upsert(LoadModule(discoveredModule, files, record));
        }
        catch (Exception ex) when (ex is InvalidOperationException
            or ArgumentException
            or IOException
            or UnauthorizedAccessException
            or BadImageFormatException
            or TypeLoadException)
        {
            ModuleHostLog.ModuleLoadFailed(_logger, ex, discoveredModule.ModuleDirectory);
            _loadCatalog.Upsert(record with { Message = $"Failed to load module ({ex.GetType().Name})" });
        }
    }

    /// <summary>1 つの Module を検査して登録し、ロード記録を返す。</summary>
    /// <param name="discoveredModule">発見済み Module。</param>
    /// <param name="files">Module ディレクトリの中身から作ったファイル一覧。</param>
    /// <param name="record">結果を書き足すロード記録。</param>
    /// <returns>状態と理由の入ったロード記録。</returns>
    private ModuleLoadRecord LoadModule(DiscoveredModule discoveredModule, ModuleFileList files, ModuleLoadRecord record)
    {
        var signatureResult = _signatureVerifier.Verify(discoveredModule.ModuleDirectory, files);
        ModuleHostLog.ModuleSignatureResolved(
            _logger,
            discoveredModule.ModuleDirectory,
            signatureResult.TrustLevel,
            signatureResult.ReasonCategory);
        if (signatureResult.RejectRegistration)
        {
            ModuleHostLog.ModuleSkippedUnsigned(_logger, discoveredModule.ModuleDirectory);
            return record with { Status = ModuleLoadStatus.Skipped, Message = "Signature required but missing" };
        }

        var manifestResult = ModuleManifestReader.Read(discoveredModule.ModuleDirectory);
        if (!manifestResult.IsValid)
        {
            foreach (var violation in manifestResult.Violations)
            {
                ModuleHostLog.ManifestRejected(
                    _logger,
                    discoveredModule.ModuleDirectory,
                    violation.Reason,
                    violation.Location,
                    violation.Detail);
            }

            var reasons = manifestResult.Violations.Select(violation => violation.Reason).Distinct();
            return record with
            {
                Status = ModuleLoadStatus.Skipped,
                Message = $"module.yaml was rejected ({string.Join(", ", reasons)})",
            };
        }

        LogRejectedActions(manifestResult.Manifest.ModuleId, manifestResult.RejectedActions);
        return RegisterActions(
            discoveredModule,
            manifestResult.Manifest,
            manifestResult.RejectedActions.Count,
            signatureResult,
            record);
    }

    /// <summary>Manifest の Action を Catalog へ登録し、結果をロード記録に書く。</summary>
    private ModuleLoadRecord RegisterActions(
        DiscoveredModule discoveredModule,
        ModuleManifest manifest,
        int rejectedActionCount,
        ModuleSignatureVerificationResult signatureResult,
        ModuleLoadRecord record)
    {
        var moduleDescriptor = BuildModuleDescriptor(manifest, signatureResult);
        var entrypointResolver = new ActionEntrypointResolver(discoveredModule.ModuleDirectory);
        var results = manifest.Actions
            .Select(action => RegisterAction(moduleDescriptor, action, entrypointResolver, record.OwnerTenantId))
            .ToList();

        var registeredActionIds = manifest.Actions
            .Zip(results)
            .Where(pair => pair.Second.Outcome == ActionRegisterOutcome.Registered)
            .Select(pair => pair.First.ActionId)
            .Order(StringComparer.Ordinal)
            .ToList();
        var duplicateCount = results.Count(result => result.Outcome == ActionRegisterOutcome.Duplicate);
        var skippedCount = rejectedActionCount + results.Count(result => result.Outcome == ActionRegisterOutcome.Skipped);
        var loadException = results.Select(result => result.LoadException).FirstOrDefault(exception => exception is not null);

        var (status, message) = registeredActionIds.Count switch
        {
            > 0 when skippedCount + duplicateCount > 0 =>
                (ModuleLoadStatus.Loaded, $"Registered {registeredActionIds.Count} action(s), {skippedCount} skipped, {duplicateCount} duplicate"),
            > 0 => (ModuleLoadStatus.Loaded, $"Registered {registeredActionIds.Count} action(s)"),
            _ when loadException is not null =>
                (ModuleLoadStatus.Failed, $"Failed to load module assembly ({loadException.GetType().Name})"),
            _ when duplicateCount > 0 && skippedCount == 0 => (ModuleLoadStatus.Duplicate, "All actions were duplicates"),
            _ => (ModuleLoadStatus.Skipped, "No actions were registered from module"),
        };

        if (status == ModuleLoadStatus.Loaded)
        {
            ModuleHostLog.ModuleLoaded(
                _logger, manifest.ModuleId, manifest.Version, discoveredModule.ModuleDirectory, record.Sha256);
        }
        else
        {
            ModuleHostLog.ModuleLoadedWithStatus(_logger, manifest.ModuleId, status, message);
        }

        return record with
        {
            ModuleId = manifest.ModuleId,
            Name = manifest.Name,
            Version = manifest.Version,
            Status = status,
            Message = message,
            ModuleDescriptor = registeredActionIds.Count > 0
                ? moduleDescriptor with { ActionIds = registeredActionIds }
                : null,
        };
    }

    private enum ActionRegisterOutcome
    {
        Registered,
        Duplicate,
        Skipped,
    }

    /// <summary>1 つの Action の登録の結果。</summary>
    /// <param name="Outcome">結果。</param>
    /// <param name="LoadException">assembly か型を load できなかったときの例外。</param>
    private readonly record struct ActionRegisterResult(ActionRegisterOutcome Outcome, Exception? LoadException = null);

    private ActionRegisterResult RegisterAction(
        ModuleDescriptor moduleDescriptor,
        ModuleManifestAction action,
        ActionEntrypointResolver entrypointResolver,
        string ownerTenantId)
    {
        var descriptor = CreateActionDescriptor(action.ActionId, moduleDescriptor, ownerTenantId);
        try
        {
            ActionDescriptorInvariants.Validate(descriptor);
        }
        catch (ArgumentException ex)
        {
            ModuleHostLog.InvalidDescriptorSkipped(_logger, ex, action.ActionId, moduleDescriptor.ModuleId);
            return new ActionRegisterResult(ActionRegisterOutcome.Skipped);
        }

        var versionedKey = VersionedActionKey.FromDescriptor(descriptor);
        if (_catalog.TryGetRegistration(
                versionedKey.ModuleId,
                versionedKey.Version,
                versionedKey.ActionName,
                out _))
        {
            ModuleHostLog.DuplicateActionSkipped(_logger, action.ActionId, moduleDescriptor.ModuleId);
            return new ActionRegisterResult(ActionRegisterOutcome.Duplicate);
        }

        var resolution = entrypointResolver.Resolve(action.Execution.Entrypoint);
        if (!resolution.IsResolved)
        {
            ModuleHostLog.EntrypointRejected(
                _logger, resolution.Exception, action.ActionId, moduleDescriptor.ModuleId, resolution.Rejection.Value);
            return new ActionRegisterResult(ActionRegisterOutcome.Skipped, resolution.Exception);
        }

        _catalog.Register(
            descriptor,
            new ActionCatalogEntry(
                InProcessFactory: resolution.ExecutorFactory,
                ExecutionContract: action.Execution),
            action.Publication);
        return new ActionRegisterResult(ActionRegisterOutcome.Registered);
    }

    private void LogRejectedActions(string moduleId, IReadOnlyList<RejectedManifestAction> rejectedActions)
    {
        var violations = rejectedActions.SelectMany(
            action => action.Violations,
            (action, violation) => (action.ActionId, Violation: violation));
        foreach (var (actionId, violation) in violations)
        {
            ModuleHostLog.ManifestActionRejected(
                _logger, actionId, moduleId, violation.Reason, violation.Location, violation.Detail);
        }
    }

    private static ModuleDescriptor BuildModuleDescriptor(
        ModuleManifest manifest,
        ModuleSignatureVerificationResult signatureResult) =>
        new(
            manifest.ModuleId,
            manifest.Version,
            new ActionPublisher(manifest.ModuleId, manifest.Name),
            signatureResult.TrustLevel,
            ActionSourceKind.Filesystem,
            signatureResult.Signature,
            ActionIds: []);

    private static ActionDescriptor CreateActionDescriptor(
        string actionId,
        ModuleDescriptor moduleDescriptor,
        string ownerTenantId) =>
        new()
        {
            ActionId = actionId,
            ModuleId = moduleDescriptor.ModuleId,
            Version = moduleDescriptor.Version,
            TrustLevel = moduleDescriptor.TrustLevel,
            Source = moduleDescriptor.Source,
            OwnerTenantId = ownerTenantId,
            Visibility = ActionVisibility.Tenant,
            Publisher = moduleDescriptor.Publisher,
            Signature = moduleDescriptor.Signature,
            ExecutionHints = new ActionExecutionHints
            {
                PreferredMode = ActionExecutionMode.InProcess,
            },
        };
}

/// <summary><see cref="ModuleHost"/> 用のログ（<see cref="LoggerMessageAttribute"/>）。</summary>
internal static partial class ModuleHostLog
{
    [LoggerMessage(EventId = 60001, Level = LogLevel.Error, Message = "Module discovery failed")]
    public static partial void ModuleDiscoveryFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 60002, Level = LogLevel.Warning, Message = "Module {ModuleId} loaded with status {Status}: {Message}")]
    public static partial void ModuleLoadedWithStatus(ILogger logger, string moduleId, ModuleLoadStatus status, string message);

    [LoggerMessage(EventId = 60003, Level = LogLevel.Information, Message = "Loaded module {ModuleId} v{Version} from {ModuleDirectory} (SHA256={Sha256})")]
    public static partial void ModuleLoaded(ILogger logger, string moduleId, string version, string moduleDirectory, string sha256);

    [LoggerMessage(EventId = 60004, Level = LogLevel.Error, Message = "Failed to load module from {ModuleDirectory}")]
    public static partial void ModuleLoadFailed(ILogger logger, Exception exception, string moduleDirectory);

    [LoggerMessage(EventId = 60007, Level = LogLevel.Warning, Message = "Skipping duplicate action '{ActionId}' from module {ModuleId}")]
    public static partial void DuplicateActionSkipped(ILogger logger, string actionId, string moduleId);

    [LoggerMessage(EventId = 60009, Level = LogLevel.Warning, Message = "Skipping action '{ActionId}' from module {ModuleId}: invalid descriptor")]
    public static partial void InvalidDescriptorSkipped(ILogger logger, Exception exception, string actionId, string moduleId);

    [LoggerMessage(EventId = 60012, Level = LogLevel.Warning, Message = "Skipping unsigned module '{ModuleDirectory}': signature required")]
    public static partial void ModuleSkippedUnsigned(ILogger logger, string moduleDirectory);

    [LoggerMessage(EventId = 60013, Level = LogLevel.Information, Message = "Module '{ModuleDirectory}' signature resolved: TrustLevel={TrustLevel} ({ReasonCategory})")]
    public static partial void ModuleSignatureResolved(ILogger logger, string moduleDirectory, ActionTrustLevel trustLevel, string reasonCategory);

    [LoggerMessage(EventId = 60014, Level = LogLevel.Warning, Message = "Skipping module '{ModuleDirectory}': module.yaml violation {Reason} at '{Location}': {Detail}")]
    public static partial void ManifestRejected(
        ILogger logger, string moduleDirectory, ModuleManifestViolationReason reason, string location, string detail);

    [LoggerMessage(EventId = 60015, Level = LogLevel.Warning, Message = "Skipping action '{ActionId}' from module {ModuleId}: module.yaml violation {Reason} at '{Location}': {Detail}")]
    public static partial void ManifestActionRejected(
        ILogger logger, string? actionId, string moduleId, ModuleManifestViolationReason reason, string location, string detail);

    [LoggerMessage(EventId = 60016, Level = LogLevel.Warning, Message = "Skipping action '{ActionId}' from module {ModuleId}: entrypoint rejected ({Reason})")]
    public static partial void EntrypointRejected(
        ILogger logger, Exception? exception, string actionId, string moduleId, ActionEntrypointRejection reason);
}
