using Kasmilos.Shared;

namespace Kasmilos.Core.Services;

/// <summary>
/// Ed25519-проверка подписей системы обновлений (совместимая обертка над общей реализацией).
/// </summary>
public static class UpdateCryptography
{
    public const string UpdatePublicKeyBase64 = UpdateSignatureVerifier.UpdatePublicKeyBase64;

    public static byte[] GetCanonicalManifestPayload(UpdateManifest manifest) =>
        UpdateSignatureVerifier.GetCanonicalManifestPayload(manifest);

    public static bool VerifyManifestSignature(UpdateManifest manifest) =>
        UpdateSignatureVerifier.VerifyManifestSignature(manifest);

    public static bool VerifyManifestSignature(UpdateManifest manifest, string publicKeyBase64) =>
        UpdateSignatureVerifier.VerifyManifestSignature(manifest, publicKeyBase64);

    public static bool VerifyInstallerSignature(byte[] sha256Digest, string? signatureBase64) =>
        UpdateSignatureVerifier.VerifyInstallerSignature(sha256Digest, signatureBase64);

    public static bool VerifyInstallerSignature(byte[] sha256Digest, string? signatureBase64, string publicKeyBase64) =>
        UpdateSignatureVerifier.VerifyInstallerSignature(sha256Digest, signatureBase64, publicKeyBase64);
}
