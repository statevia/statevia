using Microsoft.Extensions.DependencyInjection;
using Statevia.Core.Application.Limits;
using Statevia.Core.Application.Services;

namespace Statevia.Core.Application.DependencyInjection;

/// <summary>
/// Core.Application ユースケース層の DI 登録。
/// </summary>
public static class ApplicationServiceCollectionExtensions
{
    /// <summary>
    /// Core.Application のユースケースサービスを DI コンテナに登録する。
    /// </summary>
    /// <param name="services">サービスコレクション。</param>
    /// <returns>チェーン用の <paramref name="services"/>。</returns>
    public static IServiceCollection AddStateviaCoreApplication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddScoped<IAuditContext, AuditContext>();
        services.AddScoped<ICommandDedupService, CommandDedupService>();
        services.AddSingleton<TenantResourceLimitGuard>();
        services.AddScoped<IProjectAuthorizationService, ProjectAuthorizationService>();
        services.AddScoped<IProjectService, ProjectService>();
        services.AddScoped<IDefinitionService, DefinitionService>();
        services.AddScoped<IExecutionSecuritySnapshotFactory, ExecutionSecuritySnapshotFactory>();
        services.AddSingleton<IActionSchemaService, ActionSchemaService>();
        services.AddSingleton<IDefinitionSchemaService, DefinitionSchemaService>();
        services.AddSingleton<ExecutionOwnershipTracker>();
        services.AddScoped<LeftoverEngineCleaner>();
        services.AddScoped<PrincipalResourceGrantAuthorization>();
        services.AddScoped<ExecutionAuthorizationGuard>();
        services.AddScoped<ExecutionEngineSession>();
        services.AddScoped<ExecutionQueryService>();
        services.AddScoped<ExecutionIdempotencyService>();
        services.AddScoped<ExecutionTerminalWriteGuard>();
        services.AddScoped<ExecutionResumeRecorder>();
        services.AddScoped<ExecutionTerminalRecorder>();
        services.AddScoped<ExecutionProgressRecorder>();
        services.AddScoped<ExecutionCheckpointProjector>();
        services.AddScoped<ExecutionProjectionOrchestrator>();
        services.AddScoped<ExecutionLifecycleCommandService>();
        services.AddScoped<ExecutionCheckpointService>();
        services.AddScoped<ExecutionForkJoinCoordinator>();
        services.AddScoped<ExecutionWaitEventService>();
        services.AddScoped<ILoadedExecutionResumer>(static provider => provider.GetRequiredService<ExecutionWaitEventService>());
        services.AddScoped<ExecutionOwnershipService>();
        services.AddScoped<ExecutionRecoveryService>();
        services.AddScoped<IExecutionService, ExecutionService>();
        services.AddScoped<IEventIngressService, EventIngressService>();
        services.AddScoped<IEventSubscriptionQueryService, EventSubscriptionQueryService>();
        services.AddScoped<IForkChildExecutionCoordinator, ForkChildExecutionCoordinator>();
        services.AddScoped<IForkExpansionHostHandler, ForkExpansionHostHandler>();
        services.AddScoped<ExecutionScheduleDefinitionResolver>();
        services.AddScoped<IExecutionScheduleService, ExecutionScheduleService>();
        services.AddSingleton<ExecutionScheduleFireSupport>();
        services.AddScoped<IExecutionScheduleDispatchService, ExecutionScheduleDispatchService>();
        services.AddScoped<ISystemScheduleProvisioner, SystemScheduleProvisioner>();

        return services;
    }
}
