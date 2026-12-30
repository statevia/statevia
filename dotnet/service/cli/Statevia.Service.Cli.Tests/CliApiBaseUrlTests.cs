using Statevia.Service.Cli.Infrastructure;
using Xunit;

namespace Statevia.Service.Cli.Tests;

/// <summary><c>api-base</c> の検証と、検証を使うサブコマンドのテスト。</summary>
public sealed class CliApiBaseUrlTests
{
    private const string MissingSchemeUrl = "localhost:8080";

    /// <summary>http と https の絶対 URL は、前後の空白を除いて受け付ける。</summary>
    /// <param name="value">入力値。</param>
    /// <param name="expected">解釈後の URL。</param>
    [Theory]
    [InlineData("http://localhost:8080", "http://localhost:8080/")]
    [InlineData("HTTPS://api.example.com", "https://api.example.com/")]
    [InlineData(" http://localhost:8080 ", "http://localhost:8080/")]
    public void TryParse_HttpOrHttps_ReturnsUri(string value, string expected)
    {
        // Act
        var parsed = CliApiBaseUrl.TryParse(value, out var uri);

        // Assert
        Assert.True(parsed);
        Assert.Equal(expected, uri?.AbsoluteUri);
    }

    /// <summary>スキームの付け忘れ、http / https 以外、相対 URL、空は断る。</summary>
    /// <param name="value">入力値。</param>
    [Theory]
    [InlineData(MissingSchemeUrl)]
    [InlineData("ftp://localhost:8080")]
    [InlineData("file:///tmp/api")]
    [InlineData("not-a-url")]
    [InlineData("")]
    [InlineData(null)]
    public void TryParse_NotHttpUrl_ReturnsFalse(string? value)
    {
        // Act
        var parsed = CliApiBaseUrl.TryParse(value, out var uri);

        // Assert
        Assert.False(parsed);
        Assert.Null(uri);
    }

    /// <summary>def / exec / auth login / config set は、http:// の付け忘れに正しい形を案内して 1 を返す。</summary>
    /// <param name="args">api-base にスキームの無い値を渡す引数。</param>
    [Theory]
    [InlineData("def", "list", "--tenant", "default", "--api-key", "test-api-key", "--api-base", MissingSchemeUrl)]
    [InlineData("exec", "list", "--tenant", "default", "--api-key", "test-api-key", "--api-base", MissingSchemeUrl)]
    [InlineData("auth", "login", "--tenant", "default", "--username", "ops", "--password", "test-password", "--api-base", MissingSchemeUrl)]
    [InlineData("config", "set", "api-base", MissingSchemeUrl)]
    public async Task Command_ApiBaseWithoutScheme_WritesFormatHintAndReturnsFailure(params string[] args)
    {
        // Arrange
        using var home = new CliIsolatedHome();

        // Act
        var (exitCode, _, stderr) = await CliCommandTestSupport.RunAsync(args);

        // Assert
        Assert.Equal(1, exitCode);
        Assert.Contains(CliApiBaseUrl.FormatHint, stderr, StringComparison.Ordinal);
    }
}
