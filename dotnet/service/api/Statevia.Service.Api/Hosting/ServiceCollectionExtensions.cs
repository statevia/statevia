using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Statevia.Infrastructure.Security.Configuration;
using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Actions.Abstractions.Execution;
using Statevia.Core.Actions.Abstractions.Visibility;
using Statevia.Core.Application.DependencyInjection;
using Statevia.Core.Engine.Abstractions;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.DependencyInjection;
using Statevia.Core.Engine.Infrastructure;
using Statevia.Infrastructure.Common;
using Statevia.Infrastructure.Common.DependencyInjection;
using Statevia.Infrastructure.Modules.DependencyInjection;
using Statevia.Infrastructure.Notification.DependencyInjection;
using Statevia.Infrastructure.Persistence.DependencyInjection;
using Statevia.Infrastructure.Security.DependencyInjection;
using Statevia.Runtime.Configuration;
using Statevia.Runtime.DependencyInjection;
using Statevia.Runtime.Observability;
using Statevia.Runtime.Services;
using Statevia.Service.Api.Abstractions.Services;
using Statevia.Service.Api.Application.Actions.Catalog;
using Statevia.Service.Api.Application.Actions.Execution;
using Statevia.Service.Api.Application.Actions.Infrastructure;
using Statevia.Service.Api.Application.Actions.Modules;
using Statevia.Service.Api.Application.Actions.Visibility;
using Statevia.Service.Api.Application.Definition;
using Statevia.Service.Api.Configuration;
using Statevia.Service.Api.Contracts;
using Statevia.Service.Api.Persistence;
using Statevia.Service.Api.Services;
using System.Text.Json;
namespace Statevia.Service.Api.Hosting;

/// <summary>
/// Service API / Worker の DI 登録。
/// </summary>
/// <remarks>Worker / Scheduler ホストから <see cref="AddStateviaWorkerHost"/> / <see cref="AddStateviaSchedulerProcess"/> を参照するため public。</remarks>
#pragma warning disable CA1515 // Worker ホストが参照するため public を維持する
public static class ServiceCollectionExtensions
#pragma warning restore CA1515
{
    /// <summary>
    /// Service API 向けに実行ランタイムと HTTP アダプタを登録する。
    /// </summary>
    /// <param name="services">サービスコレクション。</param>
    /// <param name="configuration">アプリケーション設定。</param>
    /// <returns>登録後の <paramref name="services"/>。</returns>
    public static IServiceCollection AddStateviaServiceApi(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddStateviaExecutionRuntime(configuration);
        services.AddHostedService<SystemScheduleEnsureHostedService>();
        services.AddStateviaApiHost(configuration);
        services.AddOptions<SecretProtectionOptions>()
            .Bind(configuration.GetSection(SecretProtectionOptions.SectionName))
            .Validate<IHostEnvironment>(
                (options, environment) => AcceptsSecretsKeyAtStartup(options, environment, configuration),
                SecretProtectionOptions.RestrictedEnvironmentKeyMessage)
            .ValidateOnStart();
        return services;
    }

    /// <summary>
    /// Service API の起動時に、保護 API と同じ鍵解決でマスター鍵を受理できるか判定する。
    /// </summary>
    /// <param name="options">bind された <c>Statevia:Secrets:EncryptionKey</c>。</param>
    /// <param name="environment">ホスト環境。Development の未設定は開発用鍵で成功する。</param>
    /// <param name="configuration"><c>STATEVIA_SECRETS_KEY</c> が非空白ならオプションより優先する。</param>
    /// <returns>受理できるとき true。失敗メッセージに鍵値は出さない。</returns>
    private static bool AcceptsSecretsKeyAtStartup(
        SecretProtectionOptions options,
        IHostEnvironment environment,
        IConfiguration configuration)
    {
        var configuredKey = SecretProtectionOptions.SelectConfiguredKey(
            configuration[SecretProtectionOptions.EnvironmentVariableName],
            options.EncryptionKey);
        if (!SecretProtectionOptions.TryGetAcceptedKey(configuredKey, environment, out var key))
            return false;

        CryptographicOperations.ZeroMemory(key);
        return true;
    }
    /// <summary>
    /// Worker 専用ホスト向けに実行ランタイムのみを登録する（HTTP アダプタなし）。
    /// </summary>
    /// <remarks>
    /// プロセス内 Scheduler / OwnershipRecovery は Off、Worker HostedService は On に固定する。
    /// JWT 発行と SigningKey の起動検証は登録しない（HTTP API 専用）。
    /// </remarks>
    /// <param name="services">サービスコレクション。</param>
    /// <param name="configuration">アプリケーション設定。</param>
    /// <returns>登録後の <paramref name="services"/>。</returns>
    public static IServiceCollection AddStateviaWorkerHost(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        // 専用 Worker では API 内スキャナを二重起動しない（後勝ちの in-memory で上書き）。
        const string disabled = "false";
        var workerConfiguration = new ConfigurationBuilder()
            .AddConfiguration(configuration)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{RuntimeOptions.SectionName}:EnableInProcessWorker"] = "true",
                [$"{RuntimeOptions.SectionName}:EnableInProcessDelayWaitScheduler"] = disabled,
                [$"{RuntimeOptions.SectionName}:EnableInProcessOwnershipRecovery"] = disabled,
                [$"{RuntimeOptions.SectionName}:EnableInProcessScheduleDispatcher"] = disabled,
                [$"{RuntimeOptions.SectionName}:EnableInProcessCommandDedupPurge"] = disabled
            })
            .Build();
        return services.AddStateviaExecutionRuntime(workerConfiguration)
            .AddOptions<SecretProtectionOptions>()
            .Bind(configuration.GetSection(SecretProtectionOptions.SectionName))
            .Validate<IHostEnvironment>(
                (options, environment) => AcceptsSecretsKeyAtStartup(options, environment, configuration),
                SecretProtectionOptions.RestrictedEnvironmentKeyMessage)
            .ValidateOnStart()
            .Services;
    }

    /// <summary>
    /// Scheduler 専用ホスト向けに DelayWait / OwnershipRecovery / スケジュール Dispatcher / 期限切れの冪等キーの記録の削除と Start 受理を登録する。
    /// </summary>
    /// <remarks>
    /// <para>製品の <c>ExecutionEngine</c>、Action Host、Module ロード、通知、投影キューは登録しない。</para>
    /// <para>
    /// Start 受理の定義復元は構築時に <see cref="IExecutionEngine"/> と <see cref="IActionExecutor"/> を要求する。
    /// 呼び出されると失敗する拒否実装だけを置き、enqueue 経路はこれらを呼ばない。
    /// </para>
    /// </remarks>
    /// <param name="services">サービスコレクション。</param>
    /// <param name="configuration">接続文字列と Runtime Options。</param>
    /// <returns>チェーン用の <paramref name="services"/>。</returns>
    public static IServiceCollection AddStateviaSchedulerProcess(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddStateviaSchedulerHost(configuration);
        services.AddHostedService<SystemScheduleEnsureHostedService>();
        services.AddSingleton<INodesSchemaProvider, NodesSchemaProvider>();
        services.AddSingleton<IExecutionEngine, SchedulerHostRejectedExecutionEngine>();
        services.AddSingleton<IActionExecutor, SchedulerHostRejectedActionExecutor>();
        services.AddStateviaCoreApplication();
        services.AddScoped<IExecutionMutationPersistence, ExecutionMutationPersistence>();
        services.AddScoped<DisplayIdServiceImpl>();
        services.AddScoped<IDisplayIdService>(sp => sp.GetRequiredService<DisplayIdServiceImpl>());
        services.AddScoped<IDisplayIdWriteService>(sp => sp.GetRequiredService<DisplayIdServiceImpl>());
        services.AddSingleton<InMemoryActionCatalog>(sp =>
        {
            var catalog = new InMemoryActionCatalog();
            DefinitionCompilerService.RegisterBuiltinActions(catalog);
            return catalog;
        });
        services.AddSingleton<IActionCatalog>(sp => sp.GetRequiredService<InMemoryActionCatalog>());
        services.AddSingleton<IActionVisibilityResolver, DefaultActionVisibilityResolver>();
        services.AddSingleton<StateWorkflowDefinitionLoader>();
        services.AddSingleton<NodesWorkflowDefinitionLoader>();
        services.AddSingleton<DefinitionLoadStrategy>();
        services.AddSingleton<IDefinitionLoadStrategy>(sp => sp.GetRequiredService<DefinitionLoadStrategy>());
        services.AddSingleton<IDefinitionCompilerService, DefinitionCompilerService>();
        services.AddSingleton<IActionDeliveryPolicyResolver, ActionDeliveryPolicyResolver>();
        AddEventDeliveryRetryOptions(services, configuration);
        AddForkChildExpansionOptions(services, configuration);
        services.AddHttpContextAccessor();
        services.AddScoped<ICorrelationIdAccessor, Infrastructure.HttpContextCorrelationIdAccessor>();
        return services;
    }

    /// <summary>
    /// Persistence / Engine / Actions / Runtime HostedService など実行系 DI を登録する。
    /// </summary>
    /// <remarks>HTTP コントローラ・CORS・OpenAPI・テナント管理・JWT 発行は含まない。</remarks>
    /// <param name="services">サービスコレクション。</param>
    /// <param name="configuration">アプリケーション設定。</param>
    /// <returns>登録後の <paramref name="services"/>。</returns>
    public static IServiceCollection AddStateviaExecutionRuntime(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var connectionString = DatabaseConnection.Resolve(configuration);
        services.AddSingleton<ITenantQueryFilterOptions>(EnabledTenantQueryFilterOptions.Instance);
        services.AddStateviaInfrastructurePersistence(connectionString);
        services.AddStateviaInfrastructureSecurity(configuration);
        // DbContextFactory と保護 API だけに依存する。Singleton の IActionExecutor が構築時に解決するため Scoped にはしない。
        services.AddSingleton<INotificationSmtpConnectionLoader, NotificationSmtpConnectionLoader>();
        services.AddSingleton<IActionBindingResolver, ActionBindingResolver>();
        services.AddStateviaRuntimeOptions(configuration);
        services.AddStateviaTenantLimits(configuration);
        services.AddSingleton<INodesSchemaProvider, NodesSchemaProvider>();
        services.AddStateviaCoreApplication();
        services.AddScoped<IExecutionMutationPersistence, ExecutionMutationPersistence>();
        services.AddScoped<DisplayIdServiceImpl>();
        services.AddScoped<IDisplayIdService>(sp => sp.GetRequiredService<DisplayIdServiceImpl>());
        services.AddScoped<IDisplayIdWriteService>(sp => sp.GetRequiredService<DisplayIdServiceImpl>());
        services.AddStateviaInfrastructureCommon();
        services.AddSingleton<IExecutionIdGenerator>(
            sp => new DelegateExecutionIdGenerator(() => sp.GetRequiredService<IIdGenerator>().NewSequentialGuid().ToString()));
        var runtimeOptions = configuration.GetSection(RuntimeOptions.SectionName).Get<RuntimeOptions>()
            ?? new RuntimeOptions();
        services.AddStateviaExecutionEngine(options =>
        {
            // Action を呼ぶのは Worker を動かすプロセスだけなので、それ以外は Engine の既定のままにする。
            // 範囲の検証は AddStateviaRuntimeOptions の ValidateOnStart が行う。
            if (runtimeOptions.EnableInProcessWorker)
            {
                options.MaxParallelism = configuration.GetValue(
                    $"{WorkerRuntimeOptions.SectionName}:{nameof(WorkerRuntimeOptions.ActionParallelism)}",
                    WorkerRuntimeOptions.DefaultActionParallelism);
            }
        });
        AddExecutionProjectionQueueOptions(services, configuration);
        services.AddSingleton<ExecutionProjectionUpdateQueueService>();
        services.AddSingleton<IExecutionProjectionUpdateQueue>(sp => sp.GetRequiredService<ExecutionProjectionUpdateQueueService>());
        services.AddHostedService(sp => sp.GetRequiredService<ExecutionProjectionUpdateQueueService>());
        services.AddHostedService<ExecutionProjectionCatchUpHostedService>();
        // Engine の通知ハンドラの登録役。投影キューの後・Worker の前に起動し、逆順に止まるよう、この位置で登録する。
        services.AddHostedService<EngineHandlerRegistrationService>();
        if (runtimeOptions.EnableInProcessWorker)
            services.AddStateviaRuntimeWorkerHostedService();
        if (runtimeOptions.EnableInProcessDelayWaitScheduler)
            services.AddHostedService<DelayWaitSchedulerHostedService>();
        if (runtimeOptions.EnableInProcessOwnershipRecovery)
            services.AddHostedService<ExecutionOwnershipRecoveryHostedService>();
        if (runtimeOptions.EnableInProcessScheduleDispatcher)
            services.AddHostedService<ExecutionScheduleDispatcherHostedService>();
        if (runtimeOptions.EnableInProcessCommandDedupPurge)
            services.AddHostedService<CommandDedupPurgeHostedService>();
        services.AddScoped<IGraphDefinitionService, GraphDefinitionService>();
        services.AddHttpClient();
        services.AddStateviaInfrastructureNotification(configuration);
        services.AddScoped<IChildWorkflowRunner, ChildWorkflowRunner>();
        services.AddSingleton<InMemoryActionCatalog>(sp =>
        {
            var catalog = new InMemoryActionCatalog();
            DefinitionCompilerService.RegisterBuiltinActions(catalog);
            return catalog;
        });
        services.AddSingleton<IActionCatalog>(sp => sp.GetRequiredService<InMemoryActionCatalog>());
        services.AddStateviaInfrastructureModules(configuration);
        services.AddSingleton<IModuleManagementService, ModuleManagementService>();
        services.AddSingleton<ModuleLoadHostedServiceDependencies>();
        services.AddHostedService<ModuleLoadHostedService>();
        services.AddSingleton<IActionVisibilityResolver, DefaultActionVisibilityResolver>();
        AddExecutionPolicyOptions(services, configuration);
        AddActionHostClientOptions(services, configuration);
        services.AddSingleton<IExecutionPolicyProvider, TenantExecutionPolicyProvider>();
        services.AddSingleton<IActionExecutionPolicy, ConfigurableExecutionPolicy>();
        services.AddSingleton<GrpcActionHostExecutionClient>();
        services.AddSingleton<IActionHostExecutionClient>(sp => sp.GetRequiredService<GrpcActionHostExecutionClient>());
        services.AddSingleton<IActionExecutionBackend, InProcessBackend>();
        services.AddSingleton<IActionExecutionBackend, OutOfProcessBackend>();
        services.AddSingleton<IActionExecutionBackend, ContainerActionBackend>();
        services.AddSingleton<IActionExecutionBackend, WasmActionBackend>();
        services.AddSingleton<ISandboxTenantKeyLookup, SandboxTenantKeyLookup>();
        services.AddSingleton<IDockerContainerClient, DockerDotNetContainerClient>();
        services.AddSingleton<IEphemeralActionHostExecutor, GrpcEphemeralActionHostExecutor>();
        services.AddSingleton<IActionSandboxRuntime, DockerSandboxRuntime>();
        services.AddSingleton<IActionExecutionBackendSelector, ActionExecutionBackendSelector>();
        services.AddSingleton<DispatchingActionExecutor>();
        services.AddSingleton<IActionExecutor>(sp => new NotificationSmtpActionExecutor(
            sp.GetRequiredService<DispatchingActionExecutor>(),
            sp.GetService<INotificationSmtpConnectionLoader>()));
        services.AddSingleton<StateWorkflowDefinitionLoader>();
        services.AddSingleton<NodesWorkflowDefinitionLoader>();
        services.AddSingleton<DefinitionLoadStrategy>();
        services.AddSingleton<IDefinitionLoadStrategy>(sp => sp.GetRequiredService<DefinitionLoadStrategy>());
        services.AddSingleton<IDefinitionCompilerService, DefinitionCompilerService>();
        services.AddSingleton<IActionDeliveryPolicyResolver, ActionDeliveryPolicyResolver>();
        AddEventDeliveryRetryOptions(services, configuration);
        AddForkChildExpansionOptions(services, configuration);
        services.TryAddSingleton<IUnexpectedExceptionReporter>(NullUnexpectedExceptionReporter.Instance);
        // Worker でも解決可能にする（HTTP 文脈がなければ空文字）。
        services.AddHttpContextAccessor();
        services.AddScoped<Statevia.Core.Application.Contracts.Services.ICorrelationIdAccessor, Infrastructure.HttpContextCorrelationIdAccessor>();
        return services;
    }
    /// <summary>
    /// HTTP API 向けサービス（認証・テナント管理・MVC・OpenAPI 等）を登録する。
    /// </summary>
    /// <param name="services">サービスコレクション。</param>
    /// <param name="configuration">アプリケーション設定。</param>
    /// <returns>登録後の <paramref name="services"/>。</returns>
    public static IServiceCollection AddStateviaApiHost(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddStateviaJwtAuth(configuration);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<LoginFailureLockStore>();
        services.AddSingleton<ILoginFailureLockStore>(sp => sp.GetRequiredService<LoginFailureLockStore>());
        services.AddHostedService<LoginFailureLockPurgeHostedService>();
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<PrincipalResourceGrantAdminService>();
        services.AddScoped<ITenantAdministrationService, TenantAdministrationService>();
        services.AddScoped<ITenantNotificationSmtpService, TenantNotificationSmtpService>();
        services.AddScoped<ITenantActionBindingService, TenantActionBindingService>();
        services.AddScoped<ITenantAuditRecordService, TenantAuditRecordService>();
        services.AddOptions<DevAdminBootstrapOptions>()
            .Bind(configuration.GetSection(DevAdminBootstrapOptions.SectionName));
        services.AddHostedService<TenantBootstrapHostedService>();
        services.AddScoped<ExecutionStreamService>();
        services.AddOptions<RequestLogOptions>()
            .Configure<IHostEnvironment>(ConfigureRequestLogOptions);
        services.AddOptions<CorsOptions>()
            .Bind(configuration.GetSection(CorsOptions.SectionName));
        AddCorsDefaultPolicy(services, configuration);
        services.AddStateviaOpenApi();
        services.AddControllers(options => options.Filters.Add<ApiExceptionFilter>())
            .AddControllersAsServices()
            .AddJsonOptions(jsonOptions =>
            {
                jsonOptions.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                jsonOptions.JsonSerializerOptions.DictionaryKeyPolicy = JsonNamingPolicy.CamelCase;
            });
        services.Configure<ApiBehaviorOptions>(ConfigureApiValidationResponse);
        return services;
    }
    /// <summary>Projection キュー Options のバインドと起動時検証（分類 A）。</summary>
    private static void AddExecutionProjectionQueueOptions(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ExecutionProjectionQueueOptions>()
            .Bind(configuration.GetSection("ExecutionProjectionQueue"))
            .Validate(o => o.MaxGlobalQueueSize >= 1, "ExecutionProjectionQueue:MaxGlobalQueueSize must be >= 1.")
            .Validate(o => o.ProjectionFlushDebounceMs is >= 0 and <= 250, "ExecutionProjectionQueue:ProjectionFlushDebounceMs must be between 0 and 250.")
            .ValidateOnStart();
    }
    /// <summary>Execution Policy / Docker サンドボックス Options のバインドと起動時検証（分類 A）。</summary>
    private static void AddExecutionPolicyOptions(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ExecutionPolicyOptions>()
            .Bind(configuration.GetSection(ExecutionPolicyOptions.SectionName))
            .Validate(
                IsValidSandboxTimeoutSeconds,
                $"Statevia:ExecutionPolicy:Sandbox:TimeoutSeconds must be between {SandboxOptions.MinTimeoutSeconds} and {SandboxOptions.MaxTimeoutSeconds} when set.")
            .Validate(
                IsValidSandboxMemoryLimitMiB,
                $"Statevia:ExecutionPolicy:Sandbox:MemoryLimitMiB must be between {SandboxOptions.MinMemoryLimitMiB} and {SandboxOptions.MaxMemoryLimitMiB} when set.")
            .Validate(
                IsValidSandboxCpuLimit,
                $"Statevia:ExecutionPolicy:Sandbox:CpuLimit must be between {SandboxOptions.MinCpuLimit} and {SandboxOptions.MaxCpuLimit} when set.")
            .Validate(
                IsValidDockerDefaultTimeoutSeconds,
                $"Statevia:ExecutionPolicy:Sandbox:Docker:DefaultTimeoutSeconds must be between {DockerSandboxOptions.MinDefaultTimeoutSeconds} and {DockerSandboxOptions.MaxDefaultTimeoutSeconds}.")
            .Validate(
                IsValidDockerGrpcPort,
                $"Statevia:ExecutionPolicy:Sandbox:Docker:GrpcPort must be between {DockerSandboxOptions.MinGrpcPort} and {DockerSandboxOptions.MaxGrpcPort}.")
            .Validate(
                IsSupportedDockerNetworkMode,
                "Statevia:ExecutionPolicy:Sandbox:Docker:NetworkMode 'none' is not supported.")
            .ValidateOnStart();
    }
    /// <summary>Action Host クライアント Options のバインドと起動時検証（分類 A / C）。</summary>
    private static void AddActionHostClientOptions(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ActionHostClientOptions>()
            .Bind(configuration.GetSection(ActionHostClientOptions.SectionName))
            .Validate(
                IsValidActionHostBaseUrl,
                "Statevia:ActionHost:BaseUrl must be an absolute http(s) URI when set.")
            .Validate(
                IsValidActionHostEndpoints,
                "Statevia:ActionHost:Endpoints must contain only absolute http(s) URIs.")
            .Validate(
                IsExclusiveActionHostAddress,
                "Statevia:ActionHost:BaseUrl and Statevia:ActionHost:Endpoints must not both be set.")
            .ValidateOnStart();
    }
    /// <summary>イベント配送リトライ Options のバインドと起動時検証（分類 A）。</summary>
    private static void AddEventDeliveryRetryOptions(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<Statevia.Core.Application.Configuration.EventDeliveryRetryOptions>()
            .Bind(configuration.GetSection("EventDelivery:Retry"))
            .Validate(o => o.MaxAttempts is >= 1 and <= 50, "EventDelivery:Retry:MaxAttempts must be between 1 and 50.")
            .Validate(o => o.BaseDelayMs is >= 0 and <= 600_000, "EventDelivery:Retry:BaseDelayMs is out of range.")
            .Validate(o => o.MaxDelayMs is >= 0 and <= 600_000, "EventDelivery:Retry:MaxDelayMs is out of range.")
            .Validate(o => o.MaxDelayMs >= o.BaseDelayMs, "EventDelivery:Retry:MaxDelayMs must be >= BaseDelayMs.")
            .Validate(o => o.MaxTotalBackoffMs is >= 0 and <= 600_000, "EventDelivery:Retry:MaxTotalBackoffMs is out of range.")
            .Validate(
                o => o.SerializablePersistenceMaxAttempts is >= 1 and <= 50,
                "EventDelivery:Retry:SerializablePersistenceMaxAttempts must be between 1 and 50.")
            .ValidateOnStart();
    }

    /// <summary>Fork 物理子展開リトライ Options。</summary>
    private static void AddForkChildExpansionOptions(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ForkChildExpansionOptions>()
            .Bind(configuration.GetSection(ForkChildExpansionOptions.SectionName))
            .Validate(o => o.MaxAttempts is >= 1 and <= 50, $"{ForkChildExpansionOptions.SectionName}:MaxAttempts must be between 1 and 50.")
            .Validate(o => o.BaseDelayMs is >= 0 and <= 600_000, $"{ForkChildExpansionOptions.SectionName}:BaseDelayMs is out of range.")
            .ValidateOnStart();
    }
    private static bool IsValidSandboxTimeoutSeconds(ExecutionPolicyOptions options) =>
        options.Sandbox.TimeoutSeconds is null
        || options.Sandbox.TimeoutSeconds is >= SandboxOptions.MinTimeoutSeconds
            and <= SandboxOptions.MaxTimeoutSeconds;
    private static bool IsValidSandboxMemoryLimitMiB(ExecutionPolicyOptions options) =>
        options.Sandbox.MemoryLimitMiB is null
        || options.Sandbox.MemoryLimitMiB is >= SandboxOptions.MinMemoryLimitMiB
            and <= SandboxOptions.MaxMemoryLimitMiB;
    private static bool IsValidSandboxCpuLimit(ExecutionPolicyOptions options) =>
        options.Sandbox.CpuLimit is null
        || options.Sandbox.CpuLimit is >= SandboxOptions.MinCpuLimit
            and <= SandboxOptions.MaxCpuLimit;
    private static bool IsValidDockerDefaultTimeoutSeconds(ExecutionPolicyOptions options) =>
        options.Sandbox.Docker.DefaultTimeoutSeconds is >= DockerSandboxOptions.MinDefaultTimeoutSeconds
            and <= DockerSandboxOptions.MaxDefaultTimeoutSeconds;
    private static bool IsValidDockerGrpcPort(ExecutionPolicyOptions options) =>
        options.Sandbox.Docker.GrpcPort is >= DockerSandboxOptions.MinGrpcPort
            and <= DockerSandboxOptions.MaxGrpcPort;
    private static bool IsSupportedDockerNetworkMode(ExecutionPolicyOptions options) =>
        string.IsNullOrWhiteSpace(options.Sandbox.Docker.NetworkMode)
        || !string.Equals(options.Sandbox.Docker.NetworkMode.Trim(), "none", StringComparison.OrdinalIgnoreCase);
    private static bool IsValidActionHostBaseUrl(ActionHostClientOptions options) =>
        string.IsNullOrWhiteSpace(options.BaseUrl) || IsAbsoluteHttpUri(options.BaseUrl);

    private static bool IsValidActionHostEndpoints(ActionHostClientOptions options) =>
        (options.Endpoints ?? []).All(endpoint => string.IsNullOrWhiteSpace(endpoint) || IsAbsoluteHttpUri(endpoint));

    private static bool IsExclusiveActionHostAddress(ActionHostClientOptions options)
    {
        var hasBaseUrl = !string.IsNullOrWhiteSpace(options.BaseUrl);
        var hasEndpoints = (options.Endpoints ?? []).Any(static endpoint => !string.IsNullOrWhiteSpace(endpoint));
        return !hasBaseUrl || !hasEndpoints;
    }

    private static bool IsAbsoluteHttpUri(string value) =>
        Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    /// <summary>
    /// 設定されたオリジンだけを許可する既定 CORS ポリシーを登録する。未設定時は ACAO を付けない。
    /// </summary>
    /// <param name="services">DI コンテナ。</param>
    /// <param name="configuration">アプリケーション設定。</param>
    private static void AddCorsDefaultPolicy(IServiceCollection services, IConfiguration configuration)
    {
        var allowedOrigins = ResolveCorsAllowedOrigins(configuration);
        services.AddCors(options =>
        {
            options.AddDefaultPolicy(policy =>
            {
                if (allowedOrigins.Length == 0)
                {
                    return;
                }

                policy.WithOrigins(allowedOrigins)
                    .AllowAnyHeader()
                    .AllowAnyMethod();
            });
        });
    }

    /// <summary>空白・末尾スラッシュを除いた許可オリジン一覧を返す。</summary>
    private static string[] ResolveCorsAllowedOrigins(IConfiguration configuration)
    {
        var configured = configuration.GetSection(CorsOptions.SectionName).Get<CorsOptions>()?.AllowedOrigins
            ?? [];
        return configured
            .Where(static origin => !string.IsNullOrWhiteSpace(origin))
            .Select(static origin => origin.Trim().TrimEnd('/'))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static void ConfigureRequestLogOptions(RequestLogOptions options, IHostEnvironment environment)
    {
        if (environment.IsProduction())
        {
            options.LogRequestBody = false;
            options.LogResponseBody = false;
        }
        else
        {
            options.LogRequestBody = true;
            options.LogResponseBody = true;
        }
        if (string.Equals(Environment.GetEnvironmentVariable("STATEVIA_LOG_HTTP_BODIES"), "true",
                StringComparison.OrdinalIgnoreCase))
        {
            options.LogRequestBody = true;
            options.LogResponseBody = true;
        }
    }
    private static void ConfigureApiValidationResponse(ApiBehaviorOptions options)
    {
        options.InvalidModelStateResponseFactory = context =>
        {
            var detailItems = context.ModelState
                .Where(kvp => kvp.Value?.Errors.Count > 0)
                .SelectMany(kvp => kvp.Value!.Errors.Select(error => new
                {
                    field = NormalizeModelStateFieldName(kvp.Key),
                    message = string.IsNullOrWhiteSpace(error.ErrorMessage)
                        ? "Validation failed"
                        : error.ErrorMessage
                }))
                .ToArray();
            var message = detailItems.Length > 0
                ? string.Join("; ", detailItems.Select(d => d.message))
                : "Validation failed";
            return new UnprocessableEntityObjectResult(
                new ErrorResponse
                {
                    Error = new ApiError
                    {
                        Code = ApiErrorCodes.ValidationError,
                        Message = message,
                        Details = detailItems
                    }
                });
        };
    }
    /// <summary>
    /// ModelState キー（例: <c>request.Name</c>）を camelCase のフィールド名へ正規化する。
    /// </summary>
    private static string NormalizeModelStateFieldName(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return key;
        var segment = key;
        var lastDot = key.LastIndexOf('.');
        if (lastDot >= 0 && lastDot < key.Length - 1)
            segment = key[(lastDot + 1)..];
        if (segment.Length == 0)
            return key;
        if (segment.Length == 1)
            return char.ToLowerInvariant(segment[0]).ToString();
        return string.Create(segment.Length, segment, static (span, value) =>
        {
            span[0] = char.ToLowerInvariant(value[0]);
            value.AsSpan(1).CopyTo(span[1..]);
        });
    }
}
