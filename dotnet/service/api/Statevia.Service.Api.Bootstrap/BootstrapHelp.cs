using Statevia.Core.Application.Contracts.Limits;

namespace Statevia.Service.Api.Bootstrap;

/// <summary>CLI ヘルプ出力。</summary>
internal static class BootstrapHelp
{
    /// <summary>ルートヘルプ。</summary>
    /// <param name="writer">ヘルプを書き出す先。</param>
    /// <returns>書き終えると完了するタスク。</returns>
    public static Task WriteRootAsync(TextWriter writer) =>
        writer.WriteLineAsync(
            """
            Statevia platform bootstrap CLI

            Usage:
              dotnet run --project service/api/Statevia.Service.Api.Bootstrap -- [options] <command> [command options]

            Global options (before command):
              --database-url <url>       PostgreSQL URL or Npgsql connection string (overrides DATABASE_URL)
              --connection-string <cs>   Alias for --database-url
              --config <path>            Additional JSON settings (e.g. service/api/Statevia.Service.Api/appsettings.json)
              -h, --help                 Show help

            Commands:
              create-tenant   Create a tenants row (tenant_key is immutable)
              create-admin    Create tenant admin (Principal + User + user_principals)
              limit           Set, unset or list tenant limit overrides

            Configuration (lowest to highest priority):
              ./appsettings.json, ./appsettings.Development.json (optional, current directory)
              --config file
              environment variables (ConnectionStrings__DefaultConnection, DATABASE_URL)
              --database-url / --connection-string

            Run '<command> --help' for command options.
            """);

    /// <summary>create-tenant ヘルプ。</summary>
    /// <param name="writer">ヘルプを書き出す先。</param>
    /// <returns>書き終えると完了するタスク。</returns>
    public static Task WriteCreateTenantAsync(TextWriter writer) =>
        writer.WriteLineAsync(
            """
            Usage: ... [global options] create-tenant [options]

            Global options: --database-url, --connection-string, --config

            Options:
              --tenant-key <key>      Tenant key (required). lowercase, digits, hyphens, dots
              --display-name <name>   Display name (default: tenant-key)
              --skip-if-exists        No-op when tenant_key already exists
              -h, --help              Show help
            """);

    /// <summary>limit ヘルプ。キーの一覧はカタログから出す。</summary>
    /// <param name="writer">ヘルプを書き出す先。</param>
    /// <returns>書き終えると完了するタスク。</returns>
    public static Task WriteLimitAsync(TextWriter writer) =>
        writer.WriteLineAsync(
            $"""
            Usage: ... [global options] limit <set|unset|list> [options]

            Global options: --database-url, --connection-string, --config
              Use the same settings as Service API / Worker / Scheduler (--config) so that
              deployment defaults and ceilings (Statevia:ExecutionPolicy:Sandbox, :LimitCeiling) match.

            Actions:
              set     Set a tenant override. Rejected unless the value fits the key type,
                      the code window and the deployment ceiling
              unset   Remove a tenant override (succeeds when there is none)
              list    Show effective value, source, minimum and ceiling of every key

            Options:
              --tenant-key <key>   Tenant key (required)
              --key <name>         Limit key (set, unset)
              --value <number>     Override value (set). Use '.' as the decimal point
              -h, --help           Show help

            Keys:
              {string.Join(Environment.NewLine + "  ", TenantLimitCatalog.All.Select(key => key.Name))}
            """);

    /// <summary>create-admin ヘルプ。</summary>
    /// <param name="writer">ヘルプを書き出す先。</param>
    /// <returns>書き終えると完了するタスク。</returns>
    public static Task WriteCreateAdminAsync(TextWriter writer) =>
        writer.WriteLineAsync(
            """
            Usage: ... [global options] create-admin [options]

            Global options: --database-url, --connection-string, --config

            Options:
              --tenant-key <key>      Tenant key (required)
              --username <name>       Admin username (required, 1-64, start/end alphanumeric)
              --password <plain>      Password, 8-128 chars, no whitespace (prefer STATEVIA_BOOTSTRAP_PASSWORD)
              --display-name <name>   Principal display name (default: username)
              --skip-if-exists        No-op when login-ready user already exists
              -h, --help              Show help

            Environment:
              STATEVIA_BOOTSTRAP_PASSWORD   Plain password if --password omitted
            """);
}
