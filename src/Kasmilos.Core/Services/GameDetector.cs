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
/// Обнаруживает запущенные игры: первичный снимок процессов + kernel ETW-сессия
/// на события ProcessStart/ProcessStop.
/// </summary>
public sealed class GameDetector : IDisposable
{
    private const string EtwSessionName = "Kasmilos_ProcessEtw";
    private const string SteamLibraryFoldersVdf = @"C:\Program Files (x86)\Steam\steamapps\libraryfolders.vdf";
    private const string EpicDefaultRoot = @"C:\Program Files\Epic Games";
    private const string EpicManifestsDir = @"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests";
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private static readonly Regex PathValueRegex = new("\"path\"\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ILogger<GameDetector> _logger;
    private readonly HashSet<string> _ignoredNames = new(LimiterConstants.IgnoredProcessNames, StringComparer.OrdinalIgnoreCase);
    private readonly string[] _ignoredPrefixes = LimiterConstants.IgnoredProcessPrefixes;
    private readonly ConcurrentDictionary<int, string> _activeGames = new();

    // Порядок обнаружения: основной игровой сеанс выбирается по первой запущенной игре.
    private readonly ConcurrentDictionary<int, long> _gameOrder = new();
    private long _nextGameOrder;

    // Корни публикуются как неизменяемый снапшот-список; ссылка меняется атомарно,
    // поэтому поток ETW и поток обновления папок не конфликтуют.
    private readonly object _rootsGate = new();
    private readonly HashSet<string> _customRoots = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<string> _builtInRoots = [];
    private volatile IReadOnlyList<string> _gameRoots = [];

    private TraceEventSession? _session;
    private Thread? _etwThread;
    private volatile bool _disposed;

    public GameDetector(ILogger<GameDetector> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Новый игровой процесс: (PID, полный путь). Поднимается из ETW-потока сразу после обнаружения.
    /// </summary>
    public event Action<int, string>? GameProcessStarted;

    public IReadOnlyList<string> GameRoots => _gameRoots;

    /// <summary>Вшитые игровые корни (C:\Games, GOG, Steam, Epic) — без кастомных папок пользователя.</summary>
    public IReadOnlyList<string> BuiltInRoots => _builtInRoots;

    /// <summary>
    /// Живое обновление кастомных игровых папок без перезапуска службы.
    /// Потокобезопасно: может вызываться из PipeServer/Worker параллельно с ETW-потоком.
    /// </summary>
    public void UpdateCustomRoots(IEnumerable<string> customRoots)
    {
        lock (_rootsGate)
        {
            _customRoots.Clear();
            foreach (var root in customRoots)
            {
                try
                {
                    _customRoots.Add(NormalizeRoot(root));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    _logger.LogWarning(ex, "Skipping invalid custom game root: {Path}", root);
                }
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
    /// Собирает игровые папки, сканирует уже запущенные процессы и поднимает ETW.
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

        if (Directory.Exists(EpicDefaultRoot))
        {
            AddRoot(roots, EpicDefaultRoot);
        }

        foreach (var epicLibrary in ReadEpicManifestInstallLocations())
        {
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
        try
        {
            roots.Add(NormalizeRoot(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            _logger.LogWarning(ex, "Skipping invalid game root: {Path}", path);
        }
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

            lines = File.ReadAllLines(SteamLibraryFoldersVdf);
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
                // В VDF обратные слэши экранированы: "D:\\SteamLibrary"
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

    private static string NormalizeRoot(string path)
    {
        var full = Path.GetFullPath(path);
        return full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
    }

    private void ScanRunningProcesses()
    {
        var candidates = new List<(int Pid, string? Path, DateTime StartedAt)>();

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (!IsIgnoredProcess(process.ProcessName))
                    {
                        candidates.Add((process.Id, TryGetProcessPath(process.Id), GetStartTime(process)));
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
                {
                    // процесс уже завершился или недоступен — пропускаем
                }
            }
        }

        // Порядок обнаружения влияет на выбор основной игры: уже запущенные игры
        // упорядочиваются по времени старта, как если бы ETW увидел их запуск.
        foreach (var candidate in candidates.OrderBy(c => c.StartedAt))
        {
            TrackCandidate(candidate.Pid, candidate.Path);
        }

        _logger.LogInformation("Initial scan found {Count} running game process(es)", _activeGames.Count);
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
            _logger.LogInformation("ETW kernel process session '{Session}' started", EtwSessionName);

            session.Source.Process();
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _logger.LogError(ex, "ETW process tracking failed; only the initial snapshot is used");
            }
        }
        finally
        {
            _session = null;
        }
    }

    private void OnProcessStart(ProcessTraceData data)
    {
        try
        {
            // ImageFileName часто содержит только имя файла, поэтому резолвим полный путь.
            var path = TryGetProcessPath(data.ProcessID);
            if (path is null && !string.IsNullOrEmpty(data.ImageFileName) && Path.IsPathRooted(data.ImageFileName))
            {
                path = data.ImageFileName;
            }

            TrackCandidate(data.ProcessID, path);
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

    private void TrackCandidate(int pid, string? path)
    {
        if (path is null || !IsGamePath(path))
        {
            return;
        }

        var fileName = Path.GetFileNameWithoutExtension(path);
        if (IsIgnoredProcess(fileName))
        {
            _logger.LogDebug("Ignoring helper process {Name} (PID {Pid})", fileName, pid);
            return;
        }

        if (_activeGames.TryAdd(pid, path))
        {
            _gameOrder[pid] = Interlocked.Increment(ref _nextGameOrder);
            _logger.LogDebug("Game process detected: PID={Pid} ({Path})", pid, path);
            GameProcessStarted?.Invoke(pid, path);
        }
    }

    /// <summary>
    /// Имя процесса без .exe в нижнем регистре: полное совпадение с <see cref="LimiterConstants.IgnoredProcessNames"/>
    /// или начало с одного из <see cref="LimiterConstants.IgnoredProcessPrefixes"/>.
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

        return false;
    }

    private bool IsGamePath(string fullPath)
    {
        var roots = _gameRoots;
        foreach (var root in roots)
        {
            if (fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder exeName, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
