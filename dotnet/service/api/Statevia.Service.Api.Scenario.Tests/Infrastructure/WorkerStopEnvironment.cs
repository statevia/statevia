using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Core.Application.Contracts.Services;
using Statevia.Core.Engine.Abstractions;
using Statevia.Infrastructure.Security;

namespace Statevia.Service.Api.Scenario.Tests.Infrastructure;

/// <summary>落とす Worker と、引き継ぐ Worker を、専用のデータベースの上で順に動かす。</summary>
/// <remarks>共有の Host の Worker が同じ work item を取らないように、テストごとにデータベースを分ける。</remarks>
public sealed class WorkerStopEnvironment : IAsyncDisposable
{
    /// <summary>呼び出しを数える Action。標準の配送ポリシー。</summary>
    public const string CountAction = "scenario.actions.count";

    /// <summary>呼び出しを数える Action。<c>no-redeliver</c> を宣言する。</summary>
    public const string CountOnceAction = "scenario.actions.count-once";

    private readonly List<IAsyncDisposable> _hosts = [];

    private readonly string _adminConnectionString;
    private readonly string _databaseName;

    private WorkerStopEnvironment(string adminConnectionString, string databaseName)
    {
        _adminConnectionString = adminConnectionString;
        _databaseName = databaseName;
        ConnectionString = new NpgsqlConnectionStringBuilder(adminConnectionString) { Database = databaseName, MaxPoolSize = 20 }.ConnectionString;
    }

    /// <summary>専用のデータベースの接続文字列。</summary>
    public string ConnectionString { get; }

    /// <summary>専用のデータベースを作り、既定のテナントと権限のカタログを用意する。</summary>
    /// <param name="adminConnectionString">コンテナの接続文字列。</param>
    /// <returns>用意した環境。</returns>
    public static async Task<WorkerStopEnvironment> CreateAsync(string adminConnectionString)
    {
        var databaseName = $"worker_stop_{Guid.NewGuid():N}";
        await ExecuteAdminAsync(adminConnectionString, $"CREATE DATABASE {databaseName}");
        var environment = new WorkerStopEnvironment(adminConnectionString, databaseName);
        await using var db = environment.CreateDbContext();
        await db.Database.MigrateAsync();
        return environment;
    }

    /// <summary>専用のデータベースへの DbContext を作る。</summary>
    /// <returns>呼び出し側が破棄する DbContext。</returns>
    internal CoreDbContext CreateDbContext() => new(new DbContextOptionsBuilder<CoreDbContext>()
        .UseNpgsql(ConnectionString, options => options.MigrationsHistoryTable("__ef_migrations_history"))
        .Options);

    /// <summary>API と Worker を 1 つのプロセスで動かす Host を起動する。</summary>
    /// <param name="stop">この Host を落とす位置。</param>
    /// <param name="usesLogicalFork">並列分岐の枝を、別の Execution にせずに 1 つの Execution の中で動かすか。</param>
    /// <returns>起動した Host。環境と一緒に破棄される。</returns>
    public async Task<WebApplicationFactory<Statevia.Service.Api.Program>> StartHostAsync(WorkerStopSwitch stop, bool usesLogicalFork = false)
    {
#pragma warning disable CA2000 // 元の Factory は環境が破棄する。
        var root = new StateviaScenarioWebApplicationFactory(ConnectionString);
#pragma warning restore CA2000
        _hosts.Add(root);
        var host = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Statevia:Runtime:Worker:DrainTimeout", "00:00:00");
            builder.ConfigureTestServices(services =>
            {
                services.ConfigureDbContext<CoreDbContext>(options => options.AddInterceptors(new StoppedDatabaseInterceptor(stop)));
                Decorate<IExecutionCheckpointStore>(services, inner => WorkerStopProxy<IExecutionCheckpointStore>.Wrap(inner, stop));
                Decorate<IForkChildExecutionCoordinator>(services, inner => WorkerStopProxy<IForkChildExecutionCoordinator>.Wrap(inner, stop));
                if (usesLogicalFork)
                    Decorate<IExecutionEngine>(services, LogicalForkEngineProxy.Wrap);
                Decorate<IActionCatalog>(services, catalog =>
                {
                    Register(catalog, CountAction, ActionDeliveryPolicy.Redeliver, stop);
                    Register(catalog, CountOnceAction, ActionDeliveryPolicy.NoRedeliver, stop);
                    return catalog;
                });
            });
        });
        using var scope = host.Services.CreateScope();
        var platform = scope.ServiceProvider.GetRequiredService<IPlatformDataAccess>();
        await platform.EnsureDefaultTenantAsync(CancellationToken.None);
        await platform.EnsurePermissionCatalogAsync(CancellationToken.None);
        return host;
    }

    /// <summary>落ちた Worker の lease が切れた状態にする（切れるまでの時間を待たない）。</summary>
    public async Task ExpireLeasesAsync()
    {
        await using var db = CreateDbContext();
        var expired = DateTime.UtcNow.AddMinutes(-1);
        await db.ExecutionCheckpoints.Where(x => x.LeaseUntil != null)
            .ExecuteUpdateAsync(x => x.SetProperty(row => row.LeaseUntil, expired));
        await db.ExecutionWorkItems.Where(x => x.LeaseUntil != null)
            .ExecuteUpdateAsync(x => x.SetProperty(row => row.LeaseUntil, expired));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
            await host.DisposeAsync();

        // テストごとのデータベースのプールが接続を握り続けると、コンテナの接続の上限に達する。
        await ExecuteAdminAsync(_adminConnectionString, $"DROP DATABASE IF EXISTS {_databaseName} WITH (FORCE)");
    }

    private static async Task ExecuteAdminAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
#pragma warning disable CA2100 // 埋め込むのは、このクラスが作った英数字のデータベース名だけ。
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }

    private static void Register(IActionCatalog catalog, string actionId, ActionDeliveryPolicy policy, WorkerStopSwitch stop) =>
        catalog.Register(
            new ActionDescriptor
            {
                ActionId = actionId,
                ModuleId = "scenario.actions",
                Version = "1.0.0",
                TrustLevel = ActionTrustLevel.Trusted,
                Source = ActionSourceKind.Builtin,
                Visibility = ActionVisibility.Builtin
            },
            new ActionCatalogEntry(
                InProcessFactory: _ => new StopSwitchAction(stop),
                ExecutionContract: new ActionExecutionContract(policy)));

    private static void Decorate<T>(IServiceCollection services, Func<T, T> decorate)
        where T : class
    {
        var original = services.Last(descriptor => descriptor.ServiceType == typeof(T));
        services.Add(new ServiceDescriptor(
            typeof(T),
            provider => decorate((T)(original.ImplementationFactory?.Invoke(provider)
                ?? ActivatorUtilities.CreateInstance(provider, original.ImplementationType!))),
            original.Lifetime));
    }
}
