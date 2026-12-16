using System.Text.Json.Serialization;

namespace Kasmilos.Shared;

public static class UpdateSeverities
{
    public const string Optional = "optional";
    public const string Major = "major";
    public const string Critical = "critical";

    public static bool IsValid(string? value) =>
        value is Optional or Major or Critical;

    public static bool IsCritical(string? value) =>
        string.Equals(value, Critical, StringComparison.Ordinal);
}

/// <summary>
/// Signed update manifest (manifest.json).
/// JSON property names are fixed by contract and match tools/sign-release.py.
/// </summary>
public sealed class UpdateManifest
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("severity")]
    public string Severity { get; set; } = UpdateSeverities.Optional;

    [JsonPropertyName("downloadUrl")]
    public string DownloadUrl { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>Ed25519 signature of the installer's 32-byte SHA-256 digest (Base64).</summary>
    [JsonPropertyName("installerSignature")]
    public string InstallerSignature { get; set; } = string.Empty;

    /// <summary>Ed25519 signature of the canonical manifest payload (Base64).</summary>
    [JsonPropertyName("manifestSignature")]
    public string ManifestSignature { get; set; } = string.Empty;

    [JsonPropertyName("summary")]
    public Dictionary<string, string> Summary { get; set; } = [];
}

/// <summary>A verified release shown in the UI.</summary>
public sealed class UpdateReleaseInfo
{
    public string Version { get; set; } = string.Empty;
    public string Severity { get; set; } = UpdateSeverities.Optional;
    public Dictionary<string, string> Summary { get; set; } = [];

    public string DownloadUrl { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public string InstallerSignature { get; set; } = string.Empty;
    public string ManifestSignature { get; set; } = string.Empty;
}

public enum UpdateStatus
{
    Idle,
    Checking,
    Available,
    Downloading,
    Verifying,
    Installing,
    WaitingForGameExit,
    Error
}

/// <summary>Update system state snapshot for Core → UiAgent IPC.</summary>
public sealed class UpdateStateSnapshot
{
    public string CurrentVersion { get; set; } = "0.0.0";

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public UpdateStatus Status { get; set; } = UpdateStatus.Idle;

    /// <summary>Download progress, 0..100.</summary>
    public int ProgressPercent { get; set; }

    public UpdateReleaseInfo? AvailableUpdate { get; set; }

    public bool IsGameRunning { get; set; }

    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }

    /// <summary>Time of the last successful manifest check (UTC).</summary>
    public DateTimeOffset? LastCheckUtc { get; set; }
}

public static class UpdateVersion
{
    /// <summary>Parses versions like "1.0.1" / "v1.0.1" into four normalized components.</summary>
    public static bool TryParse(string? value, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.Trim();
        if (text.StartsWith('v') || text.StartsWith('V'))
        {
            text = text[1..];
        }

        var dash = text.IndexOf('-');
        if (dash >= 0)
        {
            text = text[..dash];
        }

        var parts = text.Split('.');
        if (parts.Length is < 2 or > 4)
        {
            return false;
        }

        var numbers = new int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out var n) || n < 0)
            {
                return false;
            }

            numbers[i] = n;
        }

        version = new Version(numbers[0], numbers[1], numbers[2], numbers[3]);
        return true;
    }
}
