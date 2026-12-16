using System.IO;
using System.Net.Http;
using System.Text.Json;
using Kasmilos.Shared;

namespace Kasmilos.UiAgent.Services;

/// <summary>Результат прямой проверки обновлений из UiAgent.</summary>
public sealed class UpdateCheckResult
{
    public bool Success { get; init; }

    public UpdateManifest? Manifest { get; init; }

    /// <summary>Новый релиз, только если версия манифеста строго новее текущей.</summary>
    public UpdateReleaseInfo? Release { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public bool HasUpdate => Release is not null;

    public static UpdateCheckResult Ok(UpdateManifest manifest, UpdateReleaseInfo? release) => new()
    {
        Success = true,
        Manifest = manifest,
        Release = release
    };

    public static UpdateCheckResult Failed(string errorCode, string? errorMessage) => new()
    {
        Success = false,
        ErrorCode = errorCode,
        ErrorMessage = errorMessage
    };
}

/// <summary>
/// Загружает подписанный manifest.json и проверяет его Ed25519-подпись напрямую из UiAgent,
/// не завися от состояния службы Kasmilos.Core.
/// </summary>
public sealed class UpdateChecker : IDisposable
{
    public const string DefaultManifestUrl =
        "https://github.com/poseidk/Kasmilos/releases/latest/download/manifest.json";

    private const long MaxManifestBytes = 256 * 1024;

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions ManifestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _manifestUrl;
    private readonly string _publicKeyBase64;

    public UpdateChecker()
        : this(CreateDefaultHttpClient(), DefaultManifestUrl, UpdateSignatureVerifier.UpdatePublicKeyBase64, ownsHttpClient: true)
    {
    }

    public UpdateChecker(string manifestUrl)
        : this(CreateDefaultHttpClient(), manifestUrl, UpdateSignatureVerifier.UpdatePublicKeyBase64, ownsHttpClient: true)
    {
    }

    public UpdateChecker(
        HttpClient httpClient,
        string manifestUrl = DefaultManifestUrl,
        string? publicKeyBase64 = null)
        : this(
            httpClient,
            manifestUrl,
            publicKeyBase64 ?? UpdateSignatureVerifier.UpdatePublicKeyBase64,
            ownsHttpClient: false)
    {
    }

    private UpdateChecker(
        HttpClient httpClient,
        string manifestUrl,
        string publicKeyBase64,
        bool ownsHttpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _manifestUrl = manifestUrl;
        _publicKeyBase64 = publicKeyBase64;
        _ownsHttpClient = ownsHttpClient;
    }

    public string ManifestUrl => _manifestUrl;

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(
        string currentVersion,
        CancellationToken cancellationToken = default)
    {
        UpdateManifest? manifest;
        try
        {
            manifest = await FetchManifestAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return UpdateCheckResult.Failed("manifest_fetch_failed", ex.Message);
        }

        if (manifest is null)
        {
            return UpdateCheckResult.Failed("manifest_invalid", "Update manifest is empty");
        }

        manifest.Summary ??= [];
        if (!UpdateSignatureVerifier.VerifyManifestSignature(manifest, _publicKeyBase64))
        {
            return UpdateCheckResult.Failed("manifest_signature_invalid", "Update manifest signature is invalid");
        }

        if (!ValidateManifest(manifest, out var validationError))
        {
            return UpdateCheckResult.Failed("manifest_invalid", validationError);
        }

        if (!UpdateVersion.TryParse(manifest.Version, out var remoteVersion)
            || !UpdateVersion.TryParse(currentVersion, out var current))
        {
            return UpdateCheckResult.Failed("manifest_invalid", "Invalid version in update manifest");
        }

        UpdateReleaseInfo? release = null;
        if (remoteVersion > current)
        {
            release = new UpdateReleaseInfo
            {
                Version = manifest.Version,
                Severity = manifest.Severity,
                Summary = new Dictionary<string, string>(manifest.Summary),
                DownloadUrl = manifest.DownloadUrl,
                Sha256 = manifest.Sha256,
                InstallerSignature = manifest.InstallerSignature,
                ManifestSignature = manifest.ManifestSignature
            };
        }

        return UpdateCheckResult.Ok(manifest, release);
    }

    public async Task<UpdateManifest?> FetchManifestAsync(CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(_manifestUrl, UriKind.Absolute, out var manifestUri)
            || !string.Equals(manifestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Update manifest URL must use https://");
        }

        using var response = await _httpClient
            .GetAsync(manifestUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        EnsureHttpsResponse(response, manifestUri);

        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength is > MaxManifestBytes)
        {
            throw new InvalidOperationException($"Update manifest exceeds {MaxManifestBytes} bytes");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            if (buffer.Length + read > MaxManifestBytes)
            {
                throw new InvalidOperationException($"Update manifest exceeds {MaxManifestBytes} bytes");
            }

            buffer.Write(chunk, 0, read);
        }

        buffer.Position = 0;
        return await JsonSerializer
            .DeserializeAsync<UpdateManifest>(buffer, ManifestJsonOptions, cancellationToken)
            .ConfigureAwait(false);
    }

    public static bool ValidateManifest(UpdateManifest manifest, out string error)
    {
        error = string.Empty;

        if (!UpdateVersion.TryParse(manifest.Version, out _))
        {
            error = "Invalid or missing version";
            return false;
        }

        if (!UpdateSeverities.IsValid(manifest.Severity))
        {
            error = "Invalid severity";
            return false;
        }

        if (!Uri.TryCreate(manifest.DownloadUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "Invalid downloadUrl";
            return false;
        }

        var sha256 = manifest.Sha256?.Trim() ?? string.Empty;
        if (sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
        {
            error = "Invalid sha256";
            return false;
        }

        try
        {
            var signature = Convert.FromBase64String(manifest.InstallerSignature);
            if (signature.Length != 64)
            {
                error = "Invalid installerSignature";
                return false;
            }
        }
        catch (FormatException)
        {
            error = "Invalid installerSignature";
            return false;
        }

        return true;
    }

    private static HttpClient CreateDefaultHttpClient() => new() { Timeout = DefaultTimeout };

    private static void EnsureHttpsResponse(HttpResponseMessage response, Uri fallbackUri)
    {
        var finalUri = response.RequestMessage?.RequestUri ?? fallbackUri;
        if (!string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Update request redirected away from https://");
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
