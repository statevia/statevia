using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Statevia.Core.Actions.Abstractions.Catalog;
using Statevia.Infrastructure.Modules;

namespace Statevia.Service.Api.Tests.Application.Actions.Modules;

/// <summary><see cref="ModuleSignatureVerifier"/> の TrustLevel 判定テスト。</summary>
public sealed class ModuleSignatureVerifierTests
{
    private const string SampleHash = "6f7ffb4409c7e33de626c43aed2177c5ce9df42728b622234ca49be6e8b9d94d";

    /// <summary>署名ファイルなし・RequireSignature=false は Community（登録継続）。</summary>
    [Fact]
    public void Verify_WhenNoSignatureAndNotRequired_ReturnsCommunity()
    {
        // Arrange
        var moduleDirectory = CreateModuleDirectory();
        var verifier = CreateVerifier();

        // Act
        var result = verifier.Verify(moduleDirectory, ModuleFileList.FromDirectory(moduleDirectory));

        // Assert
        Assert.Equal(ActionTrustLevel.Community, result.TrustLevel);
        Assert.Null(result.Signature);
        Assert.False(result.RejectRegistration);
    }

    /// <summary>署名ファイルなし・RequireSignature=true は登録拒否。</summary>
    [Fact]
    public void Verify_WhenNoSignatureAndRequired_RejectsRegistration()
    {
        // Arrange
        var moduleDirectory = CreateModuleDirectory();
        var verifier = CreateVerifier(new ModuleSigningOptions { RequireSignature = true });

        // Act
        var result = verifier.Verify(moduleDirectory, ModuleFileList.FromDirectory(moduleDirectory));

        // Assert
        Assert.True(result.RejectRegistration);
        Assert.Null(result.Signature);
    }

    /// <summary>有効署名かつフィンガープリントが許可集合内なら Verified。</summary>
    [Fact]
    public void Verify_WhenValidSignatureAndTrustedFingerprint_ReturnsVerified()
    {
        // Arrange
        var moduleDirectory = CreateModuleDirectory();
        using var rsa = ModuleSignatureTestHelper.CreateSigningKey();
        ModuleSignatureTestHelper.WriteSignatureFile(moduleDirectory, rsa, signerName: "Statevia Official");
        var fingerprint = ModuleSignatureTestHelper.ComputeFingerprint(rsa);
        var verifier = CreateVerifier(new ModuleSigningOptions
        {
            TrustedSignerFingerprints = [fingerprint],
        });

        // Act
        var result = verifier.Verify(moduleDirectory, ModuleFileList.FromDirectory(moduleDirectory));

        // Assert
        Assert.Equal(ActionTrustLevel.Verified, result.TrustLevel);
        Assert.NotNull(result.Signature);
        Assert.Equal(fingerprint, result.Signature!.SignerFingerprint);
        Assert.Equal("Statevia Official", result.Signature.SignerName);
    }

    /// <summary>有効署名だがフィンガープリントが許可集合外なら Signed。</summary>
    [Fact]
    public void Verify_WhenValidSignatureButUntrustedFingerprint_ReturnsSigned()
    {
        // Arrange
        var moduleDirectory = CreateModuleDirectory();
        using var rsa = ModuleSignatureTestHelper.CreateSigningKey();
        ModuleSignatureTestHelper.WriteSignatureFile(moduleDirectory, rsa);
        var verifier = CreateVerifier(new ModuleSigningOptions
        {
            TrustedSignerFingerprints = ["00DEADBEEF"],
        });

        // Act
        var result = verifier.Verify(moduleDirectory, ModuleFileList.FromDirectory(moduleDirectory));

        // Assert
        Assert.Equal(ActionTrustLevel.Signed, result.TrustLevel);
        Assert.NotNull(result.Signature);
        Assert.False(result.RejectRegistration);
    }

    /// <summary>署名した後に中身が変われば、どのファイルでも、足しても消しても Untrusted。</summary>
    [Theory]
    [InlineData("change", "test.module.dll", "file-mismatch")]
    [InlineData("change", "module.yaml", "file-mismatch")]
    [InlineData("change", "lib/dependency.dll", "file-mismatch")]
    [InlineData("add", "added.dll", "unlisted-file")]
    [InlineData("add", "lib/added.dll", "unlisted-file")]
    [InlineData("delete", "lib/dependency.dll", "missing-file")]
    public void Verify_WhenContentChangedAfterSigning_ReturnsUntrusted(string change, string relativePath, string expectedReason)
    {
        // Arrange
        var moduleDirectory = CreateModuleDirectory();
        using var rsa = ModuleSignatureTestHelper.CreateSigningKey();
        ModuleSignatureTestHelper.WriteSignatureFile(moduleDirectory, rsa);
        var changedPath = Path.Combine(moduleDirectory, relativePath);
        if (change == "delete")
        {
            File.Delete(changedPath);
        }
        else
        {
            File.AppendAllText(changedPath, "tampered");
        }

        var verifier = CreateVerifier(new ModuleSigningOptions
        {
            TrustedSignerFingerprints = [ModuleSignatureTestHelper.ComputeFingerprint(rsa)],
        });

        // Act
        var result = verifier.Verify(moduleDirectory, ModuleFileList.FromDirectory(moduleDirectory));

        // Assert
        Assert.Equal((ActionTrustLevel.Untrusted, expectedReason), (result.TrustLevel, result.ReasonCategory));
        Assert.Null(result.Signature);
    }

    /// <summary>中身に合わせてファイル一覧を書き直しても、一覧への署名が合わないので Untrusted。</summary>
    [Fact]
    public void Verify_WhenFileListRewritten_ReturnsUntrusted()
    {
        // Arrange
        var moduleDirectory = CreateModuleDirectory();
        using var rsa = ModuleSignatureTestHelper.CreateSigningKey();
        ModuleSignatureTestHelper.WriteSignatureFile(moduleDirectory, rsa);
        File.AppendAllText(Path.Combine(moduleDirectory, "module.yaml"), "# tampered");
        ModuleSignatureTestHelper.WriteFileList(moduleDirectory);

        // Act
        var result = CreateVerifier().Verify(moduleDirectory, ModuleFileList.FromDirectory(moduleDirectory));

        // Assert
        Assert.Equal((ActionTrustLevel.Untrusted, "invalid-signature"), (result.TrustLevel, result.ReasonCategory));
    }

    /// <summary>署名ファイルだけがあり、ファイル一覧が無ければ Untrusted。</summary>
    [Fact]
    public void Verify_WhenFileListMissing_ReturnsUntrusted()
    {
        // Arrange
        var moduleDirectory = CreateModuleDirectory();
        using var rsa = ModuleSignatureTestHelper.CreateSigningKey();
        ModuleSignatureTestHelper.WriteSignatureFile(moduleDirectory, rsa);
        File.Delete(ModuleSignatureTestHelper.GetFileListPath(moduleDirectory));

        // Act
        var result = CreateVerifier().Verify(moduleDirectory, ModuleFileList.FromDirectory(moduleDirectory));

        // Assert
        Assert.Equal((ActionTrustLevel.Untrusted, "missing-file-list"), (result.TrustLevel, result.ReasonCategory));
    }

    /// <summary>署名が正しくても、形の違う一覧、パスの重複、Module の外を指すパスは Untrusted。</summary>
    [Theory]
    [InlineData("not a file list\n")]
    [InlineData($"{SampleHash}  a.dll\n{SampleHash}  a.dll\n")]
    [InlineData($"{SampleHash}  /etc/a.dll\n")]
    [InlineData($"{SampleHash}  ../a.dll\n")]
    [InlineData($"{SampleHash}  lib\\a.dll\n")]
    public void Verify_WhenFileListMalformed_ReturnsUntrusted(string fileList)
    {
        // Arrange
        var moduleDirectory = CreateModuleDirectory();
        using var rsa = ModuleSignatureTestHelper.CreateSigningKey();
        File.WriteAllText(ModuleSignatureTestHelper.GetFileListPath(moduleDirectory), fileList);
        ModuleSignatureTestHelper.SignFileList(moduleDirectory, rsa);

        // Act
        var result = CreateVerifier().Verify(moduleDirectory, ModuleFileList.FromDirectory(moduleDirectory));

        // Assert
        Assert.Equal((ActionTrustLevel.Untrusted, "malformed-file-list"), (result.TrustLevel, result.ReasonCategory));
    }

    /// <summary>Module ディレクトリ自体がリンクなら、署名済みの Module を指していても Untrusted。</summary>
    [Fact]
    public void Verify_WhenModuleDirectoryIsLink_ReturnsUntrusted()
    {
        // Arrange
        var moduleDirectory = CreateModuleDirectory();
        using var rsa = ModuleSignatureTestHelper.CreateSigningKey();
        ModuleSignatureTestHelper.WriteSignatureFile(moduleDirectory, rsa);
        var linkedDirectory = Path.Combine(
            Directory.CreateTempSubdirectory("statevia-signature-test-").FullName, Path.GetFileName(moduleDirectory));
        Directory.CreateSymbolicLink(linkedDirectory, moduleDirectory);

        // Act
        var result = CreateVerifier().Verify(linkedDirectory, ModuleFileList.FromDirectory(linkedDirectory));

        // Assert
        Assert.Equal((ActionTrustLevel.Untrusted, "contains-link"), (result.TrustLevel, result.ReasonCategory));
    }

    /// <summary>Module の外を指すリンクがあれば、一覧と中身が一致していても Untrusted。検証の後に差し替えられるため。</summary>
    [Fact]
    public void Verify_WhenModuleContainsLink_ReturnsUntrusted()
    {
        // Arrange
        var moduleDirectory = CreateModuleDirectory();
        var outsideFile = Path.Combine(Directory.CreateTempSubdirectory("statevia-signature-test-").FullName, "outside.dll");
        File.WriteAllText(outsideFile, "outside");
        File.CreateSymbolicLink(Path.Combine(moduleDirectory, "linked.dll"), outsideFile);
        using var rsa = ModuleSignatureTestHelper.CreateSigningKey();
        ModuleSignatureTestHelper.WriteSignatureFile(moduleDirectory, rsa);

        // Act
        var result = CreateVerifier().Verify(moduleDirectory, ModuleFileList.FromDirectory(moduleDirectory));

        // Assert
        Assert.Equal((ActionTrustLevel.Untrusted, "contains-link"), (result.TrustLevel, result.ReasonCategory));
    }

    /// <summary>未対応アルゴリズムは Untrusted。</summary>
    [Fact]
    public void Verify_WhenUnsupportedAlgorithm_ReturnsUntrusted()
    {
        // Arrange
        var moduleDirectory = CreateModuleDirectory();
        using var rsa = ModuleSignatureTestHelper.CreateSigningKey();
        ModuleSignatureTestHelper.WriteSignatureFile(moduleDirectory, rsa, algorithm: "ECDSA-SHA512");
        var verifier = CreateVerifier();

        // Act
        var result = verifier.Verify(moduleDirectory, ModuleFileList.FromDirectory(moduleDirectory));

        // Assert
        Assert.Equal(ActionTrustLevel.Untrusted, result.TrustLevel);
    }

    /// <summary>破損した manifest は Untrusted。</summary>
    [Fact]
    public void Verify_WhenMalformedManifest_ReturnsUntrusted()
    {
        // Arrange
        var moduleDirectory = CreateModuleDirectory();
        ModuleSignatureTestHelper.WriteRawSignatureFile(moduleDirectory, "{ not valid json ");
        var verifier = CreateVerifier();

        // Act
        var result = verifier.Verify(moduleDirectory, ModuleFileList.FromDirectory(moduleDirectory));

        // Assert
        Assert.Equal(ActionTrustLevel.Untrusted, result.TrustLevel);
    }

    /// <summary>JSON は妥当だが必須フィールドが欠落した manifest は Untrusted。</summary>
    [Fact]
    public void Verify_WhenManifestMissingRequiredFields_ReturnsUntrusted()
    {
        // Arrange
        var moduleDirectory = CreateModuleDirectory();
        ModuleSignatureTestHelper.WriteRawSignatureFile(
            moduleDirectory,
            "{\"algorithm\":\"RSA-SHA256\",\"publicKeyPem\":\"\",\"signatureBase64\":\"\"}");
        var verifier = CreateVerifier();

        // Act
        var result = verifier.Verify(moduleDirectory, ModuleFileList.FromDirectory(moduleDirectory));

        // Assert
        Assert.Equal(ActionTrustLevel.Untrusted, result.TrustLevel);
        Assert.Null(result.Signature);
    }

    /// <summary>署名値が Base64 として不正な manifest は Untrusted。</summary>
    [Fact]
    public void Verify_WhenSignatureNotBase64_ReturnsUntrusted()
    {
        // Arrange
        var moduleDirectory = CreateModuleDirectory();
        using var rsa = ModuleSignatureTestHelper.CreateSigningKey();
        ModuleSignatureTestHelper.WriteSignatureFile(
            moduleDirectory,
            rsa,
            signatureBase64Override: "not valid base64 @@@");
        var verifier = CreateVerifier();

        // Act
        var result = verifier.Verify(moduleDirectory, ModuleFileList.FromDirectory(moduleDirectory));

        // Assert
        Assert.Equal(ActionTrustLevel.Untrusted, result.TrustLevel);
        Assert.Null(result.Signature);
    }

    /// <summary>許可集合に空白だけの要素があっても無視され、未許可署名は Signed のまま。</summary>
    [Fact]
    public void Verify_WhenTrustedFingerprintsContainBlankEntry_IgnoresBlankAndReturnsSigned()
    {
        // Arrange
        var moduleDirectory = CreateModuleDirectory();
        using var rsa = ModuleSignatureTestHelper.CreateSigningKey();
        ModuleSignatureTestHelper.WriteSignatureFile(moduleDirectory, rsa);
        var verifier = CreateVerifier(new ModuleSigningOptions
        {
            TrustedSignerFingerprints = ["   "],
        });

        // Act
        var result = verifier.Verify(moduleDirectory, ModuleFileList.FromDirectory(moduleDirectory));

        // Assert
        Assert.Equal(ActionTrustLevel.Signed, result.TrustLevel);
        Assert.NotNull(result.Signature);
    }

    private static ModuleSignatureVerifier CreateVerifier(ModuleSigningOptions? options = null) =>
        new(
            Options.Create(options ?? new ModuleSigningOptions()),
            NullLogger<ModuleSignatureVerifier>.Instance);

    /// <summary>起動口の DLL、<c>module.yaml</c>、サブディレクトリの依存 DLL を持つ Module ディレクトリを作る。</summary>
    private static string CreateModuleDirectory()
    {
        var moduleDirectory = Path.Combine(
            Directory.CreateTempSubdirectory("statevia-signature-test-").FullName, "test.module");
        Directory.CreateDirectory(Path.Combine(moduleDirectory, "lib"));
        File.WriteAllBytes(Path.Combine(moduleDirectory, "test.module.dll"), [0x4D, 0x5A, 0x90, 0x00]);
        File.WriteAllText(Path.Combine(moduleDirectory, "module.yaml"), "moduleId: test.module\n");
        File.WriteAllBytes(Path.Combine(moduleDirectory, "lib", "dependency.dll"), [0x4D, 0x5A, 0x01]);
        return moduleDirectory;
    }
}
