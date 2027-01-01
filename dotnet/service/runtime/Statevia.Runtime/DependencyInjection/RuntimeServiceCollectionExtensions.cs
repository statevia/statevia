using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Statevia.Core.Application.Configuration;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Core.Application.Contracts.Security;
using Statevia.Core.Application.Scheduling;
using Statevia.Infrastructure.Common;
using Statevia.Infrastructure.Common.DependencyInjection;
using Statevia.Infrastructure.Persistence.DependencyInjection;
using Statevia.Infrastructure.Security.DependencyInjection;
using Statevia.Runtime.Configuration;
using Statevia.Runtime.Services;

namespace Statevia.Runtime.DependencyInjection;

/// <summary>ランタイム用 hosted service の登録拡張。</summary>
public static class RuntimeServiceCollectionExtensions
{
    /// <summary>
    /// Scheduler 専用ホスト向けに Common（IIdGenerator）・Persistence・書き込み可能なテナント文脈・
    /// DelayWait / OwnershipRecovery / スケジュール Dispatcher / 期限切れの冪等キーの記録の削除を登録する。
    /// </summary>
    /// <remarks>
    /// <para>システム全体の wait / ownership / due スケジュールをスキャンするためテナントフィルタは無効化する。</para>
    /// <para>Start 受理が <see cref="ITenantContextAccessor.SetContext"/> できるよう Security の文脈を使う。JWT 発行は登録しない。</para>
    /// <para>製品の実行 Engine と Action Host は登録しない。Start 受理に必要な拒否実装は API の scheduler プロセス登録が足す。</para>
    /// </remarks>
    /// <param name="services">サービスコレクション。</param>
    /// <param name="configuration">アプリケーション設定。接続文字列とランタイム設定を読む。</param>
    /// <returns>呼び出しをつなげるための <paramref name="services"/>。</returns>
    public static IServiceCollection AddStateviaSchedulerHost(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var connectionString = DatabaseConnection.Resolve(configuration);
        services.AddSingleton<ITenantQueryFilterOptions>(DisabledTenantQueryFilterOptions.Instance);
        services.AddStateviaInfrastructureSecurity(configuration);
        services.AddStateviaInfrastructureCommon();
        services.AddStateviaInfrastructurePersistence(connectionString);
        services.AddStateviaRuntimeOptions(configuration);
        services.AddStateviaTenantLimits(configuration);
        services.AddStateviaRuntimeSchedulers();
        return services;
    }

    /// <summary>
    /// テナント上限のデプロイ天井の起動時検証と、上書きのスナップショット（<see cref="ITenantLimitResolver"/>）を登録する。
    /// </summary>
    /// <remarks>
    /// <para>API・Worker・Scheduler が同じものを登録する。天井キーや設定済みの既定がコード窓の外、または設定済みの既定が天井を超えるときは起動を失敗させる。</para>
    /// <para>スナップショットは hosted service として起動時に裏で初回の読込を始める。全テナントの上書きは <c>IPlatformDataAccess</c> で読む。</para>
    /// </remarks>
    /// <param name="services">サービスコレクション。</param>
    /// <param name="configuration">アプリケーション設定。<c>Statevia:ExecutionPolicy:Sandbox</c> と <c>Statevia:ExecutionPolicy:LimitCeiling</c> を読む。</param>
    /// <returns>呼び出しをつなげるための <paramref name="services"/>。</returns>
    public static IServiceCollection AddStateviaTenantLimits(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddStateviaTenantLimitDeployment(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ITenantLimitOverrideReader, PlatformTenantLimitOverrideReader>();
        services.AddSingleton<TenantLimitSnapshot>();
        services.AddSingleton<ITenantLimitResolver>(static sp => sp.GetRequiredService<TenantLimitSnapshot>());
        services.AddHostedService(static sp => sp.GetRequiredService<TenantLimitSnapshot>());
        return services;
    }

    /// <summary>
    /// テナント上限のデプロイ既定とデプロイ天井（<see cref="TenantLimitDeployment"/>）と、その起動時検証を登録する。
    /// </summary>
    /// <remarks>
    /// <para>3 プロセス（<see cref="AddStateviaTenantLimits"/> から）とブートストラップ CLI が同じものを使い、上書きの検証と実効値の計算を同じ値で行う。</para>
    /// <para>天井と既定が矛盾していると、<see cref="TenantLimitDeployment"/> の解決は <see cref="OptionsValidationException"/> を投げる。ホストでは <c>ValidateOnStart</c> により起動時に投げる。</para>
    /// </remarks>
    /// <param name="services">サービスコレクション。</param>
    /// <param name="configuration">アプリケーション設定。<c>Statevia:ExecutionPolicy:Sandbox</c> と <c>Statevia:ExecutionPolicy:LimitCeiling</c> を読む。</param>
    /// <returns>呼び出しをつなげるための <paramref name="services"/>。</returns>
    public static IServiceCollection AddStateviaTenantLimitDeployment(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<TenantLimitSandboxSettings>()
            .Bind(configuration.GetSection(TenantLimitSandboxSettings.SectionPath));
        services.AddOptions<TenantLimitCeilingOptions>()
            .Bind(configuration.GetSection(TenantLimitCeilingOptions.SectionPath))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<TenantLimitCeilingOptions>, TenantLimitCeilingOptionsValidator>();
        services.AddSingleton(static sp => sp.GetRequiredService<IOptions<TenantLimitSandboxSettings>>().Value
            .ToDeployment(sp.GetRequiredService<IOptions<TenantLimitCeilingOptions>>().Value));
        return services;
    }

    /// <summary>DelayWait、OwnershipRecovery、スケジュール Dispatcher、期限切れの冪等キーの記録の削除を登録する。</summary>
    /// <remarks>
    /// 専用 scheduler ホストが常に使う。API プロセス内では
    /// <c>EnableInProcess*</c> のフラグで別途登録し、本メソッドは呼ばない。
    /// </remarks>
    /// <param name="services">サービスコレクション。</param>
    /// <returns>呼び出しをつなげるための <paramref name="services"/>。</returns>
    public static IServiceCollection AddStateviaRuntimeSchedulers(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHostedService<DelayWaitSchedulerHostedService>();
        services.AddHostedService<ExecutionOwnershipRecoveryHostedService>();
        services.AddHostedService<ExecutionScheduleDispatcherHostedService>();
        services.AddHostedService<CommandDedupPurgeHostedService>();
        return services;
    }

    /// <summary>
    /// ホストの停止の猶予のうち、ドレインの上限時間に上乗せする分。上限時間で手放す後片付け（適用済みの操作の記録が終わるのを待つ 10 秒、記録を打ち切ったときのロールバックと配送を FAILED にする補助の更新で 5 秒ずつ、所有の解放と work item の Release で合わせて 10 秒、続くセッションの終了で 10 秒まで）と、
    /// ほかのホストサービスの停止が収まる長さにする。
    /// </summary>
    private static readonly TimeSpan HostShutdownMarginOverDrain = TimeSpan.FromSeconds(50);

    /// <summary>worker hosted service を登録し、ホストの停止の猶予をドレインの上限時間に合わせる。</summary>
    /// <remarks>
    /// <para>
    /// <see cref="HostOptions.ShutdownTimeout"/> を、設定済みの値と「<see cref="WorkerRuntimeOptions.DrainTimeout"/> + 50 秒」の長い方にする。
    /// ホストはこの時間だけ Worker のドレインを待つ。既定（30 秒）のままだと、ドレインの途中でホストが待つのをやめる。
    /// </para>
    /// <para>
    /// 専用 Worker とプロセス内 Worker（<c>EnableInProcessWorker</c>）の両方がこのメソッドを通るので、どちらにも効く。
    /// プロセス内 Worker の構成では、Service API の停止もこの時間まで延びる。運用者が長い値を設定していれば、その値を残す（後設定で長い方を取る）。
    /// </para>
    /// </remarks>
    /// <param name="services">サービスコレクション。</param>
    /// <returns>呼び出しをつなげるための <paramref name="services"/>。</returns>
    public static IServiceCollection AddStateviaRuntimeWorkerHostedService(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.AddHostedService<ExecutionWorkItemWorkerHostedService>();
        services.AddOptions<HostOptions>()
            .PostConfigure<IOptions<WorkerRuntimeOptions>>(static (host, worker) =>
            {
                var required = worker.Value.DrainTimeout + HostShutdownMarginOverDrain;
                if (host.ShutdownTimeout < required)
                    host.ShutdownTimeout = required;
            });
        return services;
    }

    /// <summary>ランタイム設定をバインドし、起動時に検証する。</summary>
    /// <param name="services">サービスコレクション。</param>
    /// <param name="configuration">アプリケーション設定。</param>
    /// <returns>呼び出しをつなげるための <paramref name="services"/>。</returns>
    public static IServiceCollection AddStateviaRuntimeOptions(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<RuntimeOptions>()
            .Bind(configuration.GetSection(RuntimeOptions.SectionName))
            .Validate(
                static _ => true,
                "Statevia:Runtime must be bindable.")
            .ValidateOnStart();
        services.AddOptions<WorkerRuntimeOptions>()
            .Bind(configuration.GetSection(WorkerRuntimeOptions.SectionName))
            .Validate(
                static options => options.MaxConcurrency is >= WorkerRuntimeOptions.MinMaxConcurrency
                    and <= WorkerRuntimeOptions.MaxMaxConcurrency,
                "Statevia:Runtime:Worker:MaxConcurrency must be between 1 and 64.")
            .Validate(
                static options => options.CancelConcurrency is >= WorkerRuntimeOptions.MinCancelConcurrency
                    and <= WorkerRuntimeOptions.MaxCancelConcurrency,
                "Statevia:Runtime:Worker:CancelConcurrency must be between 1 and 8.")
            .Validate(
                static options => options.ActionParallelism is >= WorkerRuntimeOptions.MinActionParallelism
                    and <= WorkerRuntimeOptions.MaxActionParallelism,
                "Statevia:Runtime:Worker:ActionParallelism must be between 1 and 64.")
            .Validate(
                static options => options.NoProgressTimeout >= WorkerRuntimeOptions.MinNoProgressTimeout
                    && options.NoProgressTimeout <= WorkerRuntimeOptions.MaxNoProgressTimeout,
                "Statevia:Runtime:Worker:NoProgressTimeout must be between 00:00:30 and 1.00:00:00.")
            .Validate(
                static options => options.MaxAttempts is >= WorkerRuntimeOptions.MinMaxAttempts
                    and <= WorkerRuntimeOptions.MaxMaxAttempts,
                "Statevia:Runtime:Worker:MaxAttempts must be between 1 and 1000.")
            .Validate(
                static options => options.MaxConsecutiveRestores is >= WorkerRuntimeOptions.MinMaxConsecutiveRestores
                    and <= WorkerRuntimeOptions.MaxMaxConsecutiveRestores,
                "Statevia:Runtime:Worker:MaxConsecutiveRestores must be between 1 and 1000.")
            .Validate(
                static options => options.DrainTimeout >= WorkerRuntimeOptions.MinDrainTimeout
                    && options.DrainTimeout <= WorkerRuntimeOptions.MaxDrainTimeout,
                "Statevia:Runtime:Worker:DrainTimeout must be between 00:00:00 and 01:00:00.")
            .ValidateOnStart();
        services.AddOptions<ExecutionRestoreOptions>()
            .Configure<IOptions<WorkerRuntimeOptions>>(
                static (restore, worker) => restore.MaxConsecutiveRestores = worker.Value.MaxConsecutiveRestores);
        services.AddSingleton(ReadActionTimeout(configuration));
        return services;
    }

    /// <summary>Container 実行と同じ実効 Action タイムアウトを読む。ここでは検証しない。読めない値や窓の外の値で起動を止めるのは、同じキーを読む <see cref="AddStateviaTenantLimits"/> の起動時検証。</summary>
    private static EffectiveActionTimeoutSettings ReadActionTimeout(IConfiguration configuration)
    {
        var sandbox = configuration.GetSection("Statevia:ExecutionPolicy:Sandbox:TimeoutSeconds");
        int? sandboxSeconds = sandbox.Value is { Length: > 0 } text && int.TryParse(text, out var parsed)
            ? parsed
            : null;
        var docker = configuration.GetSection("Statevia:ExecutionPolicy:Sandbox:Docker:DefaultTimeoutSeconds");
        var dockerSeconds = docker.Value is { Length: > 0 } dockerText && int.TryParse(dockerText, out var dockerParsed)
            ? dockerParsed
            : EffectiveActionTimeoutSettings.DefaultDockerSeconds;
        return new EffectiveActionTimeoutSettings(sandboxSeconds, dockerSeconds);
    }
}
