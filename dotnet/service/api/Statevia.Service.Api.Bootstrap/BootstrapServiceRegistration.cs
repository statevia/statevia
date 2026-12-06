using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Statevia.Core.Application.Contracts.Services;
using Statevia.Infrastructure.Common;
using Statevia.Infrastructure.Persistence;
using Statevia.Infrastructure.Security;
using Statevia.Runtime.DependencyInjection;

namespace Statevia.Service.Api.Bootstrap;

/// <summary>ブートストラップ CLI 用 DI 登録。</summary>
internal static class BootstrapServiceRegistration
{
    /// <summary>接続文字列を解決してサービスを登録する。</summary>
    /// <param name="globalOptions">共通の CLI 引数。<c>--database-url</c> と <c>--config</c> を接続文字列の解決に使う。省略時は引数なし。</param>
    /// <returns>ブートストラップの各サービスを登録したプロバイダー。破棄は呼び出し側が持つ。</returns>
    public static ServiceProvider BuildProvider(BootstrapGlobalCliOptions? globalOptions = null) =>
        BuildProviderCore(registerNpgsql: true, dbContextFactory: null, globalOptions, configuration: null);

    /// <summary>テスト用: 既存の <see cref="IDbContextFactory{CoreDbContext}"/> でサービスを登録する。</summary>
    /// <param name="dbContextFactory">接続文字列の代わりに使う DbContext のファクトリ。</param>
    /// <param name="configuration">テナント上限のデプロイ既定と天井を読む設定。省略時は空。</param>
    /// <returns>ブートストラップの各サービスを登録したプロバイダー。破棄は呼び出し側が持つ。</returns>
    internal static ServiceProvider BuildProvider(
        IDbContextFactory<CoreDbContext> dbContextFactory,
        IConfiguration? configuration = null) =>
        BuildProviderCore(registerNpgsql: false, dbContextFactory, globalOptions: null, configuration);

    private static ServiceProvider BuildProviderCore(
        bool registerNpgsql,
        IDbContextFactory<CoreDbContext>? dbContextFactory,
        BootstrapGlobalCliOptions? globalOptions,
        IConfiguration? configuration)
    {
        var services = new ServiceCollection();
        IConfiguration effectiveConfiguration;
        if (registerNpgsql)
        {
            globalOptions ??= BootstrapGlobalCliOptions.Empty;
            effectiveConfiguration = BootstrapConfiguration.Build(globalOptions);
            var connectionString = DatabaseConnection.Resolve(effectiveConfiguration, globalOptions.DatabaseUrl);
            services.AddDbContextFactory<CoreDbContext>(builder =>
                builder.UseNpgsql(connectionString, o => o.MigrationsHistoryTable("__ef_migrations_history")));
        }
        else
        {
            // テストの経路。設定を渡さなければ、テナント上限のデプロイ既定と天井は空の設定（推論の既定）から組む。
            effectiveConfiguration = configuration ?? new ConfigurationBuilder().Build();
            services.AddSingleton(dbContextFactory!);
        }

        AddBootstrapServices(services, effectiveConfiguration);
        return services.BuildServiceProvider();
    }

    private static void AddBootstrapServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<ITenantContextAccessor>(NullTenantContextAccessor.Instance);
        services.AddSingleton<ITenantQueryFilterOptions>(DisabledTenantQueryFilterOptions.Instance);
        services.AddSingleton<IIdGenerator, DefaultIdGenerator>();
        services.AddSingleton<PasswordCredentialService>();
        services.AddSingleton<IPlatformDataAccess, PlatformDataAccess>();
        services.AddSingleton<TenantBootstrap>();
        services.AddSingleton<TenantAdminBootstrap>();
        // テナント上限は 3 プロセスと同じ登録と検証から取る。設定が矛盾していると TenantLimitBootstrap の解決で失敗する。
        services.AddStateviaTenantLimitDeployment(configuration);
        services.AddSingleton<TenantLimitBootstrap>();
    }
}
