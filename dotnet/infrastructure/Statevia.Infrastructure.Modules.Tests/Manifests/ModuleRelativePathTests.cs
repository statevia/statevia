using Statevia.Infrastructure.Modules.Manifests;

namespace Statevia.Infrastructure.Modules.Tests.Manifests;

/// <summary><see cref="ModuleRelativePath"/> の単体テスト。</summary>
public sealed class ModuleRelativePathTests
{
    /// <summary>Module ディレクトリの中を指す相対パスを受け付ける。</summary>
    [Theory]
    [InlineData("module.dll")]
    [InlineData("lib/net10.0/module.dll")]
    [InlineData("..module.dll")]
    public void IsValid_WhenPathStaysInside_ReturnsTrue(string path) =>
        // Act / Assert
        Assert.True(ModuleRelativePath.IsValid(path));

    /// <summary>外を指すパス、絶対パス、OS によって意味の変わるパスを、どの OS でも拒否する。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("../module.dll")]
    [InlineData("lib/../../module.dll")]
    [InlineData("./module.dll")]
    [InlineData("lib//module.dll")]
    [InlineData(".. /module.dll")]
    [InlineData("module.dll.")]
    [InlineData("module.dll ")]
    [InlineData("/etc/module.dll")]
    [InlineData("..\\module.dll")]
    [InlineData("C:/module.dll")]
    [InlineData("C:\\module.dll")]
    [InlineData("module.dll:stream")]
    [InlineData("module\0.dll")]
    public void IsValid_WhenPathIsUnsafe_ReturnsFalse(string path) =>
        // Act / Assert
        Assert.False(ModuleRelativePath.IsValid(path));
}
