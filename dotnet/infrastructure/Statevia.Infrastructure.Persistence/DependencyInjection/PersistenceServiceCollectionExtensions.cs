using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Statevia.Infrastructure.Persistence.Repositories;

namespace Statevia.Infrastructure.Persistence.DependencyInjection;

/// <summary>EF Core 永続化層の DI 登録。</summary>
public static class PersistenceServiceCollectionExtensions
{
    /// <summary>
    /// <see cref="CoreDbContext"/>、UoW、トランザクション実行、リポジトリ実装を登録する。
    /// </summary>
    /// <param name="services">サービスコレクション。</param>
    /// <param name="connectionString">PostgreSQL 接続文字列。</param>
    /// <returns>登録後の <paramref name="services"/>（呼び出しを連ねるため）。</returns>
    public static IServiceCollection AddStateviaInfrastructurePersistence(
        this IServiceCollection services,
        string connectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        services.AddDbContextFactory<CoreDbContext>((_, options) =>
            options.UseNpgsql(connectionString, o => o.MigrationsHistoryTable("__ef_migrations_history")));

        services.AddScoped<ICoreUnitOfWorkFactory, CoreUnitOfWorkFactory>();
        services.AddScoped<ICoreTransactionExecutor, CoreTransactionExecutor>();

        services.AddScoped<IProjectRepository, ProjectRepository>();
        services.AddScoped<IDefinitionRepository, DefinitionRepository>();
        services.AddScoped<IExecutionRepository, ExecutionRepository>();
        services.AddScoped<IExecutionGraphProjectionRepository, ExecutionGraphProjectionRepository>();
        services.AddScoped<IExecutionSummaryRepository, ExecutionSummaryRepository>();
        services.AddScoped<IExecutionCursorRepository, ExecutionCursorRepository>();
        services.AddScoped<IExecutionWaitRepository, ExecutionWaitRepository>();
        services.AddScoped<IExecutionBranchRepository, ExecutionBranchRepository>();
        services.AddScoped<IExecutionWorkQueue, ExecutionWorkQueue>();
        services.AddScoped<IExecutionCheckpointStore, PostgresExecutionCheckpointStore>();
        services.AddScoped<ICommandDedupRepository, CommandDedupRepository>();
        services.AddScoped<IEventDeliveryDedupRepository, EventDeliveryDedupRepository>();
        services.AddScoped<IEventStoreRepository, EventStoreRepository>();
        services.AddScoped<IExecutionScheduleRepository, ExecutionScheduleRepository>();
        services.AddScoped<IPrincipalResourceGrantStore, PrincipalResourceGrantStore>();
        // DbContext に直接保存する管理系サービスは具象型の DbContext 版を使う。
        services.AddScoped<AuditRecordWriter>();
        services.AddScoped<Statevia.Core.Application.Contracts.Auditing.IAuditRecordWriter>(
            sp => sp.GetRequiredService<AuditRecordWriter>());

        return services;
    }
}
