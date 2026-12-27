using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Statevia.Core.Application.Contracts.Validation;
using Statevia.Core.Engine.Definition;
using Statevia.Core.Engine.Definition.Validation;
using Statevia.Infrastructure.Persistence;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Statevia.Service.Api.Tests.Hosting;

/// <summary><c>POST /v1/definitions/validate</c> の HTTP 契約。</summary>
public sealed class DefinitionsValidateApiIntegrationTests : IClassFixture<SecurityIntegrationWebApplicationFactory>
{
    private const string StatesYaml =
        """
        workflow:
          name: states-validate
        states:
          start:
            on:
              Completed:
                end: true
        """;

    private const string NodesYaml =
        """
        version: 1
        workflow:
          name: Minimal
        nodes:
          - name: start
            type: start
            next: endNode
          - name: endNode
            type: end
        """;

    private readonly SecurityIntegrationWebApplicationFactory _factory;

    /// <summary>新しいインスタンスを初期化する。</summary>
    /// <param name="factory">セキュリティ統合テスト用ファクトリ。</param>
    public DefinitionsValidateApiIntegrationTests(SecurityIntegrationWebApplicationFactory factory) =>
        _factory = factory;

    /// <summary>合法な states YAML は 200 で、definitions 行は増えない。</summary>
    [Fact]
    public async Task PostValidate_StatesYaml_ReturnsOkWithoutPersisting()
    {
        // Arrange
        var before = await CountDefinitionsAsync();
        using var client = await CreateWriterClientAsync("validate-states@example.com");

        // Act
        using var response = await client.PostAsJsonAsync(
            new Uri("/v1/definitions/validate", UriKind.Relative),
            new { yaml = StatesYaml });

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(document.RootElement.GetProperty("valid").GetBoolean());
        Assert.Equal("states-validate", document.RootElement.GetProperty("name").GetString());
        Assert.False(document.RootElement.TryGetProperty("compiledJson", out _));
        Assert.Equal(before, await CountDefinitionsAsync());
        Assert.Equal(0, await CountDefinitionVersionsAsync());
    }

    /// <summary>合法な nodes YAML は create と同じロード戦略で 200 になる。</summary>
    [Fact]
    public async Task PostValidate_NodesYaml_ReturnsOk()
    {
        // Arrange
        using var client = await CreateWriterClientAsync("validate-nodes@example.com");

        // Act
        using var response = await client.PostAsJsonAsync(
            new Uri("/v1/definitions/validate", UriKind.Relative),
            new { yaml = NodesYaml });

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(document.RootElement.GetProperty("valid").GetBoolean());
        Assert.Equal("Minimal", document.RootElement.GetProperty("name").GetString());
    }

    /// <summary>不正 YAML は 422 VALIDATION_ERROR になる。</summary>
    [Fact]
    public async Task PostValidate_InvalidYaml_ReturnsValidationError()
    {
        // Arrange
        using var client = await CreateWriterClientAsync("validate-invalid@example.com");

        // Act
        using var response = await client.PostAsJsonAsync(
            new Uri("/v1/definitions/validate", UriKind.Relative),
            new { yaml = "::::not-yaml::::" });

        // Assert
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            "VALIDATION_ERROR",
            document.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(0, await CountDefinitionsAsync());
    }

    /// <summary>yaml が UTF-8 上限を超えると、ボディ上限内でも 422 VALIDATION_ERROR（field=yaml）になる。</summary>
    [Fact]
    public async Task PostValidate_YamlExceedsMaxBytes_ReturnsValidationError()
    {
        // Arrange
        using var client = await CreateWriterClientAsync("validate-yaml-too-large@example.com");
        var yaml = new string('a', DefinitionYamlConstraints.MaxUtf8Bytes + 1);

        // Act
        using var response = await client.PostAsJsonAsync(
            new Uri("/v1/definitions/validate", UriKind.Relative),
            new { yaml });

        // Assert
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        Assert.Equal(
            "VALIDATION_ERROR",
            document.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains(DefinitionYamlConstraints.TooLargeErrorMessage, body, StringComparison.Ordinal);
    }

    /// <summary>サイズ上限内でもネストが深すぎる yaml は 422 VALIDATION_ERROR になる。</summary>
    [Fact]
    public async Task PostValidate_YamlNestingTooDeep_ReturnsValidationError()
    {
        // Arrange
        using var client = await CreateWriterClientAsync("validate-yaml-too-deep@example.com");
        const int depth = 5000;
        var yaml = $"x: {new string('[', depth)}{new string(']', depth)}";

        // Act
        using var response = await client.PostAsJsonAsync(
            new Uri("/v1/definitions/validate", UriKind.Relative),
            new { yaml });

        // Assert
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            "VALIDATION_ERROR",
            document.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    /// <summary>ネストが上限ちょうどの input を持つ定義は、コンパイル結果の JSON まで作れて 200 になる。</summary>
    [Fact]
    public async Task PostValidate_YamlNestingAtLimit_ReturnsOk()
    {
        // Arrange
        using var client = await CreateWriterClientAsync("validate-yaml-depth-limit@example.com");
        const int depthAboveArrays = 4;
        const int arrays = DefinitionYamlDeserializer.MaxNestingDepth - depthAboveArrays;
        var input = $"    input: {{x: {new string('[', arrays)}{new string(']', arrays)}}}\n    on:";
        var yaml = StatesYaml.Replace("    on:", input, StringComparison.Ordinal);

        // Act
        using var response = await client.PostAsJsonAsync(
            new Uri("/v1/definitions/validate", UriKind.Relative),
            new { yaml });

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>自分自身を指すエイリアスを含む yaml は、プロセスを落とさず 422 VALIDATION_ERROR になる。</summary>
    [Fact]
    public async Task PostValidate_YamlWithSelfReferencingAlias_ReturnsValidationError()
    {
        // Arrange
        using var client = await CreateWriterClientAsync("validate-yaml-alias@example.com");
        var yaml = StatesYaml.Replace("    on:", "    input: &a {k: *a}\n    on:", StringComparison.Ordinal);

        // Act
        using var response = await client.PostAsJsonAsync(
            new Uri("/v1/definitions/validate", UriKind.Relative),
            new { yaml });

        // Assert
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        Assert.Equal(
            "VALIDATION_ERROR",
            document.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("aliases are not supported", body, StringComparison.Ordinal);
    }

    /// <summary>input の論理キーが長すぎる yaml は 422 VALIDATION_ERROR になり、応答にキーの全文を載せない。</summary>
    [Fact]
    public async Task PostValidate_YamlWithOversizedInputKey_ReturnsValidationErrorWithoutFullKey()
    {
        // Arrange
        using var client = await CreateWriterClientAsync("validate-yaml-input-key@example.com");
        var key = new string('k', 120_000);
        var children = string.Join(", ", Enumerable.Range(0, 2_000).Select(index => $"c{index}: x"));
        var yaml = StatesYaml.Replace("    on:", $"    input: {{? {key} : {{{children}}}}}\n    on:", StringComparison.Ordinal);

        // Act
        using var response = await client.PostAsJsonAsync(
            new Uri("/v1/definitions/validate", UriKind.Relative),
            new { yaml });

        // Assert
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        Assert.Equal(
            "VALIDATION_ERROR",
            document.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("is too long (maximum length is 256 characters)", body, StringComparison.Ordinal);
        Assert.InRange(body.Length, 0, 1_000);
    }

    /// <summary>長い状態名と未知の input キーを大量に持つ yaml は、小さい 422 になる。</summary>
    [Fact]
    public async Task PostValidate_OversizedStateNameWithManyUnknownInputs_ReturnsSmallValidationError()
    {
        // Arrange
        using var client = await CreateWriterClientAsync("validate-yaml-state-name@example.com");
        var yaml = SleepYaml(new string('s', 100_000), unknownKeyCount: 5_000);

        // Act
        using var response = await client.PostAsJsonAsync(
            new Uri("/v1/definitions/validate", UriKind.Relative),
            new { yaml });

        // Assert
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("is too long (maximum length is 256 characters)", body, StringComparison.Ordinal);
        Assert.InRange(body.Length, 0, 1_000);
    }

    /// <summary>未知の input キーが上限を超えると、上限の件数と、打ち切りを知らせる 1 件を返す。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(60)]
    public async Task PostValidate_ManyUnknownInputs_ReturnsLimitedDetailsWithNotice(int stateCount)
    {
        // Arrange
        using var client = await CreateWriterClientAsync($"validate-yaml-many-errors-{stateCount}@example.com");
        var yaml = SleepYaml(
            new string('s', IdentifierConstraints.StateNameMaxLength - 2),
            unknownKeyCount: 5_000 / stateCount,
            stateCount);

        // Act
        using var response = await client.PostAsJsonAsync(
            new Uri("/v1/definitions/validate", UriKind.Relative),
            new { yaml });

        // Assert
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        var details = document.RootElement.GetProperty("error").GetProperty("details");
        Assert.Equal(DefinitionValidator.MaxIssues + 1, details.GetArrayLength());
        Assert.StartsWith("$.input.k", details[0].GetProperty("jsonPath").GetString(), StringComparison.Ordinal);
        var notice = details[DefinitionValidator.MaxIssues];
        Assert.Equal("Validation.TooManyErrors", notice.GetProperty("code").GetString());
        Assert.Equal("yaml", notice.GetProperty("field").GetString());
        Assert.InRange(body.Length, 0, 100_000);
    }

    /// <summary>上限ちょうどの長さの状態名は通る。</summary>
    [Fact]
    public async Task PostValidate_StateNameAtLimit_ReturnsOk()
    {
        // Arrange
        using var client = await CreateWriterClientAsync("validate-yaml-state-name-limit@example.com");
        var yaml = StatesYaml.Replace(
            "  start:",
            $"  ? {new string('s', IdentifierConstraints.StateNameMaxLength)}\n  :",
            StringComparison.Ordinal);

        // Act
        using var response = await client.PostAsJsonAsync(
            new Uri("/v1/definitions/validate", UriKind.Relative),
            new { yaml });

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>nodes 形式のノード名も、上限ちょうどは通り、1 文字超えると 422 になる。</summary>
    [Theory]
    [InlineData(IdentifierConstraints.StateNameMaxLength, HttpStatusCode.OK)]
    [InlineData(IdentifierConstraints.StateNameMaxLength + 1, HttpStatusCode.UnprocessableEntity)]
    public async Task PostValidate_NodeNameLength_IsLimited(int length, HttpStatusCode expected)
    {
        // Arrange
        using var client = await CreateWriterClientAsync($"validate-yaml-node-name-{length}@example.com");
        var yaml = NodesYaml.Replace("endNode", new string('n', length), StringComparison.Ordinal);

        // Act
        using var response = await client.PostAsJsonAsync(
            new Uri("/v1/definitions/validate", UriKind.Relative),
            new { yaml });

        // Assert
        Assert.Equal(expected, response.StatusCode);
    }

    /// <summary>sleep の状態を直列に並べ、各状態の input に schema に無い短いキーを並べた定義。</summary>
    private static string SleepYaml(string statePrefix, int unknownKeyCount, int stateCount = 1)
    {
        var input = string.Join(", ", Enumerable.Range(0, unknownKeyCount).Select(index => $"k{index}: x"));
        var states = Enumerable.Range(0, stateCount).Select(index =>
        {
            var transition = index + 1 < stateCount ? $"next: {statePrefix}{index + 1:00}" : "end: true";
            return $$"""
                  ? {{statePrefix}}{{index:00}}
                  : action: statevia.action.builtin.execution.sleep
                    input: { {{input}} }
                    on: { Completed: { {{transition}} } }
                """;
        });
        return $"workflow:\n  name: many-errors\nstates:\n{string.Join("\n", states)}\n";
    }

    /// <summary>input のドットキーが深すぎる yaml は、長さが上限内でも 422 VALIDATION_ERROR になる。</summary>
    /// <param name="segments">ドットキーの段数。</param>
    [Theory]
    [InlineData(51)]
    [InlineData(60)]
    [InlineData(120)]
    public async Task PostValidate_YamlWithTooDeepInputKey_ReturnsValidationError(int segments)
    {
        // Arrange
        using var client = await CreateWriterClientAsync($"validate-yaml-input-depth-{segments}@example.com");
        var key = string.Join('.', Enumerable.Repeat('a', segments));
        var yaml = StatesYaml.Replace("    on:", $"    input: {{{key}: x}}\n    on:", StringComparison.Ordinal);

        // Act
        using var response = await client.PostAsJsonAsync(
            new Uri("/v1/definitions/validate", UriKind.Relative),
            new { yaml });

        // Assert
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        Assert.Equal(
            "VALIDATION_ERROR",
            document.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("is nested too deeply (maximum depth is 50", body, StringComparison.Ordinal);
    }

    private async Task<HttpClient> CreateWriterClientAsync(string loginIdentifier)
    {
        var principalId = await _factory.SeedUserWithPermissionsAsync(
            loginIdentifier,
            "password",
            WellKnownPermissionKeys.DefinitionsWrite);
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            _factory.IssueBearerToken(principalId));
        client.DefaultRequestHeaders.Add("X-Tenant-Id", "default");
        return client;
    }

    private async Task<int> CountDefinitionsAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<CoreDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Definitions.CountAsync();
    }

    private async Task<int> CountDefinitionVersionsAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<CoreDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.DefinitionVersions.CountAsync();
    }
}
