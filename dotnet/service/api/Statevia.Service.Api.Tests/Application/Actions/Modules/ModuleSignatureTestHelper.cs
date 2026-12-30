using System.Security.Cryptography;
using System.Text.Json;

namespace Statevia.Service.Api.Tests.Application.Actions.Modules;

/// <summary>Module 署名検証テスト用に、RSA 鍵生成と detached 署名ファイル生成を補助する。</summary>
internal static class ModuleSignatureTestHelper
{
    /// <summary>新しい RSA-2048 鍵を生成する。呼び出し側が Dispose する。</summary>
    public static RSA CreateSigningKey() => RSA.Create(2048);

    /// <summary>公開鍵（SubjectPublicKeyInfo）の SHA-256 フィンガープリント（16 進大文字）を返す。</summary>
    public static string ComputeFingerprint(RSA rsa)
    {
        var spki = rsa.ExportSubjectPublicKeyInfo();
        return Convert.ToHexString(SHA256.HashData(spki));
    }

    /// <summary>ファイル一覧と、それへの署名ファイルを書く。</summary>
    /// <remarks>一覧は、発行者が <c>sha256sum</c> で作るものと同じ形にする。</remarks>
    public static void WriteSignatureFile(
        string moduleDirectory,
        RSA rsa,
        string algorithm = "RSA-SHA256",
        string? signerName = null,
        string? signatureBase64Override = null)
    {
        WriteFileList(moduleDirectory);
        SignFileList(moduleDirectory, rsa, algorithm, signerName, signatureBase64Override);
    }

    /// <summary>いまの中身からファイル一覧 <c>{moduleDirectoryName}.files.sha256</c> を書く。</summary>
    public static void WriteFileList(string moduleDirectory)
    {
        var lines = Directory.EnumerateFiles(moduleDirectory, "*", SearchOption.AllDirectories)
            .Where(path => path != GetFileListPath(moduleDirectory) && path != GetSignaturePath(moduleDirectory))
            .Select(path => (
                Hash: Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))),
                RelativePath: Path.GetRelativePath(moduleDirectory, path).Replace('\\', '/')))
            .OrderBy(item => item.RelativePath, StringComparer.Ordinal)
            .Select(item => $"{item.Hash}  {item.RelativePath}\n");
        File.WriteAllText(GetFileListPath(moduleDirectory), string.Concat(lines));
    }

    /// <summary>いまのファイル一覧に署名し、<c>{moduleDirectoryName}.signature.json</c> を書く。</summary>
    public static void SignFileList(
        string moduleDirectory,
        RSA rsa,
        string algorithm = "RSA-SHA256",
        string? signerName = null,
        string? signatureBase64Override = null)
    {
        var signatureBase64 = signatureBase64Override ?? Convert.ToBase64String(
            rsa.SignData(File.ReadAllBytes(GetFileListPath(moduleDirectory)), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        WriteRawSignatureFile(moduleDirectory, JsonSerializer.Serialize(new
        {
            algorithm,
            publicKeyPem = rsa.ExportSubjectPublicKeyInfoPem(),
            signatureBase64,
            signerName,
        }));
    }

    /// <summary>署名ファイルに任意の JSON 本文を直接書き込む（破損した署名ファイルのテスト用）。</summary>
    public static void WriteRawSignatureFile(string moduleDirectory, string rawJson) =>
        File.WriteAllText(GetSignaturePath(moduleDirectory), rawJson);

    /// <summary>ファイル一覧の絶対パスを返す。</summary>
    public static string GetFileListPath(string moduleDirectory) =>
        Path.Combine(moduleDirectory, $"{Path.GetFileName(moduleDirectory)}.files.sha256");

    private static string GetSignaturePath(string moduleDirectory) =>
        Path.Combine(moduleDirectory, $"{Path.GetFileName(moduleDirectory)}.signature.json");
}
