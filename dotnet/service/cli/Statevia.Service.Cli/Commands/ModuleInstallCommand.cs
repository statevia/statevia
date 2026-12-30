using Statevia.Infrastructure.Modules;
using Statevia.Service.Cli.Infrastructure;
using System.CommandLine;

namespace Statevia.Service.Cli.Commands;

/// <summary><c>statevia module install</c> サブコマンド。</summary>
/// <remarks>
/// zip を展開したあと、<c>POST /internal/modules/reload</c> を呼ぶ。reload は、リモートの取得元の取得がすべて終わってから
/// 応答するので、応答は <see cref="ReloadTimeout"/> まで待つ。時間切れと接続の失敗は、案内を標準エラーに出して終了コード 1 にする。
/// </remarks>
public static class ModuleInstallCommand
{
    /// <summary>reload の応答を待つ時間の上限（1 時間）。</summary>
    /// <remarks>
    /// <para>
    /// 下限の理由: サーバーはリモートの取得元の artifact を 1 件ずつ順に取得し、1 件ごとに 5 分で打ち切る。最長で件数 × 5 分かかり、
    /// 先に切断すると reload 全体が止まって、取得済みの Module も登録されない。件数は CLI から分からないので、
    /// 12 件が続けて期限まで止まっても足りる長さにする。
    /// </para>
    /// <para>上限の理由: 応答が返らないときに、CI のジョブなどを無期限に止めない。</para>
    /// </remarks>
    internal static readonly TimeSpan ReloadTimeout = TimeSpan.FromHours(1);

    /// <summary>reload で API への接続の確立を待つ時間の上限（30 秒）。</summary>
    /// <remarks>
    /// 届かない API を <see cref="ReloadTimeout"/> まで待たないように、応答の待ち時間と分ける。
    /// 長さは、ほかのサブコマンドの <see cref="CliApiClient.TimeoutSeconds"/> に合わせる。
    /// </remarks>
    private static readonly TimeSpan ReloadConnectTimeout = TimeSpan.FromSeconds(CliApiClient.TimeoutSeconds);

    /// <summary>コマンド定義を生成する。</summary>
    /// <returns><c>module install</c> の <see cref="Command"/>。</returns>
    public static Command Create()
    {
        var zipArgument = new Argument<FileInfo>("zip-file", "Action Module zip archive");
        var modulesPathOption = new Option<string?>(
            aliases: ["--modules-path", "-m"],
            description: "Modules root (default: STATEVIA_MODULES_PATH or ./modules)");
        var apiBaseOption = new Option<string?>(
            aliases: ["--api-base", "-a"],
            description: "Service API base URL for optional reload (e.g. http://localhost:8080)");
        var apiKeyOption = new Option<string?>(
            aliases: ["--api-key"],
            description: "API key for reload (X-Api-Key). Overrides STATEVIA_API_KEY");
        var tenantKeyOption = new Option<string?>(
            aliases: ["--tenant", "-t"],
            description: "Tenant key. Falls back to STATEVIA_TENANT or home config. Installs under {modulesRoot}/{tenantKey}/ and sets X-Tenant-Id on reload");
        var skipReloadOption = new Option<bool>(
            aliases: ["--skip-reload"],
            description: "Skip POST /internal/modules/reload after install");

        var command = new Command("module", "Action Module utilities");
        var install = new Command("install", "Install an Action Module zip into a tenant modules directory")
        {
            zipArgument,
            modulesPathOption,
            apiBaseOption,
            apiKeyOption,
            tenantKeyOption,
            skipReloadOption,
        };
        install.SetHandler(
            InstallAsync,
            zipArgument,
            modulesPathOption,
            apiBaseOption,
            apiKeyOption,
            tenantKeyOption,
            skipReloadOption);
        command.AddCommand(install);
        return command;
    }

    private static async Task<int> InstallAsync(
        FileInfo zipFile,
        string? modulesPath,
        string? apiBase,
        string? apiKey,
        string? tenantKey,
        bool skipReload)
    {
        if (!zipFile.Exists)
        {
            await Console.Error.WriteLineAsync($"File not found: {zipFile.FullName}").ConfigureAwait(false);
            return 1;
        }

        string resolvedModulesPath;
        string resolvedApiBase;
        string resolvedTenantKey;
        try
        {
            var resolver = new CliSettingsResolver();
            resolvedModulesPath = resolver.ResolveModulesPath(modulesPath) ?? string.Empty;
            resolvedApiBase = resolver.ResolveApiBase(apiBase) ?? string.Empty;
            resolvedTenantKey = resolver.ResolveTenant(tenantKey) ?? string.Empty;
        }
        catch (CliHomeFileException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return 1;
        }

        if (string.IsNullOrWhiteSpace(resolvedTenantKey))
        {
            await Console.Error.WriteLineAsync(
                    "--tenant is required (or STATEVIA_TENANT / home config tenant).")
                .ConfigureAwait(false);
            return 1;
        }

        string normalizedTenantKey;
        string tenantModulesRoot;
        try
        {
            normalizedTenantKey = TenantModulePath.NormalizeTenantKey(resolvedTenantKey);
            var contentRoot = Directory.GetCurrentDirectory();
            var modulesRoot = string.IsNullOrWhiteSpace(resolvedModulesPath)
                ? ModulePathResolver.Resolve(
                    contentRoot,
                    environmentPath: null,
                    configurationPath: null)
                : ModulePathResolver.Resolve(
                    contentRoot,
                    environmentPath: null,
                    configurationPath: resolvedModulesPath);
            tenantModulesRoot = TenantModulePath.ResolveTenantModulesRoot(modulesRoot, normalizedTenantKey);
        }
        catch (ArgumentException ex)
        {
            await Console.Error.WriteLineAsync($"Invalid --tenant: {ex.Message}").ConfigureAwait(false);
            return 1;
        }

        // 展開は既存の Module を置き換えるので、reload で使う URL の誤りは展開の前に断る。
        Uri? reloadApiBaseUri = null;
        if (!skipReload
            && !string.IsNullOrWhiteSpace(resolvedApiBase)
            && !CliApiBaseUrl.TryParse(resolvedApiBase, out reloadApiBaseUri))
        {
            await Console.Error.WriteLineAsync(CliApiBaseUrl.InvalidMessage).ConfigureAwait(false);
            return 1;
        }

        try
        {
            var installedDirectory = ModuleZipInstaller.Install(zipFile.FullName, tenantModulesRoot);
            await Console.Out.WriteLineAsync(
                    $"Installed module for tenant '{normalizedTenantKey}' to: {installedDirectory}")
                .ConfigureAwait(false);

            if (skipReload)
            {
                return 0;
            }

            if (reloadApiBaseUri is null)
            {
                await Console.Out.WriteLineAsync(
                        "Reload skipped: specify --api-base to call POST /internal/modules/reload.")
                    .ConfigureAwait(false);
                return 0;
            }

            return await ReloadModulesAsync(reloadApiBaseUri, apiKey, normalizedTenantKey, ReloadTimeout)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            await Console.Error.WriteLineAsync($"Install failed: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    /// <summary>reload を要求し、応答を待って結果を出力する。</summary>
    /// <param name="apiBaseUri">検証済みの Service API の基底 URL。</param>
    /// <param name="apiKey"><c>--api-key</c> の値。未指定なら保存済みの認証を使う。</param>
    /// <param name="tenantKey"><c>X-Tenant-Id</c> に載せる正規化済みのテナントキー。</param>
    /// <param name="timeout">応答を待つ時間の上限。コマンドは <see cref="ReloadTimeout"/> を渡し、テストだけが短くする。</param>
    /// <returns>2xx なら 0。それ以外（認証の解決の失敗、接続の失敗、時間切れ、2xx 以外）は 1。</returns>
    internal static async Task<int> ReloadModulesAsync(
        Uri apiBaseUri,
        string? apiKey,
        string tenantKey,
        TimeSpan timeout)
    {
        var store = new CliCredentialsStore();
        CliApiAuth? auth;
        try
        {
            auth = CliApiAuthentication.Resolve(apiKey, store, out var error);
            if (auth is null)
            {
                await Console.Error.WriteLineAsync(error ?? "Reload authentication failed.")
                    .ConfigureAwait(false);
                return 1;
            }
        }
        catch (CliHomeFileException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return 1;
        }

        var reloadUri = new Uri(apiBaseUri, "internal/modules/reload");
        using var handler = new SocketsHttpHandler { ConnectTimeout = ReloadConnectTimeout };
        using var client = new HttpClient(handler) { Timeout = timeout };
        CliApiAuthentication.Apply(client, auth);
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantKey);

        try
        {
            using var response = await client.PostAsync(reloadUri, content: null).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return await WriteReloadFailureAsync(
                        tenantKey,
                        $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}.")
                    .ConfigureAwait(false);
            }

            await Console.Out.WriteLineAsync(
                    $"Module reload requested successfully for tenant '{tenantKey}' (HTTP {(int)response.StatusCode}).")
                .ConfigureAwait(false);
            return 0;
        }
        catch (TaskCanceledException)
        {
            // 呼び出し側からはキャンセルしないので、接続か応答の時間切れだけを表す。
            // 接続の時間切れでは例外のメッセージが「キャンセルされた」だけになるので、期限の値を自分で示す。
            return await WriteReloadFailureAsync(
                    tenantKey,
                    $"timed out (connect limit: {ReloadConnectTimeout.TotalSeconds:0.###}s, " +
                    $"response limit: {timeout.TotalSeconds:0.###}s).")
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            return await WriteReloadFailureAsync(tenantKey, $"{ex.Message.TrimEnd('.')}.").ConfigureAwait(false);
        }
    }

    private static async Task<int> WriteReloadFailureAsync(string tenantKey, string reason)
    {
        await Console.Error.WriteLineAsync(
                $"Reload failed for tenant '{tenantKey}': {reason} " +
                "Module files may already be installed; retry reload or use --skip-reload.")
            .ConfigureAwait(false);
        return 1;
    }
}
