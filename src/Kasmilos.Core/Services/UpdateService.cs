using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Kasmilos.Shared;

namespace Kasmilos.Core.Services;

/// <summary>
/// Фоновая система обновлений Core: проверка подписанного manifest.json,
/// тихие критические патчи и установка по запросу UI только вне запущенных игр.
/// </summary>
public sealed class UpdateService : IDisposable
{
    public const string DefaultManifestUrl =
        "https://github.com/poseidk/Kasmilos/releases/latest/download/manifest.json";

    private const string InstallerFileName = "KasmilosSetup.exe";
    private const string UpdateDirectoryName = "Updates";
    private const string InstallerArguments = "--silent-update";
    private const long MaxManifestBytes = 256 * 1024;
    private const long MaxInstallerBytes = 200L * 1024 * 1024;
    private const int InitialCheckDelayMinSeconds = 60;
    private const int InitialCheckDelayMaxSeconds = 90;

    private static readonly SecurityIdentifier LocalSystemSid = new(WellKnownSidType.LocalSystemSid, null);

    private static readonly TimeSpan CriticalCheckInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan RegularCheckMinInterval = TimeSpan.FromDays(3);
    private static readonly TimeSpan ScheduledRetryDelay = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions ManifestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        PropertyNameCaseInsensitive = true
    };

    private sealed record PendingCriticalUpdate(UpdateManifest Manifest, string? VerifiedInstallerPath);

    private readonly ILogger<UpdateService> _logger;
    private readonly TrustedClock _clock;
    private readonly GameDetector _gameDetector;
    private readonly PolicyEngine _policyEngine;
    private readonly StateStore _stateStore;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly object _gate = new();
    private readonly string _manifestUrl;
    private readonly string _updateTempDirectory;
    private readonly string _installerPath;
    private readonly string _currentVersion;

    private CancellationToken _stoppingToken = CancellationToken.None;
    private UpdateStatus _status = UpdateStatus.Idle;
    private int _progressPercent;
    private UpdateManifest? _manifest;
    private UpdateReleaseInfo? _available;
    private string? _errorCode;
    private string? _errorMessage;
    private DateTimeOffset? _lastCheckUtc;
    private long _nextCriticalCheckTick = long.MaxValue;
    private PendingCriticalUpdate? _pendingCritical;
    private bool _pendingCriticalInProgress;
    private bool _disposed;

    public UpdateService(
        ILogger<UpdateService> logger,
        TrustedClock clock,
        GameDetector gameDetector,
        PolicyEngine policyEngine,
        StateStore stateStore)
    {
        _logger = logger;
        _clock = clock;
        _gameDetector = gameDetector;
        _policyEngine = policyEngine;
        _stateStore = stateStore;
        _manifestUrl = DefaultManifestUrl;
        _updateTempDirectory = Path.Combine(LimiterConstants.DataDirectory, UpdateDirectoryName);
        _installerPath = Path.Combine(_updateTempDirectory, InstallerFileName);
        _currentVersion = ResolveCurrentVersion();
        _lastCheckUtc = policyEngine.ReadState(state => state.LastUpdateCheckUtc);
        _httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
    }

    /// <summary>Уведомление об изменении состояния для рассылки в UI.</summary>
    public event Action<UpdateStateSnapshot>? StateChanged;

    public string CurrentVersion => _currentVersion;

    public void Start(CancellationToken stoppingToken)
    {
        var delaySeconds = Random.Shared.Next(InitialCheckDelayMinSeconds, InitialCheckDelayMaxSeconds + 1);
        lock (_gate)
        {
            _stoppingToken = stoppingToken;
            _nextCriticalCheckTick = Environment.TickCount64 + delaySeconds * 1000L;
        }

        _logger.LogInformation(
            "Update service started: current version {Version}, first critical check in {Delay}s, manifest {Url}",
            _currentVersion,
            delaySeconds,
            _manifestUrl);
    }

    public UpdateStateSnapshot GetState()
    {
        var isGameRunning = IsGameRunning();

        lock (_gate)
        {
            return new UpdateStateSnapshot
            {
                CurrentVersion = _currentVersion,
                Status = _status,
                ProgressPercent = _progressPercent,
                AvailableUpdate = _available is null ? null : CloneRelease(_available),
                IsGameRunning = isGameRunning,
                ErrorCode = _errorCode,
                ErrorMessage = _errorMessage,
                LastCheckUtc = _lastCheckUtc
            };
        }
    }

    /// <summary>Вызывается из основного тика Worker: планирует фоновые проверки и отложенный тихий патч.</summary>
    public void Tick(bool hasActiveGame)
    {
        if (_disposed)
        {
            return;
        }

        var runPending = false;
        var runScheduled = false;

        lock (_gate)
        {
            if (_pendingCritical is not null && !hasActiveGame && !_pendingCriticalInProgress)
            {
                _pendingCriticalInProgress = true;
                runPending = true;
            }

            if (Environment.TickCount64 >= _nextCriticalCheckTick)
            {
                _nextCriticalCheckTick = Environment.TickCount64 + (long)CriticalCheckInterval.TotalMilliseconds;
                runScheduled = true;
            }
        }

        if (runPending)
        {
            _ = Task.Run(RunPendingCriticalAsync, CancellationToken.None);
        }
        else if (runScheduled)
        {
            _logger.LogInformation("Scheduled critical update manifest check");
            _ = Task.Run(RunScheduledCheckAsync, CancellationToken.None);
        }
    }

    /// <summary>Проверка манифеста по запросу UI. manual=false соблюдает интервал 3 дня.</summary>
    public async Task CheckForUpdatesAsync(bool manual)
    {
        if (!manual && !IsCheckDue())
        {
            _logger.LogDebug("Skipping automatic update check: last check was less than 3 days ago");
            return;
        }

        try
        {
            if (!await _operationLock.WaitAsync(0).ConfigureAwait(false))
            {
                _logger.LogDebug("Update operation already in progress; check skipped");
                return;
            }
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            await PerformManifestCheckAsync(allowCriticalAutoInstall: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stoppingToken.IsCancellationRequested)
        {
            SetStatus(UpdateStatus.Idle, progress: 0);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Update check failed");
            SetError("check_failed", ex.Message);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    /// <summary>Запускает установку доступного обновления по запросу UI в фоне.</summary>
    public void RequestUserUpdate()
    {
        if (_disposed)
        {
            return;
        }

        _ = Task.Run(RunUserUpdateAsync, CancellationToken.None);
    }

    private async Task RunScheduledCheckAsync()
    {
        try
        {
            if (!await _operationLock.WaitAsync(0).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    _nextCriticalCheckTick = Environment.TickCount64 + (long)ScheduledRetryDelay.TotalMilliseconds;
                }

                return;
            }
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            await PerformManifestCheckAsync(allowCriticalAutoInstall: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stoppingToken.IsCancellationRequested)
        {
            SetStatus(UpdateStatus.Idle, progress: 0);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Scheduled update check failed");
            SetError("check_failed", ex.Message);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private async Task RunPendingCriticalAsync()
    {
        try
        {
            if (_stoppingToken.IsCancellationRequested)
            {
                return;
            }

            if (!await _operationLock.WaitAsync(0).ConfigureAwait(false))
            {
                return;
            }

            try
            {
                PendingCriticalUpdate? pending;
                lock (_gate)
                {
                    pending = _pendingCritical;
                }

                if (pending is null)
                {
                    return;
                }

                _logger.LogInformation(
                    "Resuming deferred critical update {Version} now that no game is running",
                    pending.Manifest.Version);

                var result = await DownloadVerifyAndLaunchAsync(
                    pending.Manifest,
                    isAutomatic: true,
                    pending.VerifiedInstallerPath).ConfigureAwait(false);

                if (result != CriticalInstallResult.WaitingForGameExit)
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_pendingCritical, pending))
                        {
                            _pendingCritical = null;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (_stoppingToken.IsCancellationRequested)
            {
                SetStatus(UpdateStatus.Idle, progress: 0);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Deferred critical update failed");
                SetError("update_failed", ex.Message);
            }
            finally
            {
                _operationLock.Release();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Pending critical update scheduling failed");
        }
        finally
        {
            lock (_gate)
            {
                _pendingCriticalInProgress = false;
            }
        }
    }

    private async Task RunUserUpdateAsync()
    {
        try
        {
            if (_stoppingToken.IsCancellationRequested)
            {
                return;
            }

            if (!await _operationLock.WaitAsync(0).ConfigureAwait(false))
            {
                _logger.LogDebug("Update operation already in progress; StartUpdate ignored");
                return;
            }

            try
            {
                if (IsGameRunning())
                {
                    _logger.LogInformation("Update requested by UI deferred: a game is running");
                    SetStatus(UpdateStatus.WaitingForGameExit, progress: 0);
                    return;
                }

                UpdateManifest? manifest;
                lock (_gate)
                {
                    manifest = _manifest;
                }

                if (manifest is null)
                {
                    manifest = await PerformManifestCheckAsync(allowCriticalAutoInstall: false).ConfigureAwait(false);
                    if (manifest is null)
                    {
                        return;
                    }
                }
                else if (!UpdateCryptography.VerifyManifestSignature(manifest))
                {
                    ClearAvailable();
                    SetError("manifest_signature_invalid", "Update manifest signature is invalid");
                    return;
                }

                await DownloadVerifyAndLaunchAsync(manifest, isAutomatic: false, verifiedInstallerPath: null)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stoppingToken.IsCancellationRequested)
            {
                SetStatus(UpdateStatus.Idle, progress: 0);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "User-requested update failed");
                SetError("update_failed", ex.Message);
            }
            finally
            {
                _operationLock.Release();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "User-requested update scheduling failed");
        }
    }

    private async Task<UpdateManifest?> PerformManifestCheckAsync(bool allowCriticalAutoInstall)
    {
        var ct = _stoppingToken;
        SetStatus(UpdateStatus.Checking, progress: 0, clearError: true);

        UpdateManifest? manifest;
        try
        {
            manifest = await FetchManifestAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch update manifest from {Url}", _manifestUrl);
            SetError("manifest_fetch_failed", ex.Message);
            return null;
        }

        if (manifest is null)
        {
            SetError("manifest_invalid", "Update manifest is empty");
            return null;
        }

        manifest.Summary ??= [];
        if (!UpdateCryptography.VerifyManifestSignature(manifest))
        {
            _logger.LogError("Rejecting update manifest: invalid Ed25519 signature");
            ClearAvailable();
            SetError("manifest_signature_invalid", "Update manifest signature is invalid");
            return null;
        }

        if (!ValidateManifest(manifest, out var validationError))
        {
            _logger.LogError("Rejecting update manifest: {Error}", validationError);
            ClearAvailable();
            SetError("manifest_invalid", validationError);
            return null;
        }

        if (!UpdateVersion.TryParse(manifest.Version, out var remoteVersion)
            || !UpdateVersion.TryParse(_currentVersion, out var currentVersion))
        {
            ClearAvailable();
            SetError("manifest_invalid", "Invalid version in update manifest");
            return null;
        }

        RecordCheckTime();

        if (remoteVersion <= currentVersion)
        {
            _logger.LogInformation(
                "No update available (current {Current}, manifest {Remote})", _currentVersion, manifest.Version);
            SetIdle();
            return null;
        }

        var release = new UpdateReleaseInfo
        {
            Version = manifest.Version,
            Severity = manifest.Severity,
            Summary = new Dictionary<string, string>(manifest.Summary),
            DownloadUrl = manifest.DownloadUrl,
            Sha256 = manifest.Sha256,
            InstallerSignature = manifest.InstallerSignature,
            ManifestSignature = manifest.ManifestSignature
        };

        lock (_gate)
        {
            _manifest = manifest;
            _available = release;
            _status = UpdateStatus.Available;
            _progressPercent = 0;
            _errorCode = null;
            _errorMessage = null;
        }

        Publish();
        _logger.LogInformation(
            "Signed update manifest accepted: version {Version}, severity {Severity}",
            manifest.Version,
            manifest.Severity);

        if (allowCriticalAutoInstall && UpdateSeverities.IsCritical(manifest.Severity))
        {
            await InstallCriticalAsync(manifest).ConfigureAwait(false);
        }

        return manifest;
    }

    private Task<CriticalInstallResult> InstallCriticalAsync(UpdateManifest manifest) =>
        DownloadVerifyAndLaunchAsync(manifest, isAutomatic: true, verifiedInstallerPath: null);

    private async Task<CriticalInstallResult> DownloadVerifyAndLaunchAsync(
        UpdateManifest manifest,
        bool isAutomatic,
        string? verifiedInstallerPath)
    {
        var ct = _stoppingToken;

        if (IsGameRunning())
        {
            _logger.LogInformation("Update {Version} deferred: a game is running", manifest.Version);
            if (isAutomatic)
            {
                lock (_gate)
                {
                    _pendingCritical = new PendingCriticalUpdate(manifest, verifiedInstallerPath);
                }
            }

            SetStatus(UpdateStatus.WaitingForGameExit, progress: 0);
            return CriticalInstallResult.WaitingForGameExit;
        }

        string installerPath;
        if (!string.IsNullOrWhiteSpace(verifiedInstallerPath) && File.Exists(verifiedInstallerPath))
        {
            installerPath = verifiedInstallerPath;
            SetStatus(UpdateStatus.Verifying, progress: 100);
        }
        else
        {
            SetStatus(UpdateStatus.Downloading, progress: 0, clearError: true);
            try
            {
                installerPath = await DownloadInstallerAsync(manifest, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to download installer from {Url}", manifest.DownloadUrl);
                SetError("download_failed", ex.Message);
                return CriticalInstallResult.Failed;
            }

            SetStatus(UpdateStatus.Verifying, progress: 100, clearError: true);
        }

        if (!VerifyInstallerFile(installerPath, manifest, out var errorCode, out var errorMessage))
        {
            _logger.LogError(
                "Rejecting downloaded installer {Path}: {Code} ({Message})",
                installerPath,
                errorCode,
                errorMessage);
            TryDeleteFile(installerPath);
            SetError(errorCode, errorMessage);
            return CriticalInstallResult.Failed;
        }

        if (IsGameRunning())
        {
            _logger.LogInformation("Game started before installer launch; update {Version} deferred", manifest.Version);
            if (isAutomatic)
            {
                lock (_gate)
                {
                    _pendingCritical = new PendingCriticalUpdate(manifest, installerPath);
                }
            }

            SetStatus(UpdateStatus.WaitingForGameExit, progress: 0);
            return CriticalInstallResult.WaitingForGameExit;
        }

        SetStatus(UpdateStatus.Installing, progress: 100, clearError: true);
        if (!TryLaunchInstaller(installerPath, out var launchError))
        {
            _logger.LogError("Failed to launch installer {Path}: {Error}", installerPath, launchError);
            TryDeleteFile(installerPath);
            SetError("installer_start_failed", launchError);
            return CriticalInstallResult.Failed;
        }

        _logger.LogInformation(
            "Installer launched silently: {Path} {Arguments}",
            installerPath,
            InstallerArguments);
        return CriticalInstallResult.Launched;
    }

    private async Task<UpdateManifest?> FetchManifestAsync(CancellationToken ct)
    {
        if (!Uri.TryCreate(_manifestUrl, UriKind.Absolute, out var manifestUri)
            || !string.Equals(manifestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Update manifest URL must use https://");
        }

        using var response = await _httpClient
            .GetAsync(manifestUri, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        EnsureHttpsResponse(response);

        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength is > MaxManifestBytes)
        {
            throw new InvalidOperationException($"Update manifest exceeds {MaxManifestBytes} bytes");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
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
            .DeserializeAsync<UpdateManifest>(buffer, ManifestJsonOptions, ct)
            .ConfigureAwait(false);
    }

    private async Task<string> DownloadInstallerAsync(UpdateManifest manifest, CancellationToken ct)
    {
        EnsureSecureUpdateDirectory();
        EnsureNotReparsePoint(_installerPath);
        var partPath = _installerPath + ".part";
        EnsureNotReparsePoint(partPath);
        TryDeleteFile(partPath);

        try
        {
            if (!Uri.TryCreate(manifest.DownloadUrl, UriKind.Absolute, out var downloadUri)
                || !string.Equals(downloadUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Update download URL must use https://");
            }

            using var response = await _httpClient
                .GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            EnsureHttpsResponse(response);

            var totalBytes = response.Content.Headers.ContentLength;
            if (totalBytes is > MaxInstallerBytes)
            {
                throw new InvalidOperationException($"Installer exceeds {MaxInstallerBytes} bytes");
            }

            long downloaded = 0;
            var lastPercent = -1;

            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = new FileStream(
                             partPath,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             81920,
                             useAsync: true))
            {
                var buffer = new byte[81920];
                while (true)
                {
                    var read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    downloaded += read;
                    if (downloaded > MaxInstallerBytes)
                    {
                        throw new InvalidOperationException($"Installer exceeds {MaxInstallerBytes} bytes");
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

                    if (totalBytes is > 0)
                    {
                        var percent = (int)Math.Clamp(downloaded * 100 / totalBytes.Value, 0, 100);
                        if (percent != lastPercent)
                        {
                            lastPercent = percent;
                            UpdateDownloadProgress(percent);
                        }
                    }
                }
            }

            File.Move(partPath, _installerPath, overwrite: true);
            UpdateDownloadProgress(100);
            return _installerPath;
        }
        catch
        {
            TryDeleteFile(partPath);
            throw;
        }
    }

    private void EnsureSecureUpdateDirectory()
    {
        EnsureNotReparsePoint(_updateTempDirectory);
        Directory.CreateDirectory(_updateTempDirectory);

        var directory = new DirectoryInfo(_updateTempDirectory);
        directory.Refresh();
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"Update directory is a reparse point: {_updateTempDirectory}");
        }

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(LocalSystemSid);
        security.AddAccessRule(new FileSystemAccessRule(
            LocalSystemSid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    private static void EnsureNotReparsePoint(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"Refusing reparse point: {path}");
            }
        }
        catch (FileNotFoundException)
        {
            // Файл ещё не создан.
        }
        catch (DirectoryNotFoundException)
        {
            // Каталог ещё не создан.
        }
    }

    private static void EnsureHttpsResponse(HttpResponseMessage response)
    {
        if (!string.Equals(
                response.RequestMessage?.RequestUri?.Scheme,
                Uri.UriSchemeHttps,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Update request redirected away from https://");
        }
    }

    private static bool VerifyInstallerFile(
        string filePath,
        UpdateManifest manifest,
        out string errorCode,
        out string errorMessage)
    {
        errorCode = string.Empty;
        errorMessage = string.Empty;

        byte[] digest;
        using (var stream = File.OpenRead(filePath))
        {
            digest = SHA256.HashData(stream);
        }

        var actualSha256 = Convert.ToHexString(digest).ToLowerInvariant();
        if (!string.Equals(actualSha256, (manifest.Sha256 ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
        {
            errorCode = "sha256_mismatch";
            errorMessage = "Installer SHA-256 does not match the manifest";
            return false;
        }

        if (!UpdateCryptography.VerifyInstallerSignature(digest, manifest.InstallerSignature))
        {
            errorCode = "installer_signature_invalid";
            errorMessage = "Installer Ed25519 signature is invalid";
            return false;
        }

        return true;
    }

    private bool TryLaunchInstaller(string installerPath, out string error)
    {
        error = string.Empty;

        try
        {
            EnsureSecureUpdateDirectory();
            EnsureNotReparsePoint(installerPath);
            _stateStore.Save(_policyEngine.State);

            var startInfo = new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = InstallerArguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(installerPath) ?? _updateTempDirectory
            };

            var process = Process.Start(startInfo);
            if (process is null)
            {
                error = "Process.Start returned null";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException
                                       or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool ValidateManifest(UpdateManifest manifest, out string error)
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

    private bool IsGameRunning() => _gameDetector.GetActiveGames().Count > 0;

    private bool IsCheckDue()
    {
        DateTimeOffset? lastCheck;
        lock (_gate)
        {
            lastCheck = _lastCheckUtc;
        }

        if (lastCheck is null)
        {
            return true;
        }

        return _clock.GetTrustedUtcNow() - lastCheck.Value >= RegularCheckMinInterval;
    }

    private void RecordCheckTime()
    {
        var nowUtc = _clock.GetTrustedUtcNow();
        _policyEngine.RecordUpdateCheck(nowUtc);
        _stateStore.Save(_policyEngine.State);

        lock (_gate)
        {
            _lastCheckUtc = nowUtc;
        }
    }

    private void SetStatus(UpdateStatus status, int? progress = null, bool clearError = false)
    {
        lock (_gate)
        {
            _status = status;
            if (progress is int value)
            {
                _progressPercent = Math.Clamp(value, 0, 100);
            }

            if (clearError)
            {
                _errorCode = null;
                _errorMessage = null;
            }
        }

        Publish();
    }

    private void UpdateDownloadProgress(int percent)
    {
        var changed = false;
        lock (_gate)
        {
            if (_status != UpdateStatus.Downloading)
            {
                return;
            }

            var clamped = Math.Clamp(percent, 0, 100);
            if (_progressPercent != clamped)
            {
                _progressPercent = clamped;
                changed = true;
            }
        }

        if (changed)
        {
            Publish();
        }
    }

    private void SetIdle()
    {
        lock (_gate)
        {
            _status = UpdateStatus.Idle;
            _progressPercent = 0;
            _available = null;
            _manifest = null;
            _errorCode = null;
            _errorMessage = null;
        }

        Publish();
    }

    private void SetError(string errorCode, string errorMessage)
    {
        lock (_gate)
        {
            _status = UpdateStatus.Error;
            _errorCode = errorCode;
            _errorMessage = errorMessage;
        }

        Publish();
    }

    private void ClearAvailable()
    {
        lock (_gate)
        {
            _manifest = null;
            _available = null;
        }
    }

    private void Publish()
    {
        var handler = StateChanged;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(GetState());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update state listener failed");
        }
    }

    private static UpdateReleaseInfo CloneRelease(UpdateReleaseInfo release) => new()
    {
        Version = release.Version,
        Severity = release.Severity,
        Summary = new Dictionary<string, string>(release.Summary),
        DownloadUrl = release.DownloadUrl,
        Sha256 = release.Sha256,
        InstallerSignature = release.InstallerSignature,
        ManifestSignature = release.ManifestSignature
    };

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // stale temp file will be overwritten on the next download
        }
    }

    private static string ResolveCurrentVersion()
    {
        var assembly = typeof(UpdateService).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plus = informational.IndexOf('+');
            var candidate = plus >= 0 ? informational[..plus] : informational;
            if (UpdateVersion.TryParse(candidate, out var parsed))
            {
                return $"{parsed.Major}.{parsed.Minor}.{parsed.Build}";
            }
        }

        var version = assembly.GetName().Version;
        return version is null
            ? "0.0.0"
            : $"{Math.Max(0, version.Major)}.{Math.Max(0, version.Minor)}.{Math.Max(0, version.Build)}";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();
    }

    private enum CriticalInstallResult
    {
        Launched,
        WaitingForGameExit,
        Failed
    }
}
