using System.Net;
using System.Net.Http;
using System.Text;
using Kasmilos.Shared;
using Kasmilos.UiAgent.Services;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Kasmilos.Tests;

public class UpdateCheckerTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(_responder(request));
    }

    private static (string PublicKeyBase64, string PrivateKeyBase64) GenerateKeyPair()
    {
        var generator = new Ed25519KeyPairGenerator();
        generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var pair = generator.GenerateKeyPair();
        var publicKey = (Ed25519PublicKeyParameters)pair.Public;
        var privateKey = (Ed25519PrivateKeyParameters)pair.Private;
        return (Convert.ToBase64String(publicKey.GetEncoded()), Convert.ToBase64String(privateKey.GetEncoded()));
    }

    private static string Sign(byte[] data, string privateKeyBase64)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(Convert.FromBase64String(privateKeyBase64), 0));
        signer.BlockUpdate(data, 0, data.Length);
        return Convert.ToBase64String(signer.GenerateSignature());
    }

    private static UpdateManifest CreateManifest(string version, string privateKeyBase64)
    {
        var manifest = new UpdateManifest
        {
            Version = version,
            Severity = UpdateSeverities.Optional,
            DownloadUrl = "https://example.com/KasmilosSetup.exe",
            Sha256 = new string('a', 64),
            InstallerSignature = Convert.ToBase64String(new byte[64]),
            Summary = new Dictionary<string, string>
            {
                [LanguageConstants.Russian] = "Обновление",
                [LanguageConstants.English] = "Update"
            }
        };

        manifest.ManifestSignature = Sign(UpdateSignatureVerifier.GetCanonicalManifestPayload(manifest), privateKeyBase64);
        return manifest;
    }

    private static UpdateChecker CreateChecker(string manifestJson, string publicKeyBase64) =>
        new(
            new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
            })),
            UpdateChecker.DefaultManifestUrl,
            publicKeyBase64);

    [Fact]
    public void UpdateVersion_ComparesNumerically()
    {
        Assert.True(UpdateVersion.TryParse("0.9.0", out var v090));
        Assert.True(UpdateVersion.TryParse("0.9.1", out var v091));
        Assert.True(UpdateVersion.TryParse("0.10.0", out var v0100));
        Assert.True(UpdateVersion.TryParse("1.0.0", out var v100));
        Assert.True(UpdateVersion.TryParse("v0.10.0", out var v0100Prefixed));

        Assert.True(v090 < v091);
        Assert.True(v091 < v0100);
        Assert.True(v0100 < v100);
        Assert.False(v091 > v0100);
        Assert.Equal(v0100, v0100Prefixed);
        Assert.Equal(0, v091.CompareTo(v091));
    }

    [Fact]
    public async Task CheckForUpdatesAsync_SignedNewerManifest_ReturnsRelease()
    {
        var (publicKey, privateKey) = GenerateKeyPair();
        var manifest = CreateManifest("1.2.0", privateKey);
        var json = System.Text.Json.JsonSerializer.Serialize(manifest);

        using var checker = CreateChecker(json, publicKey);
        var result = await checker.CheckForUpdatesAsync("1.0.0");

        Assert.True(result.Success);
        Assert.NotNull(result.Release);
        Assert.Equal("1.2.0", result.Release!.Version);
        Assert.Equal(UpdateSeverities.Optional, result.Release.Severity);
        Assert.Equal(manifest.ManifestSignature, result.Release.ManifestSignature);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_SignedSameVersion_ReturnsSuccessWithoutRelease()
    {
        var (publicKey, privateKey) = GenerateKeyPair();
        var manifest = CreateManifest("1.0.0", privateKey);
        var json = System.Text.Json.JsonSerializer.Serialize(manifest);

        using var checker = CreateChecker(json, publicKey);
        var result = await checker.CheckForUpdatesAsync("1.0.0");

        Assert.True(result.Success);
        Assert.Null(result.Release);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_InvalidSignature_ReturnsSignatureError()
    {
        var (publicKey, privateKey) = GenerateKeyPair();
        var (otherPublicKey, _) = GenerateKeyPair();
        var manifest = CreateManifest("1.2.0", privateKey);
        var json = System.Text.Json.JsonSerializer.Serialize(manifest);

        using var checker = CreateChecker(json, otherPublicKey);
        var result = await checker.CheckForUpdatesAsync("1.0.0");

        Assert.False(result.Success);
        Assert.Equal("manifest_signature_invalid", result.ErrorCode);
        Assert.Null(result.Release);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_HttpError_ReturnsFetchError()
    {
        using var checker = new UpdateChecker(
            new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))),
            UpdateChecker.DefaultManifestUrl,
            Convert.ToBase64String(new byte[32]));
        var result = await checker.CheckForUpdatesAsync("1.0.0");

        Assert.False(result.Success);
        Assert.Equal("manifest_fetch_failed", result.ErrorCode);
    }
}
