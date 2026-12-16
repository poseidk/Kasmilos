using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kasmilos.Core.Services;
using Kasmilos.Shared;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Kasmilos.Tests;

public class UpdateSignatureTests
{
    private const string DummyInstallerContent = "kasmilos-dummy-installer-v101";

    private sealed record SignedTestContext(
        string PublicKeyBase64,
        byte[] PrivateKeyRaw,
        byte[] InstallerDigest,
        UpdateManifest Manifest);

    private static SignedTestContext CreateSignedTestContext()
    {
        var (publicKeyBase64, privateKeyRaw) = GenerateKeyPair();
        var installerBytes = Encoding.UTF8.GetBytes(DummyInstallerContent);
        var digest = SHA256.HashData(installerBytes);

        var manifest = new UpdateManifest
        {
            Version = "1.0.1",
            Severity = UpdateSeverities.Critical,
            DownloadUrl = "https://example.com/KasmilosSetup.exe",
            Sha256 = Convert.ToHexString(digest).ToLowerInvariant(),
            InstallerSignature = Sign(digest, privateKeyRaw),
            Summary = new Dictionary<string, string>
            {
                ["ru"] = "Критическое обновление",
                ["en"] = "Critical update"
            }
        };

        manifest.ManifestSignature = Sign(
            UpdateCryptography.GetCanonicalManifestPayload(manifest),
            privateKeyRaw);

        return new SignedTestContext(publicKeyBase64, privateKeyRaw, digest, manifest);
    }

    [Fact]
    public void SignedManifestAndInstaller_VerifyWithMatchingPublicKey_AndRejectWrongDefaultKey()
    {
        var ctx = CreateSignedTestContext();

        Assert.True(UpdateCryptography.VerifyManifestSignature(ctx.Manifest, ctx.PublicKeyBase64));
        Assert.True(UpdateCryptography.VerifyInstallerSignature(
            ctx.InstallerDigest, ctx.Manifest.InstallerSignature, ctx.PublicKeyBase64));

        // Манифест, подписанный другим ключом, не должен проходить проверку по дефолтному ключу.
        Assert.False(UpdateCryptography.VerifyManifestSignature(ctx.Manifest));
        Assert.False(UpdateCryptography.VerifyInstallerSignature(ctx.InstallerDigest, ctx.Manifest.InstallerSignature));
    }

    [Fact]
    public void SignedManifest_TamperingAnySignedFieldIsRejected()
    {
        var ctx = CreateSignedTestContext();

        var versionTampered = CloneManifest(ctx.Manifest);
        versionTampered.Version = "1.0.2";
        Assert.False(UpdateCryptography.VerifyManifestSignature(versionTampered, ctx.PublicKeyBase64));

        var summaryTampered = CloneManifest(ctx.Manifest);
        summaryTampered.Summary["en"] = "Tampered update";
        Assert.False(UpdateCryptography.VerifyManifestSignature(summaryTampered, ctx.PublicKeyBase64));

        var signatureTampered = CloneManifest(ctx.Manifest);
        var signatureBytes = Convert.FromBase64String(signatureTampered.ManifestSignature);
        signatureBytes[0] ^= 0x01;
        signatureTampered.ManifestSignature = Convert.ToBase64String(signatureBytes);
        Assert.False(UpdateCryptography.VerifyManifestSignature(signatureTampered, ctx.PublicKeyBase64));
    }

    [Fact]
    public void SignedManifest_TamperingDownloadUrlSeveritySha256OrInstallerSigIsRejected()
    {
        var ctx = CreateSignedTestContext();

        var urlTampered = CloneManifest(ctx.Manifest);
        urlTampered.DownloadUrl = "https://evil.example.com/KasmilosSetup.exe";
        Assert.False(UpdateCryptography.VerifyManifestSignature(urlTampered, ctx.PublicKeyBase64));

        var severityTampered = CloneManifest(ctx.Manifest);
        severityTampered.Severity = UpdateSeverities.Optional;
        Assert.False(UpdateCryptography.VerifyManifestSignature(severityTampered, ctx.PublicKeyBase64));

        var shaTampered = CloneManifest(ctx.Manifest);
        shaTampered.Sha256 = new string('0', 64);
        Assert.False(UpdateCryptography.VerifyManifestSignature(shaTampered, ctx.PublicKeyBase64));

        var installerSigTampered = CloneManifest(ctx.Manifest);
        var sigBytes = Convert.FromBase64String(installerSigTampered.InstallerSignature);
        sigBytes[0] ^= 0x01;
        installerSigTampered.InstallerSignature = Convert.ToBase64String(sigBytes);
        Assert.False(UpdateCryptography.VerifyManifestSignature(installerSigTampered, ctx.PublicKeyBase64));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-valid-base64!!!")]
    [InlineData("AAAA")]
    public void ManifestSignature_EmptyNullOrMalformedBase64IsRejected(string? badSignature)
    {
        var ctx = CreateSignedTestContext();
        var tampered = CloneManifest(ctx.Manifest);
        tampered.ManifestSignature = badSignature!;

        Assert.False(UpdateCryptography.VerifyManifestSignature(tampered, ctx.PublicKeyBase64));
    }

    [Fact]
    public void SignedInstaller_ValidDigestVerifies_ModifiedFileIsRejected()
    {
        var ctx = CreateSignedTestContext();

        Assert.True(UpdateCryptography.VerifyInstallerSignature(
            ctx.InstallerDigest, ctx.Manifest.InstallerSignature, ctx.PublicKeyBase64));

        var modifiedDigest = SHA256.HashData(Encoding.UTF8.GetBytes(DummyInstallerContent + "-modified"));
        Assert.False(UpdateCryptography.VerifyInstallerSignature(
            modifiedDigest, ctx.Manifest.InstallerSignature, ctx.PublicKeyBase64));
    }

    [Fact]
    public void GeneratedKeyPair_SignsAndVerifies_AndForgedSignaturesFail()
    {
        var (publicKeyBase64, privateKeyRaw) = GenerateKeyPair();

        var manifest = new UpdateManifest
        {
            Version = "1.1.0",
            Severity = UpdateSeverities.Optional,
            DownloadUrl = "https://example.com/KasmilosSetup.exe",
            Sha256 = new string('a', 64),
            InstallerSignature = Convert.ToBase64String(new byte[64]),
            Summary = new Dictionary<string, string>
            {
                ["ru"] = "Обновление",
                ["en"] = "Update"
            }
        };

        var canonical = UpdateCryptography.GetCanonicalManifestPayload(manifest);
        manifest.ManifestSignature = Sign(canonical, privateKeyRaw);
        Assert.True(UpdateCryptography.VerifyManifestSignature(manifest, publicKeyBase64));

        manifest.Summary["ru"] = "Подмена";
        Assert.False(UpdateCryptography.VerifyManifestSignature(manifest, publicKeyBase64));

        var (otherPublicKeyBase64, _) = GenerateKeyPair();
        Assert.False(UpdateCryptography.VerifyManifestSignature(manifest, otherPublicKeyBase64));

        var installerBytes = Encoding.UTF8.GetBytes("installer-payload");
        var digest = SHA256.HashData(installerBytes);
        var installerSignature = Sign(digest, privateKeyRaw);
        Assert.True(UpdateCryptography.VerifyInstallerSignature(digest, installerSignature, publicKeyBase64));
        Assert.False(UpdateCryptography.VerifyInstallerSignature(
            SHA256.HashData(Encoding.UTF8.GetBytes("installer-payload-tampered")),
            installerSignature,
            publicKeyBase64));
        Assert.False(UpdateCryptography.VerifyInstallerSignature(digest, "not-base64", publicKeyBase64));
    }

    private static (string PublicKeyBase64, byte[] PrivateKeyRaw) GenerateKeyPair()
    {
        var generator = new Ed25519KeyPairGenerator();
        generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var pair = generator.GenerateKeyPair();
        var publicKey = (Ed25519PublicKeyParameters)pair.Public;
        var privateKey = (Ed25519PrivateKeyParameters)pair.Private;
        return (Convert.ToBase64String(publicKey.GetEncoded()), privateKey.GetEncoded());
    }

    private static string Sign(byte[] data, byte[] privateKeyRaw)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(privateKeyRaw, 0));
        signer.BlockUpdate(data, 0, data.Length);
        return Convert.ToBase64String(signer.GenerateSignature());
    }

    private static UpdateManifest CloneManifest(UpdateManifest manifest) => new()
    {
        Version = manifest.Version,
        Severity = manifest.Severity,
        DownloadUrl = manifest.DownloadUrl,
        Sha256 = manifest.Sha256,
        InstallerSignature = manifest.InstallerSignature,
        ManifestSignature = manifest.ManifestSignature,
        Summary = new Dictionary<string, string>(manifest.Summary)
    };
}
