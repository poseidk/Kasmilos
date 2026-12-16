using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Kasmilos.Shared;

/// <summary>
/// Ed25519 signature verification for the update system.
/// The canonical manifest payload must match tools/sign-release.py:
/// UTF-8 JSON, sorted keys, compact separators, no manifestSignature.
/// </summary>
public static class UpdateSignatureVerifier
{
    // TODO(release): replace with the public key from `uv run tools/sign-release.py keygen`
    // before publishing a production release. This is the dev key; its private half is not in git.
    public const string UpdatePublicKeyBase64 = "zZEXU+MMoz+SzBjJuQ/aWw3eklgTTi9lu93Cb2W22I0=";

    private static readonly JsonWriterOptions CanonicalWriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static byte[] GetCanonicalManifestPayload(UpdateManifest manifest)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, CanonicalWriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("downloadUrl", manifest.DownloadUrl ?? string.Empty);
            writer.WriteString("installerSignature", manifest.InstallerSignature ?? string.Empty);
            writer.WriteString("severity", manifest.Severity ?? string.Empty);
            writer.WriteString("sha256", manifest.Sha256 ?? string.Empty);
            writer.WritePropertyName("summary");
            writer.WriteStartObject();
            if (manifest.Summary is not null)
            {
                foreach (var pair in manifest.Summary.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    writer.WriteString(pair.Key, pair.Value ?? string.Empty);
                }
            }

            writer.WriteEndObject();
            writer.WriteString("version", manifest.Version ?? string.Empty);
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    public static bool VerifyManifestSignature(UpdateManifest manifest) =>
        VerifyManifestSignature(manifest, UpdatePublicKeyBase64);

    public static bool VerifyManifestSignature(UpdateManifest manifest, string publicKeyBase64)
    {
        if (manifest is null)
        {
            return false;
        }

        return VerifyEd25519(GetCanonicalManifestPayload(manifest), manifest.ManifestSignature, publicKeyBase64);
    }

    /// <summary>Verifies the Ed25519 signature of the installer's 32-byte SHA-256 digest.</summary>
    public static bool VerifyInstallerSignature(byte[] sha256Digest, string? signatureBase64) =>
        VerifyInstallerSignature(sha256Digest, signatureBase64, UpdatePublicKeyBase64);

    public static bool VerifyInstallerSignature(byte[] sha256Digest, string? signatureBase64, string publicKeyBase64)
    {
        if (sha256Digest is null || sha256Digest.Length != SHA256.HashSizeInBytes)
        {
            return false;
        }

        return VerifyEd25519(sha256Digest, signatureBase64, publicKeyBase64);
    }

    private static bool VerifyEd25519(byte[] payload, string? signatureBase64, string? publicKeyBase64)
    {
        if (string.IsNullOrWhiteSpace(signatureBase64) || string.IsNullOrWhiteSpace(publicKeyBase64))
        {
            return false;
        }

        try
        {
            var publicKey = Convert.FromBase64String(publicKeyBase64);
            var signature = Convert.FromBase64String(signatureBase64);
            if (publicKey.Length != Ed25519PublicKeyParameters.KeySize || signature.Length != 64)
            {
                return false;
            }

            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(publicKey, 0));
            verifier.BlockUpdate(payload, 0, payload.Length);
            return verifier.VerifySignature(signature);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return false;
        }
    }
}
