using Microsoft.Extensions.Options;
using Statevia.Core.Actions.Abstractions.Catalog;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Statevia.Infrastructure.Modules;

/// <summary>
/// module ディレクトリ直下の detached 署名ファイルを検証し、<see cref="ActionTrustLevel"/> を決定する。
/// </summary>
/// <remarks>
/// <para>
/// 署名ファイルは <c>{moduleDirectoryName}.signature.json</c>。署名の対象は、ファイル一覧
/// <c>{moduleDirectoryName}.files.sha256</c> のバイト列で、署名ファイル同梱の公開鍵（PEM）で検証する。
/// そのあと一覧とディレクトリの全ファイルを突き合わせるので、<c>module.yaml</c> や依存 DLL の書き換え、足されたファイルも見つかる。
/// </para>
/// <para>
/// 信頼判定は公開鍵から再計算したフィンガープリント（SubjectPublicKeyInfo の SHA-256）と許可集合の照合のみで行う
/// （署名ファイルの申告値は使わない）。
/// </para>
/// <para>
/// 署名された Module の中にリンクがあれば <c>Untrusted</c> にする。リンクの先は Module の外にあり、検証した後に差し替えられるため。
/// </para>
/// <para>セキュリティ: 検証中の例外は握りつぶして fail-safe に <c>Untrusted</c> を返す。公開鍵・署名本体はログに出さない。</para>
/// </remarks>
internal sealed class ModuleSignatureVerifier : IModuleSignatureVerifier
{
    /// <summary>MVP で対応する唯一の署名アルゴリズム。</summary>
    private const string SupportedAlgorithm = "RSA-SHA256";

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly ModuleSigningOptions _options;
    private readonly HashSet<string> _trustedFingerprints;
    private readonly ILogger<ModuleSignatureVerifier> _logger;

    /// <summary>新しいインスタンスを初期化する。</summary>
    /// <param name="options">署名検証の設定。信頼する署名者のフィンガープリントを正規化して保持する。</param>
    /// <param name="logger">ロガー。</param>
    public ModuleSignatureVerifier(
        IOptions<ModuleSigningOptions> options,
        ILogger<ModuleSignatureVerifier> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _logger = logger;
        _trustedFingerprints = _options.TrustedSignerFingerprints
            .Select(NormalizeFingerprint)
            .Where(fingerprint => fingerprint.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public ModuleSignatureVerificationResult Verify(string moduleDirectory, ModuleFileList files)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleDirectory);
        ArgumentNullException.ThrowIfNull(files);

        var signaturePath = ModuleFileList.GetSignaturePath(moduleDirectory);
        if (!File.Exists(signaturePath))
        {
            return _options.RequireSignature
                ? new ModuleSignatureVerificationResult(
                    ActionTrustLevel.Untrusted, Signature: null, RejectRegistration: true, "signature-required")
                : new ModuleSignatureVerificationResult(
                    ActionTrustLevel.Community, Signature: null, RejectRegistration: false, "no-signature");
        }

        try
        {
            return VerifyCore(moduleDirectory, signaturePath, files);
        }
        catch (Exception ex) when (ex is CryptographicException
            or FormatException
            or JsonException
            or IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            ModuleSignatureVerifierLog.VerificationError(_logger, ex, "verification-error");
            return Untrusted("verification-error");
        }
    }

    private ModuleSignatureVerificationResult VerifyCore(
        string moduleDirectory,
        string signaturePath,
        ModuleFileList files)
    {
        var manifestJson = File.ReadAllText(signaturePath);
        var manifest = JsonSerializer.Deserialize<SignatureManifest>(manifestJson, ManifestJsonOptions);

        if (manifest is null
            || string.IsNullOrWhiteSpace(manifest.Algorithm)
            || string.IsNullOrWhiteSpace(manifest.PublicKeyPem)
            || string.IsNullOrWhiteSpace(manifest.SignatureBase64))
        {
            return Untrusted("malformed-manifest");
        }

        if (!string.Equals(manifest.Algorithm.Trim(), SupportedAlgorithm, StringComparison.OrdinalIgnoreCase))
        {
            return Untrusted("unsupported-algorithm");
        }

        if (!TryDecodeBase64(manifest.SignatureBase64, out var signatureBytes))
        {
            return Untrusted("malformed-manifest");
        }

        using var rsa = RSA.Create();
        rsa.ImportFromPem(manifest.PublicKeyPem);

        var fileListPath = ModuleFileList.GetFilePath(moduleDirectory);
        if (!File.Exists(fileListPath))
        {
            return Untrusted("missing-file-list");
        }

        var fileListBytes = File.ReadAllBytes(fileListPath);
        var isValidSignature = rsa.VerifyData(
            fileListBytes,
            signatureBytes,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        if (!isValidSignature)
        {
            return Untrusted("invalid-signature");
        }

        if (FindContentProblem(fileListBytes, files) is { } problem)
        {
            return Untrusted(problem);
        }

        var fingerprint = ComputeFingerprint(rsa);
        var signerName = string.IsNullOrWhiteSpace(manifest.SignerName) ? null : manifest.SignerName.Trim();
        var signature = new ActionSignature(
            SupportedAlgorithm,
            fingerprint,
            signerName,
            DateTimeOffset.UtcNow);

        if (_trustedFingerprints.Contains(fingerprint))
        {
            return new ModuleSignatureVerificationResult(
                ActionTrustLevel.Verified, signature, RejectRegistration: false, "verified");
        }

        return new ModuleSignatureVerificationResult(
            ActionTrustLevel.Signed, signature, RejectRegistration: false, "signed-untrusted-signer");
    }

    /// <summary>署名を確かめたファイル一覧と、ディレクトリの中身を突き合わせる。</summary>
    /// <returns>違いの理由の種類。一致すれば <see langword="null"/>。</returns>
    private static string? FindContentProblem(byte[] fileListBytes, ModuleFileList actual)
    {
        if (ModuleFileList.TryParse(fileListBytes) is not { } listed)
        {
            return "malformed-file-list";
        }

        if (actual.ContainsLink)
        {
            return "contains-link";
        }

        return listed.FindDifference(actual) switch
        {
            null => null,
            ModuleFileListDifference.UnlistedFile => "unlisted-file",
            ModuleFileListDifference.MissingFile => "missing-file",
            _ => "file-mismatch",
        };
    }

    /// <summary>公開鍵（SubjectPublicKeyInfo）の SHA-256 フィンガープリントを 16 進大文字で返す。</summary>
    private static string ComputeFingerprint(RSA rsa)
    {
        var spki = rsa.ExportSubjectPublicKeyInfo();
        var hash = SHA256.HashData(spki);
        return Convert.ToHexString(hash);
    }

    /// <summary>区切り文字・空白を除去し大文字化したフィンガープリント正規形を返す。</summary>
    private static string NormalizeFingerprint(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return new string(value
            .Where(static character => Uri.IsHexDigit(character))
            .ToArray())
            .ToUpperInvariant();
    }

    private static bool TryDecodeBase64(string value, out byte[] bytes)
    {
        try
        {
            bytes = Convert.FromBase64String(value.Trim());
            return true;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }

    private static ModuleSignatureVerificationResult Untrusted(string reasonCategory) =>
        new(ActionTrustLevel.Untrusted, Signature: null, RejectRegistration: false, reasonCategory);

    /// <summary>署名ファイルの逆シリアライズ用 DTO。</summary>
    private sealed record SignatureManifest(
        [property: JsonPropertyName("algorithm")] string? Algorithm,
        [property: JsonPropertyName("publicKeyPem")] string? PublicKeyPem,
        [property: JsonPropertyName("signatureBase64")] string? SignatureBase64,
        [property: JsonPropertyName("signerName")] string? SignerName);
}

/// <summary><see cref="ModuleSignatureVerifier"/> 用のログ（<see cref="LoggerMessageAttribute"/>）。</summary>
internal static partial class ModuleSignatureVerifierLog
{
    [LoggerMessage(EventId = 60901, Level = LogLevel.Warning, Message = "Module signature verification error ({ReasonCategory})")]
    public static partial void VerificationError(ILogger logger, Exception exception, string reasonCategory);
}
