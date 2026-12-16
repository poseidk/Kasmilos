using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kasmilos.Shared;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;

namespace Kasmilos.Core.Services;

/// <summary>
/// Detects running games: an initial process snapshot plus a kernel ETW session
/// for ProcessStart/ProcessStop events.
/// </summary>
public sealed class GameDetector : IDisposable
{
    private const string EtwSessionName = "Kasmilos_ProcessEtw";
    private const string SteamLibraryFoldersVdf = @"C:\Program Files (x86)\Steam\steamapps\libraryfolders.vdf";
    private const string EpicManifestsDir = @"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests";

    private const string ReasonSession0 = "SESSION_0";
    private const string ReasonWebSubprocess = "WEB_SUBPROCESS";
    private const string ReasonAntiCheat = "ANTI_CHEAT";
    private const string ReasonIgnoredProcess = "IGNORED_PROCESS";
    private const string ReasonForbiddenLocation = "FORBIDDEN_LOCATION";
    private const string ReasonUtilitySubdirectory = "UTILITY_SUBDIRECTORY";
    private const string ReasonGameRoot = "GAME_ROOT";
    private const string ReasonGameMarker = "GAME_MARKER";
    private const string ReasonNoMatch = "NO_MATCH";

    private const string DecisionAccepted = "ACCEPTED";
    private const string DecisionRejected = "REJECTED";

    private static readonly string[] WebSubprocessFlags =
    [
        "--type=renderer", "--type=gpu-process", "--type=utility",
        "--type=crashpad-handler", "--type=zygote", "--type=broker", "--type=ppapi"
    ];
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private static readonly Regex PathValueRegex = new("\"path\"\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ILogger<GameDetector> _logger;
    private readonly HashSet<string> _ignoredNames = new(LimiterConstants.IgnoredProcessNames, StringComparer.OrdinalIgnoreCase);
    private readonly string[] _ignoredPrefixes = LimiterConstants.IgnoredProcessPrefixes;
    private const long MarkerCacheTtlMs = 30_000;

    private readonly ConcurrentDictionary<int, string> _activeGames = new();
    private readonly ConcurrentDictionary<string, (bool Result, long CheckedAt)> _markerCache =
        new(StringComparer.OrdinalIgnoreCase);

    // Detection order drives which game becomes the primary session: the first one launched.
    private readonly ConcurrentDictionary<int, long> _gameOrder = new();
    private long _nextGameOrder;

    // Roots are published as an immutable snapshot list and swapped atomically,
    // so the ETW thread and the folder-update path never contend.
    private readonly object _rootsGate = new();
    private readonly HashSet<string> _customRoots = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<string> _builtInRoots = [];
    private volatile IReadOnlyList<string> _gameRoots = [];

    private const int FallbackPollIntervalMs = 3_000;
    private const long EtwStableSessionMs = 30_000;
    private static readonly int[] EtwRestartBackoffMs = [2_000, 5_000, 15_000, 30_000];

    private TraceEventSession? _session;
    private Thread? _etwThread;
    private Timer? _fallbackPollTimer;
    private volatile bool _etwActive;
    private volatile bool _disposed;

    public GameDetector(ILogger<GameDetector> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// New game process: (PID, full path). Raised from the ETW thread right after detection.
    /// </summary>
    public event Action<int, string>? GameProcessStarted;

    public IReadOnlyList<string> GameRoots => _gameRoots;

    /// <summary>Built-in game roots (C:\Games, GOG, Steam, Epic), excluding user custom folders.</summary>
    public IReadOnlyList<string> BuiltInRoots => _builtInRoots;

    /// <summary>
    /// Live update of custom game folders without restarting the service.
    /// Thread-safe: may be called from PipeServer/Worker concurrently with the ETW thread.
    /// </summary>
    public void UpdateCustomRoots(IEnumerable<string> customRoots)
    {
        lock (_rootsGate)
        {
            _customRoots.Clear();
            foreach (var root in customRoots)
            {
                var normalized = NormalizeRoot(root, out var reason);
                if (normalized is null)
                {
                    _logger.LogWarning("Skipping invalid custom game root: {Path} ({Reason})", root, reason);
                    continue;
                }

                _customRoots.Add(normalized);
            }

            _gameRoots = BuildCombinedRoots(_builtInRoots, _customRoots);
        }

        _logger.LogInformation("Game roots updated ({BuiltIn} built-in + {Custom} custom):",
            _builtInRoots.Count, _customRoots.Count);
        foreach (var root in _gameRoots)
        {
            _logger.LogInformation("  {Root}", root);
        }
    }

    /// <summary>
    /// Collects game folders, scans already running processes, and starts ETW.
    /// </summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_rootsGate)
        {
            _builtInRoots = CollectGameRoots();
            _gameRoots = BuildCombinedRoots(_builtInRoots, _customRoots);
        }

        _logger.LogInformation("Game roots ({Count}):", _gameRoots.Count);
        foreach (var root in _gameRoots)
        {
            _logger.LogInformation("  {Root}", root);
        }

        ScanRunningProcesses();

        _etwThread = new Thread(EtwThreadMain)
        {
            IsBackground = true,
            Name = "Kasmilos-ProcessEtw"
        };
        _etwThread.Start();

        _fallbackPollTimer = new Timer(
            _ => FallbackPollTick(), null, FallbackPollIntervalMs, FallbackPollIntervalMs);
    }

    public IReadOnlyList<(int Pid, string Path)> GetActiveGames() =>
        _activeGames
            .Select(kv => (Pid: kv.Key, Path: kv.Value, Order: _gameOrder.GetValueOrDefault(kv.Key, long.MaxValue)))
            .OrderBy(game => game.Order)
            .Select(game => (game.Pid, game.Path))
            .ToList();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _fallbackPollTimer?.Dispose();
        _fallbackPollTimer = null;

        try
        {
            _session?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error disposing ETW session");
        }

        _etwThread?.Join(TimeSpan.FromSeconds(3));
        _activeGames.Clear();
    }

    private IReadOnlyList<string> CollectGameRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in LimiterConstants.DefaultGameRoots)
        {
            AddRoot(roots, root);
        }

        foreach (var steamLibrary in ReadSteamLibraryPaths())
        {
            AddRoot(roots, Path.Combine(steamLibrary, "steamapps", "common"));
        }

        foreach (var epicLibrary in ReadEpicManifestInstallLocations())
        {
            if (IsEpicLauncherInstallLocation(epicLibrary))
            {
                _logger.LogDebug("Skipping Epic Games Launcher install location: {Path}", epicLibrary);
                continue;
            }

            AddRoot(roots, epicLibrary);
        }

        return roots.ToList();
    }

    private static IReadOnlyList<string> BuildCombinedRoots(
        IEnumerable<string> builtInRoots, IEnumerable<string> customRoots)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in builtInRoots)
        {
            roots.Add(root);
        }

        foreach (var root in customRoots)
        {
            roots.Add(root);
        }

        return roots.ToList();
    }

    private void AddRoot(HashSet<string> roots, string path)
    {
        var normalized = NormalizeRoot(path, out var reason);
        if (normalized is null)
        {
            _logger.LogWarning("Skipping invalid game root: {Path} ({Reason})", path, reason);
            return;
        }

        roots.Add(normalized);
    }

    private IEnumerable<string> ReadSteamLibraryPaths()
    {
        string[] lines;
        try
        {
            if (!File.Exists(SteamLibraryFoldersVdf))
            {
                _logger.LogInformation("Steam libraryfolders.vdf not found at {Path}", SteamLibraryFoldersVdf);
                return [];
            }

            using var stream = new FileStream(
                SteamLibraryFoldersVdf, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length > GamePathGuard.MaxSteamLibraryFoldersVdfBytes)
            {
                _logger.LogWarning(
                    "Skipping {Path}: size {Size} bytes exceeds limit of {Limit} bytes",
                    SteamLibraryFoldersVdf, stream.Length, GamePathGuard.MaxSteamLibraryFoldersVdfBytes);
                return [];
            }

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var readLines = new List<string>();
            while (reader.ReadLine() is { } line)
            {
                readLines.Add(line);
            }

            lines = readLines.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to read {Path}", SteamLibraryFoldersVdf);
            return [];
        }

        var paths = new List<string>();
        foreach (var line in lines)
        {
            foreach (Match match in PathValueRegex.Matches(line))
            {
                // Backslashes are escaped in VDF: "D:\\SteamLibrary"
                paths.Add(match.Groups[1].Value.Replace(@"\\", @"\"));
            }
        }

        _logger.LogInformation("Steam libraries found in libraryfolders.vdf: {Count}", paths.Count);
        return paths;
    }

    private IEnumerable<string> ReadEpicManifestInstallLocations()
    {
        string[] files;
        try
        {
            if (!Directory.Exists(EpicManifestsDir))
            {
                _logger.LogInformation("Epic manifests directory not found at {Path}", EpicManifestsDir);
                return [];
            }

            files = Directory.GetFiles(EpicManifestsDir, "*.item");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to enumerate Epic manifests at {Path}", EpicManifestsDir);
            return [];
        }

        var locations = new List<string>();
        foreach (var file in files)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(file));
                if (document.RootElement.TryGetProperty("InstallLocation", out var location)
                    && location.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(location.GetString()))
                {
                    locations.Add(location.GetString()!);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.LogDebug(ex, "Skipping unreadable Epic manifest {Path}", file);
            }
        }

        _logger.LogInformation("Epic install locations found in manifests: {Count}", locations.Count);
        return locations;
    }

    private static string? NormalizeRoot(string path, out string? reason) =>
        GamePathGuard.TryNormalizeRoot(path, out reason);

    private static bool IsEpicLauncherInstallLocation(string path)
    {
        var normalized = Path.TrimEndingDirectorySeparator(path);
        var launcherName = Path.GetFileName(normalized);
        if (!string.Equals(launcherName, "Launcher", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parentName = Path.GetFileName(Path.GetDirectoryName(normalized));
        return string.Equals(parentName, "Epic Games", StringComparison.OrdinalIgnoreCase);
    }

    private void ScanRunningProcesses(bool initial = true)
    {
        var candidates = new List<(int Pid, string? Path, DateTime StartedAt)>();

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (IsIgnoredProcess(process.ProcessName))
                    {
                        var ignoredSession = TryGetSessionId(process.Id, out var ignoredSessionId) ? ignoredSessionId : (uint?)null;
                        LogDecision(
                            process.Id,
                            process.ProcessName,
                            null,
                            ignoredSession,
                            DecisionRejected,
                            ReasonIgnoredProcess);
                        continue;
                    }

                    candidates.Add((process.Id, TryGetProcessPath(process.Id), GetStartTime(process)));
                }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
                {
                    // Process already exited or is inaccessible; skip it.
                }
            }
        }

        // Detection order picks the primary game, so already running games are ordered
        // by start time as if ETW had observed their launch.
        foreach (var candidate in candidates.OrderBy(c => c.StartedAt))
        {
            TrackCandidate(candidate.Pid, candidate.Path);
        }

        if (initial)
        {
            _logger.LogInformation("Initial scan found {Count} running game process(es)", _activeGames.Count);
        }
        else
        {
            _logger.LogDebug("Fallback poll found {Count} running game process(es)", _activeGames.Count);
        }
    }

    private static DateTime GetStartTime(Process process)
    {
        try
        {
            return process.StartTime;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or Win32Exception or UnauthorizedAccessException)
        {
            return DateTime.MaxValue;
        }
    }

    private void EtwThreadMain()
    {
        var attempt = 0;

        while (!_disposed)
        {
            long startedAt = 0;
            try
            {
                using (var staleSession = TraceEventSession.GetActiveSession(EtwSessionName))
                {
                    if (staleSession is not null)
                    {
                        _logger.LogWarning("Disposing stale ETW session '{Session}'", EtwSessionName);
                        staleSession.Dispose();
                    }
                }

                using var session = new TraceEventSession(EtwSessionName) { StopOnDispose = true };
                session.EnableKernelProvider(KernelTraceEventParser.Keywords.Process);
                session.Source.Kernel.ProcessStart += OnProcessStart;
                session.Source.Kernel.ProcessStop += OnProcessStop;

                _session = session;
                _etwActive = true;
                startedAt = Environment.TickCount64;
                _logger.LogInformation("ETW kernel process session '{Session}' started", EtwSessionName);

                session.Source.Process();

                _etwActive = false;
                _session = null;
                if (_disposed)
                {
                    break;
                }

                _logger.LogWarning(
                    "ETW process session ended unexpectedly; restarting (fallback polling active)");
                SleepBeforeEtwRestart(EtwRestartBackoffMs[0]);
            }
            catch (Exception ex)
            {
                _etwActive = false;
                _session = null;
                if (_disposed)
                {
                    break;
                }

                if (startedAt != 0 && Environment.TickCount64 - startedAt >= EtwStableSessionMs)
                {
                    attempt = 0;
                }

                var delayMs = EtwRestartBackoffMs[Math.Min(attempt, EtwRestartBackoffMs.Length - 1)];
                attempt++;
                _logger.LogError(
                    ex, "ETW process tracking failed; restarting in {DelayMs} ms (fallback polling active)", delayMs);
                SleepBeforeEtwRestart(delayMs);
            }
        }

        _etwActive = false;
        _session = null;
    }

    private void SleepBeforeEtwRestart(int delayMs)
    {
        var deadline = Environment.TickCount64 + delayMs;
        while (!_disposed)
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                break;
            }

            Thread.Sleep((int)Math.Min(remaining, 500));
        }
    }

    /// <summary>
    /// Fallback polling when the ETW session is inactive or crashed, so the service does
    /// not silently fail open.
    /// </summary>
    private void FallbackPollTick()
    {
        if (_disposed || _etwActive)
        {
            return;
        }

        try
        {
            foreach (var (pid, path) in _activeGames.ToArray())
            {
                var currentPath = TryGetProcessPath(pid);
                if (currentPath is not null && string.Equals(currentPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (_activeGames.TryRemove(pid, out _))
                {
                    _gameOrder.TryRemove(pid, out _);
                    _logger.LogDebug("Game process exited (fallback poll): PID={Pid} ({Path})", pid, path);
                }
            }

            ScanRunningProcesses(initial: false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Fallback process polling failed");
        }
    }

    private void OnProcessStart(ProcessTraceData data)
    {
        try
        {
            // ImageFileName often holds only the file name, so resolve the full path.
            var path = TryGetProcessPath(data.ProcessID);
            if (path is null && !string.IsNullOrEmpty(data.ImageFileName) && Path.IsPathRooted(data.ImageFileName))
            {
                path = data.ImageFileName;
            }

            TrackCandidate(data.ProcessID, path, data.CommandLine);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to handle ProcessStart for PID {Pid}", data.ProcessID);
        }
    }

    private void OnProcessStop(ProcessTraceData data)
    {
        if (_activeGames.TryRemove(data.ProcessID, out var path))
        {
            _gameOrder.TryRemove(data.ProcessID, out _);
            _logger.LogDebug("Game process exited: PID={Pid} ({Path})", data.ProcessID, path);
        }
    }

    private void TrackCandidate(int pid, string? path, string? commandLine = null)
    {
        var hasSession = TryGetSessionId(pid, out var sessionId);
        uint? session = hasSession ? sessionId : null;
        var processName = GetProcessNameForLog(path);

        if (hasSession && sessionId == 0)
        {
            LogDecision(pid, processName, path, session, DecisionRejected, ReasonSession0);
            return;
        }

        if (!string.IsNullOrEmpty(commandLine) && IsWebSubprocessCommandLine(commandLine))
        {
            LogDecision(pid, processName, path, session, DecisionRejected, ReasonWebSubprocess);
            return;
        }

        if (!EvaluateGameExecutable(path, out var reason))
        {
            LogDecision(pid, processName, path, session, DecisionRejected, reason);
            return;
        }

        if (_activeGames.TryAdd(pid, path!))
        {
            _gameOrder[pid] = Interlocked.Increment(ref _nextGameOrder);
            LogDecision(pid, processName, path, session, DecisionAccepted, reason);
            GameProcessStarted?.Invoke(pid, path!);
        }
    }

    private static string? GetProcessNameForLog(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        try
        {
            return Path.GetFileName(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private void LogDecision(
        int pid,
        string? process,
        string? path,
        uint? sessionId,
        string decision,
        string reason)
    {
        _logger.LogDebug(
            "GameDetector decision: PID={Pid} Process={Process} Path={Path} SessionId={SessionId} Decision={Decision} Reason={Reason}",
            pid,
            process ?? string.Empty,
            path ?? string.Empty,
            sessionId?.ToString() ?? "unknown",
            decision,
            reason);
    }

    /// <summary>
    /// True if the command line marks a browser/Electron child process (Chromium --type=...)
    /// rather than a game launched on its own.
    /// </summary>
    public bool IsWebSubprocessCommandLine(string? commandLine)
    {
        if (string.IsNullOrEmpty(commandLine))
        {
            return false;
        }

        foreach (var flag in WebSubprocessFlags)
        {
            var index = 0;
            while ((index = commandLine.IndexOf(flag, index, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                var end = index + flag.Length;
                var startsAtBoundary = index == 0 || commandLine[index - 1] == ' ';
                var endsAtBoundary = end == commandLine.Length || commandLine[end] == ' ';
                if (startsAtBoundary && endsAtBoundary)
                {
                    return true;
                }

                index = end;
            }
        }

        return false;
    }

    /// <summary>
    /// True if the executable can be treated as a game: a path is given, it is not anti-cheat
    /// or an ignored/helper/non-game name, and the path passes <see cref="IsGamePath"/>.
    /// </summary>
    public bool IsEligibleGameExecutable(string? fullPath) => EvaluateGameExecutable(fullPath, out _);

    private bool EvaluateGameExecutable(string? fullPath, out string reason)
    {
        reason = ReasonNoMatch;
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        if (LimiterConstants.IsAntiCheatProcess(fullPath))
        {
            reason = ReasonAntiCheat;
            return false;
        }

        string fileName;
        try
        {
            fileName = Path.GetFileNameWithoutExtension(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            reason = ReasonNoMatch;
            return false;
        }

        if (string.IsNullOrEmpty(fileName) || IsIgnoredProcess(fileName))
        {
            reason = ReasonIgnoredProcess;
            return false;
        }

        return IsGamePath(fullPath, out reason);
    }

    /// <summary>
    /// Process name without .exe, lowercased: exact match against <see cref="LimiterConstants.IgnoredProcessNames"/>,
    /// prefix from <see cref="LimiterConstants.IgnoredProcessPrefixes"/>, substring from
    /// <see cref="LimiterConstants.IgnoredProcessSubstrings"/>, or suffix from
    /// <see cref="LimiterConstants.IgnoredProcessSuffixes"/>.
    /// </summary>
    private bool IsIgnoredProcess(string nameWithoutExtension)
    {
        var name = nameWithoutExtension.ToLowerInvariant();

        if (_ignoredNames.Contains(name))
        {
            return true;
        }

        foreach (var prefix in _ignoredPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (var substring in LimiterConstants.IgnoredProcessSubstrings)
        {
            if (name.Contains(substring, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (var suffix in LimiterConstants.IgnoredProcessSuffixes)
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsGamePath(string fullPath, out string reason)
    {
        reason = ReasonNoMatch;
        string canonicalPath;
        try
        {
            canonicalPath = GamePathGuard.ResolveCanonicalPath(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (GamePathGuard.IsForbiddenGameLocation(canonicalPath, out var forbiddenReason))
        {
            _logger.LogDebug("Ignoring process in forbidden location ({Reason}): {Path}", forbiddenReason, canonicalPath);
            reason = ReasonForbiddenLocation;
            return false;
        }

        if (GamePathGuard.IsUtilitySubdirectory(canonicalPath))
        {
            reason = ReasonUtilitySubdirectory;
            return false;
        }

        var roots = _gameRoots;
        foreach (var root in roots)
        {
            if (canonicalPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                reason = ReasonGameRoot;
                return true;
            }
        }

        if (HasGameMarkersNear(canonicalPath))
        {
            reason = ReasonGameMarker;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Generic game detection outside known roots: engine-specific markers in the .exe
    /// folder and general markers/SDKs in the .exe folder or one level up.
    /// Shared containers (Program Files, Users, AppData, Temp, etc.) are never scanned.
    /// </summary>
    private bool HasGameMarkersNear(string fullPath)
    {
        string? directory;
        try
        {
            directory = Path.GetDirectoryName(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (string.IsNullOrEmpty(directory))
        {
            return false;
        }

        if (!GamePathGuard.IsSharedContainerDirectory(directory))
        {
            var exeName = Path.GetFileNameWithoutExtension(fullPath);
            try
            {
                if (!string.IsNullOrEmpty(exeName)
                    && Directory.Exists(Path.Combine(directory, $"{exeName}_Data")))
                {
                    return true;
                }

                var pckPath = Path.ChangeExtension(fullPath, ".pck");
                if (!string.IsNullOrEmpty(pckPath) && File.Exists(pckPath))
                {
                    return true;
                }

                if (PaksDirectoryContainsPak(Path.Combine(directory, "Content", "Paks")))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or System.Security.SecurityException or ArgumentException
                                           or NotSupportedException)
            {
                _logger.LogDebug(ex, "Engine-specific marker scan failed for {Path}", fullPath);
            }

            if (DirectoryHasGameMarkers(directory))
            {
                return true;
            }
        }

        string? parent;
        try
        {
            parent = Directory.GetParent(directory)?.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or System.Security.SecurityException)
        {
            return false;
        }

        if (parent is null || GamePathGuard.IsSharedContainerDirectory(parent))
        {
            return false;
        }

        if (PaksDirectoryContainsPak(Path.Combine(parent, "Content", "Paks")))
        {
            return true;
        }

        return DirectoryHasGameMarkers(parent);
    }

    private static bool PaksDirectoryContainsPak(string paksDirectory)
    {
        try
        {
            if (!Directory.Exists(paksDirectory))
            {
                return false;
            }

            return Directory.EnumerateFiles(paksDirectory, "*.pak", SearchOption.TopDirectoryOnly).Any()
                || Directory.EnumerateFiles(paksDirectory, "*.ucas", SearchOption.TopDirectoryOnly).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or System.Security.SecurityException or ArgumentException
                                       or NotSupportedException)
        {
            return false;
        }
    }

    private bool DirectoryHasGameMarkers(string directory)
    {
        var now = Environment.TickCount64;
        if (_markerCache.TryGetValue(directory, out var cached)
            && now - cached.CheckedAt < MarkerCacheTtlMs)
        {
            return cached.Result;
        }

        var result = false;
        try
        {
            foreach (var marker in LimiterConstants.GameMarkerFiles)
            {
                if (File.Exists(Path.Combine(directory, marker)))
                {
                    result = true;
                    break;
                }
            }

            if (!result)
            {
                foreach (var pattern in LimiterConstants.GameMarkerFilePatterns)
                {
                    if (Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly).Any())
                    {
                        result = true;
                        break;
                    }
                }
            }

            if (!result)
            {
                foreach (var pattern in LimiterConstants.GameMarkerDirectoryPatterns)
                {
                    if (Directory.EnumerateDirectories(directory, pattern, SearchOption.TopDirectoryOnly).Any())
                    {
                        result = true;
                        break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or System.Security.SecurityException or ArgumentException
                                       or NotSupportedException)
        {
            _logger.LogDebug(ex, "Game marker scan failed for {Directory}", directory);
            result = false;
        }

        _markerCache[directory] = (result, now);
        return result;
    }

    private static string? TryGetProcessPath(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }

        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var buffer = new StringBuilder(1024);
            uint size = (uint)buffer.Capacity;
            return QueryFullProcessImageNameW(handle, 0, buffer, ref size)
                ? buffer.ToString(0, (int)size)
                : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static bool TryGetSessionId(int pid, out uint sessionId)
    {
        sessionId = 0;
        return pid > 0 && ProcessIdToSessionId((uint)pid, out sessionId);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder exeName, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
