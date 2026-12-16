using Kasmilos.Shared;

namespace Kasmilos.Core.Services;

/// <summary>
/// Canonicalizes game paths (symlink/junction to real target) and rejects system locations.
/// </summary>
internal static class GamePathGuard
{
    public const long MaxSteamLibraryFoldersVdfBytes = 2L * 1024 * 1024;

    private static readonly HashSet<string> UtilitySubdirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "_CommonRedist", "Redist", "VCRedist", "DirectX", "DotNet", "Prerequisites",
        "Installers", "CrashReport", "CrashHandler", "EasyAntiCheat", "BattlEye"
    };

    /// <summary>
    /// True if any directory in the path to the .exe (excluding the file name) is a helper
    /// folder: redistributables, prerequisites, crash handlers, anti-cheat, or Support\Software.
    /// </summary>
    public static bool IsUtilitySubdirectory(string canonicalPath)
    {
        if (string.IsNullOrWhiteSpace(canonicalPath))
        {
            return false;
        }

        var segments = canonicalPath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length <= 1)
        {
            return false;
        }

        // The last segment is the .exe file name; only directory segments are checked.
        var directorySegmentCount = segments.Length - 1;
        for (var i = 0; i < directorySegmentCount; i++)
        {
            if (UtilitySubdirectoryNames.Contains(segments[i]))
            {
                return true;
            }

            if (i + 1 < directorySegmentCount
                && string.Equals(segments[i], "Support", StringComparison.OrdinalIgnoreCase)
                && string.Equals(segments[i + 1], "Software", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the canonical root with a trailing separator, or null if the path is invalid
    /// or points at a forbidden system location.
    /// </summary>
    public static string? TryNormalizeRoot(string path, out string? reason)
    {
        reason = null;
        try
        {
            var canonical = ResolveCanonicalPath(path);
            if (IsForbiddenGameLocation(canonical, out reason))
            {
                return null;
            }

            return canonical.EndsWith(Path.DirectorySeparatorChar)
                ? canonical
                : canonical + Path.DirectorySeparatorChar;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            reason = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// Resolves symlinks/junctions in each existing path segment to the final target.
    /// </summary>
    public static string ResolveCanonicalPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root))
        {
            return full;
        }

        var current = root;
        var remainder = full[root.Length..];
        var segments = remainder.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        foreach (var segment in segments)
        {
            var candidate = Path.Combine(current, segment);
            try
            {
                FileSystemInfo info = Directory.Exists(candidate)
                    ? new DirectoryInfo(candidate)
                    : new FileInfo(candidate);

                if (info.Exists && info.LinkTarget is not null)
                {
                    var target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target is not null)
                    {
                        candidate = target.FullName;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or NotSupportedException or ArgumentException
                                           or System.Security.SecurityException)
            {
                // Leave an inaccessible segment as-is; restrictions are still checked on the full path.
            }

            current = candidate;
        }

        return current;
    }

    /// <summary>
    /// True for a drive root, %SystemRoot% and its subfolders, ProgramData, Kasmilos
    /// folders, Program Files / Program Files (x86) themselves, and the C:\Users root.
    /// </summary>
    public static bool IsForbiddenGameLocation(string path, out string? reason)
    {
        reason = null;
        var normalized = Path.TrimEndingDirectorySeparator(path);
        if (normalized.Length == 0)
        {
            reason = "empty path";
            return true;
        }

        var pathRoot = Path.GetPathRoot(normalized);
        if (!string.IsNullOrEmpty(pathRoot)
            && string.Equals(
                Path.TrimEndingDirectorySeparator(pathRoot), normalized, StringComparison.OrdinalIgnoreCase))
        {
            reason = "drive root";
            return true;
        }

        if (AnySameOrUnder(normalized, CollectWindowsDirectories()))
        {
            reason = "%SystemRoot%";
            return true;
        }

        if (AnySameOrUnder(normalized, CollectProgramDataDirectories()))
        {
            reason = "ProgramData";
            return true;
        }

        if (IsSameOrUnder(normalized, LimiterConstants.InstallDirectory)
            || IsSameOrUnder(normalized, LimiterConstants.DataDirectory))
        {
            reason = "Kasmilos directories";
            return true;
        }

        if (AnySame(normalized, CollectProgramFilesDirectories()))
        {
            reason = "Program Files root";
            return true;
        }

        if (AnySame(normalized, CollectProgramFilesX86Directories()))
        {
            reason = "Program Files (x86) root";
            return true;
        }

        if (AnySame(normalized, CollectUsersRootCandidates()))
        {
            reason = "Users root";
            return true;
        }

        return false;
    }

    /// <summary>
    /// True for shared containers (forbidden locations, Program Files roots, user profiles/Users,
    /// AppData folders, Desktop/Downloads/Documents/Temp) where game markers must not be scanned.
    /// The comparison is exact on the canonical path, so deeply nested game folders inside
    /// containers are not blocked.
    /// </summary>
    public static bool IsSharedContainerDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        string canonical;
        try
        {
            canonical = ResolveCanonicalPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (IsForbiddenGameLocation(canonical, out _))
        {
            return true;
        }

        var normalized = Path.TrimEndingDirectorySeparator(canonical);
        if (normalized.Length == 0)
        {
            return true;
        }

        return AnySame(normalized, CollectSharedContainerDirectories());
    }

    private static IEnumerable<string> CollectSharedContainerDirectories()
    {
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in CollectProgramFilesDirectories())
        {
            directories.Add(candidate);
        }

        foreach (var candidate in CollectProgramFilesX86Directories())
        {
            directories.Add(candidate);
        }

        foreach (var candidate in CollectUsersRootCandidates())
        {
            directories.Add(candidate);
        }

        foreach (var candidate in CollectUserProfileDirectories())
        {
            directories.Add(candidate);
        }

        foreach (var candidate in CollectAppDataDirectories())
        {
            directories.Add(candidate);
        }

        foreach (var candidate in CollectUserShellDirectories())
        {
            directories.Add(candidate);
        }

        return directories;
    }

    private static IEnumerable<string> CollectUserProfileDirectories()
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        AddCandidate(candidates, profile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            AddCandidate(candidates, Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(profile)));
        }

        return candidates;
    }

    private static IEnumerable<string> CollectAppDataDirectories()
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            var appData = Path.Combine(profile, "AppData");
            AddCandidate(candidates, appData);
            AddCandidate(candidates, Path.Combine(appData, "Local"));
            AddCandidate(candidates, Path.Combine(appData, "LocalLow"));
            AddCandidate(candidates, Path.Combine(appData, "Roaming"));
            AddCandidate(candidates, Path.Combine(appData, "Local", "Programs"));
        }

        AddCandidate(candidates, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        AddCandidate(candidates, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        return candidates;
    }

    private static IEnumerable<string> CollectUserShellDirectories()
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddCandidate(candidates, Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
        AddCandidate(candidates, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        AddCandidate(candidates, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            AddCandidate(candidates, Path.Combine(profile, "Downloads"));
        }

        AddCandidate(candidates, Path.GetTempPath());
        AddCandidate(candidates, Environment.GetEnvironmentVariable("TEMP"));
        AddCandidate(candidates, Environment.GetEnvironmentVariable("TMP"));
        return candidates;
    }

    private static IEnumerable<string> CollectWindowsDirectories() =>
        CollectDirectories(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetEnvironmentVariable("SystemRoot"),
            Environment.GetEnvironmentVariable("windir"),
            @"C:\Windows");

    private static IEnumerable<string> CollectProgramDataDirectories() =>
        CollectDirectories(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetEnvironmentVariable("ProgramData"),
            @"C:\ProgramData");

    private static IEnumerable<string> CollectProgramFilesDirectories() =>
        CollectDirectories(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetEnvironmentVariable("ProgramFiles"),
            @"C:\Program Files");

    private static IEnumerable<string> CollectProgramFilesX86Directories() =>
        CollectDirectories(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
            @"C:\Program Files (x86)");

    private static IEnumerable<string> CollectUsersRootCandidates()
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddCandidate(candidates, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } profile
            ? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(profile))
            : null);
        var systemDrive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
        AddCandidate(candidates, Path.Combine(systemDrive, "Users"));
        AddCandidate(candidates, @"C:\Users");
        return candidates;
    }

    private static IEnumerable<string> CollectDirectories(params string?[] candidates)
    {
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            AddCandidate(directories, candidate);
        }

        return directories;
    }

    private static void AddCandidate(HashSet<string> set, string? directory)
    {
        if (!string.IsNullOrWhiteSpace(directory))
        {
            set.Add(directory);
        }
    }

    private static bool AnySameOrUnder(string path, IEnumerable<string> directories)
    {
        foreach (var directory in directories)
        {
            if (IsSameOrUnder(path, directory))
            {
                return true;
            }
        }

        return false;
    }

    private static bool AnySame(string path, IEnumerable<string> directories)
    {
        foreach (var directory in directories)
        {
            if (string.Equals(
                    path, Path.TrimEndingDirectorySeparator(directory), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSameOrUnder(string path, string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        var normalizedPath = Path.TrimEndingDirectorySeparator(path);
        var normalizedDirectory = Path.TrimEndingDirectorySeparator(directory);
        if (string.Equals(normalizedPath, normalizedDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = normalizedDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedDirectory
            : normalizedDirectory + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
