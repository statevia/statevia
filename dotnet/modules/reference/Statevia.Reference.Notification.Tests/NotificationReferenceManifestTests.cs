using Statevia.Core.Actions.Abstractions.Modules;
using Statevia.Core.Engine.Abstractions;
using Statevia.Infrastructure.Modules.Manifests;
using System.Text.Json;

namespace Statevia.Reference.Notification.Tests;

/// <summary>Notification リファレンス Module の <c>module.yaml</c> の検証。</summary>
public sealed class NotificationReferenceManifestTests
{
    private static string ManifestDirectory => Path.Combine(AppContext.BaseDirectory, "ReferenceModule");

    /// <summary>違反が無く、Action は 1 つで、標準の配送ポリシーを宣言し、リソースは宣言しない。</summary>
    [Fact]
    public void Manifest_IsValidAndDeclaresIdentity()
    {
        // Arrange / Act
        var result = ModuleManifestReader.Read(ManifestDirectory);

        // Assert
        Assert.True(result.IsValid, string.Join('\n', result.Violations));
        Assert.Empty(result.RejectedActions);
        Assert.Equal(
            ("statevia.action.reference.notification", "Statevia Reference Notification", "1.0.0"),
            (result.Manifest.ModuleId, result.Manifest.Name, result.Manifest.Version));
        var action = Assert.Single(result.Manifest.Actions);
        Assert.Equal("statevia.action.reference.notification.send", action.ActionId);
        Assert.Equal(ActionDeliveryPolicy.Redeliver, action.Execution.DeliveryPolicy);
        Assert.Null(action.Execution.Resources);
    }

    /// <summary>Publication は、期待する JSON と等しい。</summary>
    /// <remarks>期待値は、<c>module.yaml</c> へ移す前に C# で書いていた Publication の出力。</remarks>
    [Fact]
    public void Manifest_PublicationEqualsExpectedJson()
    {
        // Arrange
        using var expected = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "NotificationSendPublication.expected.json")));

        // Act
        var actual = ReadAction().Publication;

        // Assert
        var actualJson = JsonSerializer.SerializeToElement(actual);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actualJson), actualJson.GetRawText());
    }

    /// <summary>配置後の名前の DLL から、起動口の型を解決できる。</summary>
    [Fact]
    public void Manifest_EntrypointResolvesInDeployedLayout()
    {
        // Arrange
        // load した DLL は解放できないので、一時ディレクトリは消さない。
        var moduleDirectory = Directory.CreateTempSubdirectory("statevia-reference-test-").FullName;
        File.Copy(typeof(NotificationSendActionState).Assembly.Location, Path.Combine(moduleDirectory, "statevia.action.reference.notification.dll"));

        // Act
        var resolution = new ActionEntrypointResolver(moduleDirectory).Resolve(ReadAction().Execution.Entrypoint);

        // Assert
        Assert.True(resolution.IsResolved, resolution.Rejection?.ToString());
    }

    private static ModuleManifestAction ReadAction() =>
        Assert.Single(ModuleManifestReader.Read(ManifestDirectory).Manifest!.Actions);
}
