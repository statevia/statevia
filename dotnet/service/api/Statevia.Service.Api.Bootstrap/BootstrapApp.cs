using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Statevia.Core.Application.Contracts.Limits;
using Statevia.Infrastructure.Security;

namespace Statevia.Service.Api.Bootstrap;

/// <summary>ブートストラップ CLI エントリ。</summary>
internal static class BootstrapApp
{
    /// <summary>テスト専用。未設定時は <see cref="BootstrapServiceRegistration.BuildProvider(BootstrapGlobalCliOptions?)"/> を使用する。</summary>
    internal static Func<ServiceProvider>? ServiceProviderFactory { get; set; }

    /// <summary>引数を解釈してサブコマンドを実行する。</summary>
    /// <remarks>未知コマンドは接続文字列を解決せず、終了コード 1 を返す。</remarks>
    /// <param name="args">コマンドライン引数。</param>
    /// <returns>プロセスの終了コード。</returns>
    public static async Task<int> RunAsync(string[] args)
    {
        var (globalOptions, commandArgs) = BootstrapGlobalCliOptions.Parse(args);

        if (commandArgs.Length == 0)
        {
            await BootstrapHelp.WriteRootAsync(Console.Out).ConfigureAwait(false);
            return 0;
        }

        if (globalOptions.ShowRootHelp && commandArgs is ["-h"] or ["--help"])
        {
            await BootstrapHelp.WriteRootAsync(Console.Out).ConfigureAwait(false);
            return 0;
        }

        var command = commandArgs[0];
        var subcommandArgs = commandArgs[1..];

        if (command is "-h" or "--help")
        {
            await BootstrapHelp.WriteRootAsync(Console.Out).ConfigureAwait(false);
            return 0;
        }

        if (command is not ("create-tenant" or "create-admin" or "limit"))
            return await UnknownCommandAsync(command).ConfigureAwait(false);

        ServiceProvider provider;
        try
        {
            provider = ServiceProviderFactory?.Invoke()
                ?? BootstrapServiceRegistration.BuildProvider(globalOptions);
        }
        catch (Exception ex) when (ex is FileNotFoundException or ArgumentException)
        {
            await WriteBootstrapErrorAsync(ex).ConfigureAwait(false);
            return 1;
        }

        try
        {
            return command switch
            {
                "create-tenant" => await RunCreateTenantAsync(provider, subcommandArgs).ConfigureAwait(false),
                "create-admin" => await RunCreateAdminAsync(provider, subcommandArgs).ConfigureAwait(false),
                "limit" => await RunLimitAsync(provider, subcommandArgs).ConfigureAwait(false),
                _ => await UnknownCommandAsync(command).ConfigureAwait(false)
            };
        }
        finally
        {
            await provider.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<int> UnknownCommandAsync(string command)
    {
        await Console.Error.WriteLineAsync($"Unknown command: {command}").ConfigureAwait(false);
        await BootstrapHelp.WriteRootAsync(Console.Error).ConfigureAwait(false);
        return 1;
    }

    private static async Task<int> RunCreateTenantAsync(IServiceProvider provider, string[] args)
    {
        var options = CreateTenantCliOptions.Parse(args);
        if (options.ShowHelp)
        {
            var helpWriter = options.IsHelpOnly ? Console.Out : Console.Error;
            await BootstrapHelp.WriteCreateTenantAsync(helpWriter).ConfigureAwait(false);
            return options.IsHelpOnly ? 0 : 1;
        }

        var bootstrap = provider.GetRequiredService<TenantBootstrap>();
        try
        {
            var result = await bootstrap.CreateTenantAsync(
                options.TenantKey,
                options.DisplayName,
                options.SkipIfExists,
                CancellationToken.None).ConfigureAwait(false);

            if (result.Created)
            {
                await Console.Out.WriteLineAsync(
                    $"Created tenant: tenantKey={result.TenantKey} displayName={result.DisplayName}")
                    .ConfigureAwait(false);
                await Console.Out.WriteLineAsync($"  tenantId={result.TenantId}").ConfigureAwait(false);
            }
            else
            {
                await Console.Out.WriteLineAsync(
                    $"Skipped (already exists): tenantKey={result.TenantKey} tenantId={result.TenantId}")
                    .ConfigureAwait(false);
            }

            return 0;
        }
        catch (ArgumentException ex)
        {
            await WriteBootstrapErrorAsync(ex).ConfigureAwait(false);
            return 1;
        }
        catch (InvalidOperationException ex)
        {
            await WriteBootstrapErrorAsync(ex).ConfigureAwait(false);
            return 1;
        }
        catch (DbUpdateException ex)
        {
            await WriteBootstrapErrorAsync(ex).ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task<int> RunCreateAdminAsync(IServiceProvider provider, string[] args)
    {
        var options = CreateAdminCliOptions.Parse(args);
        if (options.ShowHelp)
        {
            var helpWriter = options.IsHelpOnly ? Console.Out : Console.Error;
            await BootstrapHelp.WriteCreateAdminAsync(helpWriter).ConfigureAwait(false);
            return options.IsHelpOnly ? 0 : 1;
        }

        var password = options.Password ?? Environment.GetEnvironmentVariable("STATEVIA_BOOTSTRAP_PASSWORD");
        if (string.IsNullOrWhiteSpace(password))
        {
            await Console.Error.WriteLineAsync("Error: set --password or STATEVIA_BOOTSTRAP_PASSWORD.")
                .ConfigureAwait(false);
            await BootstrapHelp.WriteCreateAdminAsync(Console.Error).ConfigureAwait(false);
            return 1;
        }

        var bootstrap = provider.GetRequiredService<TenantAdminBootstrap>();
        try
        {
            var result = await bootstrap.CreateTenantAdminAsync(
                options.TenantKey,
                options.Username,
                password,
                options.DisplayName,
                options.SkipIfExists,
                email: null,
                CancellationToken.None).ConfigureAwait(false);

            if (result.Created)
            {
                await Console.Out.WriteLineAsync(
                    $"Created tenant admin: tenantKey={result.TenantKey} username={result.Username}")
                    .ConfigureAwait(false);
                await Console.Out.WriteLineAsync($"  tenantId={result.TenantId}").ConfigureAwait(false);
                await Console.Out.WriteLineAsync($"  userId={result.UserId}").ConfigureAwait(false);
                await Console.Out.WriteLineAsync($"  principalId={result.PrincipalId}").ConfigureAwait(false);
            }
            else
            {
                await Console.Out.WriteLineAsync(
                    $"Skipped (already exists): tenantKey={result.TenantKey} username={result.Username} principalId={result.PrincipalId}")
                    .ConfigureAwait(false);
            }

            return 0;
        }
        catch (ArgumentException ex)
        {
            await WriteBootstrapErrorAsync(ex).ConfigureAwait(false);
            return 1;
        }
        catch (InvalidOperationException ex)
        {
            await WriteBootstrapErrorAsync(ex).ConfigureAwait(false);
            return 1;
        }
        catch (DbUpdateException ex)
        {
            await WriteBootstrapErrorAsync(ex).ConfigureAwait(false);
            return 1;
        }
    }

    /// <summary>
    /// <c>limit set</c> / <c>limit unset</c> / <c>limit list</c> を実行する。失敗は終了コード 1 と標準エラーの 1 文で、上書きは変えない。
    /// </summary>
    /// <remarks>変更したときは、テナント・キー・変更前・変更後を標準出力に出す。接続文字列は出さない。</remarks>
    private static async Task<int> RunLimitAsync(IServiceProvider provider, string[] args)
    {
        LimitCliOptions options;
        try
        {
            options = LimitCliOptions.Parse(args);
        }
        catch (ArgumentException ex)
        {
            await WriteBootstrapErrorAsync(ex).ConfigureAwait(false);
            return 1;
        }

        if (options.ShowHelp)
        {
            var helpWriter = options.IsHelpOnly ? Console.Out : Console.Error;
            await BootstrapHelp.WriteLimitAsync(helpWriter).ConfigureAwait(false);
            return options.IsHelpOnly ? 0 : 1;
        }

        try
        {
            var bootstrap = provider.GetRequiredService<TenantLimitBootstrap>();
            switch (options)
            {
                case { Action: LimitCliAction.Set, Value: null }:
                    await Console.Error.WriteLineAsync($"Error: Value must be a number: {options.RawValue}").ConfigureAwait(false);
                    return 1;
                case { Action: LimitCliAction.Set, Value: { } value }:
                    var set = await bootstrap.SetAsync(options.TenantKey, options.KeyName, value, CancellationToken.None).ConfigureAwait(false);
                    await WriteLimitChangeAsync("Set", set).ConfigureAwait(false);
                    return 0;
                case { Action: LimitCliAction.Unset }:
                    var unset = await bootstrap.UnsetAsync(options.TenantKey, options.KeyName, CancellationToken.None).ConfigureAwait(false);
                    await WriteLimitChangeAsync("Unset", unset).ConfigureAwait(false);
                    return 0;
                case { Action: LimitCliAction.List }:
                    var list = await bootstrap.ListAsync(options.TenantKey, CancellationToken.None).ConfigureAwait(false);
                    await WriteLimitListAsync(list).ConfigureAwait(false);
                    return 0;
                default:
                    throw new InvalidOperationException($"Unhandled limit action: {options.Action}.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DbUpdateException or OptionsValidationException)
        {
            await WriteBootstrapErrorAsync(ex).ConfigureAwait(false);
            return 1;
        }
    }

    private static Task WriteLimitChangeAsync(string verb, TenantLimitChangeResult result) =>
        Console.Out.WriteLineAsync(
            $"{verb} tenant limit: tenantKey={result.TenantKey} key={result.Key.Name} before={FormatOverride(result.Before)} after={FormatOverride(result.After)}");

    private static async Task WriteLimitListAsync(TenantLimitListResult result)
    {
        await Console.Out.WriteLineAsync($"Tenant limits: tenantKey={result.TenantKey} tenantId={result.TenantId}").ConfigureAwait(false);
        foreach (var resolution in result.Resolutions)
        {
            await Console.Out.WriteLineAsync(
                $"  key={resolution.Key.Name} value={FormatValue(resolution.Value)} source={FormatSource(resolution.Source)} minimum={FormatNumber(resolution.Minimum)} ceiling={FormatNumber(resolution.Ceiling)}")
                .ConfigureAwait(false);
        }
    }

    /// <summary>上書きの値。無ければ <c>(none)</c>。</summary>
    private static string FormatOverride(decimal? value) => value is { } number ? FormatNumber(number) : "(none)";

    /// <summary>実効値。ランタイム既定（値を渡さない）は <c>(runtime default)</c>。</summary>
    private static string FormatValue(decimal? value) => value is { } number ? FormatNumber(number) : "(runtime default)";

    /// <summary>DB の <c>numeric(10,2)</c> から来る末尾の 0 を落とし、カルチャに左右されない形で出す。</summary>
    private static string FormatNumber(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string FormatSource(TenantLimitValueSource source) => source switch
    {
        TenantLimitValueSource.Override => "override",
        TenantLimitValueSource.DeploymentDefault => "deployment-default",
        TenantLimitValueSource.RuntimeDefault => "runtime-default",
        _ => throw new InvalidOperationException($"Unhandled limit source: {source}."),
    };

    private static Task WriteBootstrapErrorAsync(Exception ex) =>
        Console.Error.WriteLineAsync($"Error: {ex.Message}");
}
