using Statevia.Core.Actions.Abstractions.Modules;
using Statevia.Core.Engine.Abstractions;
using Statevia.Infrastructure.Modules.Manifests;
using System.Text.Json;

namespace Statevia.Reference.Notification.Tests;

/// <summary>Notification リファレンス Module の <c>module.yaml</c> の検証。</summary>
public sealed class NotificationReferenceManifestTests
{
    private static string ManifestDirectory => Path.Combine(AppContext.BaseDirectory, "ReferenceModule");

    /// <summary>識別は C# の Module と同じで、Action は 1 つ、標準の配送ポリシーを宣言し、リソースは宣言しない。</summary>
    [Fact]
    public void Manifest_DeclaresSameIdentityAsModule()
    {
        // Arrange
        var module = new NotificationReferenceModule();

        // Act
        var result = ModuleManifestReader.Read(ManifestDirectory);

        // Assert
        Assert.True(result.IsValid, string.Join('\n', result.Violations));
        Assert.Empty(result.RejectedActions);
        Assert.Equal(
            (module.ModuleId, module.Name, module.Version),
            (result.Manifest.ModuleId, result.Manifest.Name, result.Manifest.Version));
        var action = Assert.Single(result.Manifest.Actions);
        Assert.Equal(NotificationReferenceActionIds.Send, action.ActionId);
        Assert.Equal(ActionDeliveryPolicy.Redeliver, action.Execution.DeliveryPolicy);
        Assert.Null(action.Execution.Resources);
    }

    /// <summary>Publication は、C# で書いたものと JSON として等しい。</summary>
    [Fact]
    public void Manifest_PublicationEqualsCodePublication()
    {
        // Arrange
        var expected = NotificationSendPublication.Create(NotificationReferenceActionIds.Send);

        // Act
        var actual = ReadAction().Publication;

        // Assert
        var expectedJson = JsonSerializer.SerializeToElement(expected);
        var actualJson = JsonSerializer.SerializeToElement(actual);
        Assert.True(JsonElement.DeepEquals(expectedJson, actualJson), actualJson.GetRawText());
    }

    /// <summary>配置後の名前の DLL から、起動口の型を解決できる。</summary>
    [Fact]
    public void Manifest_EntrypointResolvesInDeployedLayout()
    {
        // Arrange
        // load した DLL は解放できないので、一時ディレクトリは消さない。
        var moduleDirectory = Directory.CreateTempSubdirectory("statevia-reference-test-").FullName;
        File.Copy(typeof(NotificationReferenceModule).Assembly.Location, Path.Combine(moduleDirectory, $"{NotificationReferenceActionIds.ModuleId}.dll"));

        // Act
        var resolution = new ActionEntrypointResolver(moduleDirectory).Resolve(ReadAction().Execution.Entrypoint);

        // Assert
        Assert.True(resolution.IsResolved, resolution.Rejection?.ToString());
    }

    private static ModuleManifestAction ReadAction() =>
        Assert.Single(ModuleManifestReader.Read(ManifestDirectory).Manifest!.Actions);
}
