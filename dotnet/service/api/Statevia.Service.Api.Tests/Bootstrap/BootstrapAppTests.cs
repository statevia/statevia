using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Statevia.Service.Api.Bootstrap;
using Statevia.Service.Api.Tests.Infrastructure;

namespace Statevia.Service.Api.Tests.Bootstrap;

/// <summary><see cref="BootstrapApp"/> の検証。</summary>
[Collection(ProcessEnvironmentCollectionDefinition.Name)]
public sealed class BootstrapAppTests : IDisposable
{
    private readonly TextWriter _originalOut;
    private readonly TextWriter _originalError;

    public BootstrapAppTests()
    {
        _originalOut = Console.Out;
        _originalError = Console.Error;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        BootstrapApp.ServiceProviderFactory = null;
        Console.SetOut(_originalOut);
        Console.SetError(_originalError);
    }

    /// <summary>引数なしはルートヘルプを表示して 0 を返す。</summary>
    [Fact]
    public async Task RunAsync_NoArgs_ReturnsZeroAndPrintsRootHelp()
    {
        // Arrange
        using var output = new StringWriter();
        Console.SetOut(output);

        // Act
        var exitCode = await BootstrapApp.RunAsync([]);

        // Assert
        Assert.Equal(0, exitCode);
        Assert.Contains("Statevia platform bootstrap CLI", output.ToString(), StringComparison.Ordinal);
    }

    /// <summary>未知コマンドは 1 を返す。</summary>
    [Fact]
    public async Task RunAsync_UnknownCommand_ReturnsOne()
    {
        // Arrange
        using var output = new StringWriter();
        Console.SetOut(output);
        Console.SetError(output);
        var previousDatabaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");
        Environment.SetEnvironmentVariable("DATABASE_URL", null);

        try
        {
            // Act
            var exitCode = await BootstrapApp.RunAsync(["unknown-cmd"]);

            // Assert
            Assert.Equal(1, exitCode);
            Assert.Contains("Unknown command", output.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DATABASE_URL", previousDatabaseUrl);
        }
    }

    /// <summary>create-tenant でテナントキー未指定は 1。</summary>
    [Fact]
    public async Task RunAsync_CreateTenant_MissingKey_ReturnsOne()
    {
        // Arrange
        using var output = new StringWriter();
        Console.SetOut(output);
        Console.SetError(output);
        using var database = new SqliteTestDatabase();
        BootstrapApp.ServiceProviderFactory = () =>
            BootstrapServiceRegistration.BuildProvider(database.Factory);

        // Act
        var exitCode = await BootstrapApp.RunAsync(["create-tenant"]);

        // Assert
        Assert.Equal(1, exitCode);
        Assert.Contains("create-tenant", output.ToString(), StringComparison.Ordinal);
    }

    /// <summary>create-tenant で新規テナントを作成できる。</summary>
    [Fact]
    public async Task RunAsync_CreateTenant_CreatesRow()
    {
        // Arrange
        using var output = new StringWriter();
        Console.SetOut(output);
        using var database = new SqliteTestDatabase();
        BootstrapApp.ServiceProviderFactory = () =>
            BootstrapServiceRegistration.BuildProvider(database.Factory);

        // Act
        var exitCode = await BootstrapApp.RunAsync([
            "create-tenant",
            "--tenant-key", "cli-acme",
            "--display-name", "CLI Acme"]);

        // Assert
        Assert.Equal(0, exitCode);
        Assert.Contains("Created tenant", output.ToString(), StringComparison.Ordinal);
        await using var db = database.Factory.CreateDbContext();
        Assert.True(await db.Tenants.IgnoreQueryFilters()
            .AnyAsync(t => t.TenantKey == "cli-acme"));
    }

    /// <summary>create-admin でパスワード未設定は 1。</summary>
    [Fact]
    public async Task RunAsync_CreateAdmin_MissingPassword_ReturnsOne()
    {
        // Arrange
        using var output = new StringWriter();
        Console.SetOut(output);
        Console.SetError(output);
        using var database = new SqliteTestDatabase();
        BootstrapApp.ServiceProviderFactory = () =>
            BootstrapServiceRegistration.BuildProvider(database.Factory);
        Environment.SetEnvironmentVariable("STATEVIA_BOOTSTRAP_PASSWORD", null);

        // Act
        var exitCode = await BootstrapApp.RunAsync([
            "create-admin",
            "--username", "admin"]);

        // Assert
        Assert.Equal(1, exitCode);
        Assert.Contains("STATEVIA_BOOTSTRAP_PASSWORD", output.ToString(), StringComparison.Ordinal);
    }

    /// <summary>create-admin で管理者を作成できる。</summary>
    [Fact]
    public async Task RunAsync_CreateAdmin_CreatesAdmin()
    {
        // Arrange
        using var output = new StringWriter();
        Console.SetOut(output);
        using var database = new SqliteTestDatabase();
        BootstrapApp.ServiceProviderFactory = () =>
            BootstrapServiceRegistration.BuildProvider(database.Factory);

        // Act
        var exitCode = await BootstrapApp.RunAsync([
            "create-admin",
            "--username", "cli-admin",
            "--password", "clitestpw1"]);

        // Assert
        Assert.Equal(0, exitCode);
        Assert.Contains("Created tenant admin", output.ToString(), StringComparison.Ordinal);
    }

    /// <summary>limit set は上書きを書き、テナント・キー・変更前・変更後を標準出力に出して 0 を返す。</summary>
    [Fact]
    public async Task RunAsync_LimitSet_WritesOverrideAndPrintsChange()
    {
        // Arrange
        using var output = new StringWriter();
        Console.SetOut(output);
        using var database = new SqliteTestDatabase();
        BootstrapApp.ServiceProviderFactory = () => BootstrapServiceRegistration.BuildProvider(database.Factory);

        // Act
        var exitCode = await BootstrapApp.RunAsync(["limit", "set", "--tenant-key", "default", "--key", "sandbox.cpu", "--value", "1.5"]);

        // Assert
        Assert.Equal(0, exitCode);
        Assert.Contains("Set tenant limit: tenantKey=default key=sandbox.cpu before=(none) after=1.5", OutputLines(output));
        await using var db = database.Factory.CreateDbContext();
        Assert.Equal(1.5m, Assert.Single(await db.TenantLimitOverrides.ToListAsync()).ValueNumeric);
    }

    /// <summary>limit set の値がコード窓の外なら、標準エラーに 1 文を出して 1 を返し、上書きを書かない。</summary>
    [Fact]
    public async Task RunAsync_LimitSet_OutsideWindow_ReturnsOneWithSingleErrorLine()
    {
        // Arrange
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        using var database = new SqliteTestDatabase();
        BootstrapApp.ServiceProviderFactory = () => BootstrapServiceRegistration.BuildProvider(database.Factory);

        // Act
        var exitCode = await BootstrapApp.RunAsync(["limit", "set", "--tenant-key", "default", "--key", "sandbox.timeoutSeconds", "--value", "5"]);

        // Assert
        Assert.Equal(1, exitCode);
        Assert.Contains("Error: Value for sandbox.timeoutSeconds must be between 10 and 3600.", OutputLines(error));
        Assert.DoesNotContain("tenant limit:", output.ToString(), StringComparison.Ordinal);
        await using var db = database.Factory.CreateDbContext();
        Assert.Empty(await db.TenantLimitOverrides.ToListAsync());
    }

    /// <summary>limit set の値が数値として読めなければ 1 を返す。</summary>
    [Fact]
    public async Task RunAsync_LimitSet_NonNumericValue_ReturnsOne()
    {
        // Arrange
        using var error = new StringWriter();
        Console.SetError(error);
        using var database = new SqliteTestDatabase();
        BootstrapApp.ServiceProviderFactory = () => BootstrapServiceRegistration.BuildProvider(database.Factory);

        // Act
        var exitCode = await BootstrapApp.RunAsync(["limit", "set", "--tenant-key", "default", "--key", "sandbox.cpu", "--value", "1,5"]);

        // Assert
        Assert.Equal(1, exitCode);
        Assert.Contains("Error: Value must be a number: 1,5", OutputLines(error));
    }

    /// <summary>limit unset は上書きが無くても成功し、変更前・変更後を出す。</summary>
    [Fact]
    public async Task RunAsync_LimitUnset_WhenNoOverride_ReturnsZero()
    {
        // Arrange
        using var output = new StringWriter();
        Console.SetOut(output);
        using var database = new SqliteTestDatabase();
        BootstrapApp.ServiceProviderFactory = () => BootstrapServiceRegistration.BuildProvider(database.Factory);

        // Act
        var exitCode = await BootstrapApp.RunAsync(["limit", "unset", "--tenant-key", "default", "--key", "sandbox.cpu"]);

        // Assert
        Assert.Equal(0, exitCode);
        Assert.Contains("Unset tenant limit: tenantKey=default key=sandbox.cpu before=(none) after=(none)", OutputLines(output));
    }

    /// <summary>limit list は上書きが無くても 8 キーを、値・出どころ・下限・天井つきで出す。</summary>
    [Fact]
    public async Task RunAsync_LimitList_PrintsAllKeys()
    {
        // Arrange
        using var output = new StringWriter();
        Console.SetOut(output);
        using var database = new SqliteTestDatabase();
        BootstrapApp.ServiceProviderFactory = () => BootstrapServiceRegistration.BuildProvider(database.Factory);

        // Act
        var exitCode = await BootstrapApp.RunAsync(["limit", "list", "--tenant-key", "default"]);

        // Assert
        Assert.Equal(0, exitCode);
        Assert.Equal(
            [
                $"Tenant limits: tenantKey=default tenantId={TestTenantIds.DefaultTenantId}",
                "  key=principal.grants.projects value=32 source=deployment-default minimum=1 ceiling=32",
                "  key=principal.grants.definitions value=128 source=deployment-default minimum=1 ceiling=128",
                "  key=sandbox.memoryMiB value=(runtime default) source=runtime-default minimum=64 ceiling=8192",
                "  key=sandbox.cpu value=(runtime default) source=runtime-default minimum=0.25 ceiling=8",
                "  key=sandbox.timeoutSeconds value=60 source=deployment-default minimum=10 ceiling=3600",
                "  key=tenant.projects value=200 source=deployment-default minimum=1 ceiling=1000",
                "  key=tenant.definitions value=2000 source=deployment-default minimum=1 ceiling=10000",
                "  key=tenant.schedules value=500 source=deployment-default minimum=1 ceiling=2000",
            ],
            OutputLines(output).Where(line => line.StartsWith("Tenant limits:", StringComparison.Ordinal) || line.StartsWith("  key=", StringComparison.Ordinal)));
    }

    /// <summary>デプロイ天井と既定が矛盾した設定では、limit は 1 を返して上書きを書かない。</summary>
    [Fact]
    public async Task RunAsync_Limit_WhenDeploymentConfigurationContradicts_ReturnsOne()
    {
        // Arrange
        using var error = new StringWriter();
        Console.SetError(error);
        using var database = new SqliteTestDatabase();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Statevia:ExecutionPolicy:LimitCeiling:TimeoutSeconds"] = "30"
        }).Build();
        BootstrapApp.ServiceProviderFactory = () => BootstrapServiceRegistration.BuildProvider(database.Factory, configuration);

        // Act
        var exitCode = await BootstrapApp.RunAsync(["limit", "set", "--tenant-key", "default", "--key", "sandbox.timeoutSeconds", "--value", "20"]);

        // Assert
        Assert.Equal(1, exitCode);
        Assert.Contains(
            "Statevia:ExecutionPolicy:Sandbox:Docker:DefaultTimeoutSeconds must not exceed Statevia:ExecutionPolicy:LimitCeiling:TimeoutSeconds.",
            error.ToString(),
            StringComparison.Ordinal);
        await using var db = database.Factory.CreateDbContext();
        Assert.Empty(await db.TenantLimitOverrides.ToListAsync());
    }

    /// <summary>limit の操作が無いときはヘルプを標準エラーに出して 1、--help のときは標準出力に出して 0 を返す。</summary>
    [Fact]
    public async Task RunAsync_Limit_HelpAndMissingAction()
    {
        // Arrange
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        using var database = new SqliteTestDatabase();
        BootstrapApp.ServiceProviderFactory = () => BootstrapServiceRegistration.BuildProvider(database.Factory);

        // Act
        var missingActionExitCode = await BootstrapApp.RunAsync(["limit"]);
        var helpExitCode = await BootstrapApp.RunAsync(["limit", "--help"]);

        // Assert
        Assert.Equal((1, 0), (missingActionExitCode, helpExitCode));
        Assert.Contains("limit <set|unset|list>", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("sandbox.timeoutSeconds", output.ToString(), StringComparison.Ordinal);
    }

    /// <summary>limit のオプションに値が無ければ、例外で落ちずに標準エラーへ 1 文を出して 1 を返す。</summary>
    [Fact]
    public async Task RunAsync_LimitSet_MissingOptionValue_ReturnsOne()
    {
        // Arrange
        using var error = new StringWriter();
        Console.SetError(error);
        using var database = new SqliteTestDatabase();
        BootstrapApp.ServiceProviderFactory = () => BootstrapServiceRegistration.BuildProvider(database.Factory);

        // Act
        var exitCode = await BootstrapApp.RunAsync(["limit", "set", "--tenant-key", "default", "--key", "sandbox.cpu", "--value"]);

        // Assert
        Assert.Equal(1, exitCode);
        Assert.Contains("Error: Missing value for --value.", OutputLines(error));
    }

    /// <summary>--help があっても未知の操作や引数が混ざっていれば、ヘルプを標準エラーに出して 1 を返す。</summary>
    /// <param name="args">limit より後ろの引数。</param>
    [Theory]
    [InlineData("bogus", "--help")]
    [InlineData("set", "--unknown", "--help")]
    public async Task RunAsync_Limit_HelpWithUnknownArgument_ReturnsOne(params string[] args)
    {
        // Arrange
        using var error = new StringWriter();
        Console.SetError(error);
        using var database = new SqliteTestDatabase();
        BootstrapApp.ServiceProviderFactory = () => BootstrapServiceRegistration.BuildProvider(database.Factory);

        // Act
        var exitCode = await BootstrapApp.RunAsync(["limit", .. args]);

        // Assert
        Assert.Equal(1, exitCode);
        Assert.Contains("limit <set|unset|list>", error.ToString(), StringComparison.Ordinal);
    }

    /// <summary>同じオプションを 2 回指定した limit は、どちらの値でも書かずに 1 を返す。</summary>
    [Fact]
    public async Task RunAsync_LimitSet_DuplicateOption_ReturnsOneWithoutWriting()
    {
        // Arrange
        using var error = new StringWriter();
        Console.SetError(error);
        using var database = new SqliteTestDatabase();
        BootstrapApp.ServiceProviderFactory = () => BootstrapServiceRegistration.BuildProvider(database.Factory);

        // Act
        var exitCode = await BootstrapApp.RunAsync(["limit", "set", "--tenant-key", "default", "--tenant-key", "t1", "--key", "sandbox.cpu", "--value", "1"]);

        // Assert
        Assert.Equal(1, exitCode);
        Assert.Contains("Error: --tenant-key is specified more than once.", OutputLines(error));
        await using var db = database.Factory.CreateDbContext();
        Assert.Empty(await db.TenantLimitOverrides.ToListAsync());
    }

    /// <summary>並列で動く別のテストのホストのログが Console に混ざるので、出力を行に分けて自分の行を探す。</summary>
    private static string[] OutputLines(StringWriter writer) =>
        writer.ToString().ReplaceLineEndings("\n").Split('\n');
}
