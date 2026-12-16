using System.Diagnostics;
using Kasmilos.Core.Services;
using Kasmilos.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kasmilos.Tests;

public class GamePathGuardTests
{
    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Program Files (x86)")]
    [InlineData(@"C:\ProgramData")]
    [InlineData(@"C:\Users")]
    public void TryNormalizeRoot_RejectsDangerousRoots(string path)
    {
        Assert.Null(GamePathGuard.TryNormalizeRoot(path, out _));
    }

    [Fact]
    public void TryNormalizeRoot_RejectsKasmilosDirectories()
    {
        Assert.Null(GamePathGuard.TryNormalizeRoot(LimiterConstants.InstallDirectory, out _));
        Assert.Null(GamePathGuard.TryNormalizeRoot(LimiterConstants.DataDirectory, out _));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Epic Games")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common")]
    [InlineData(@"C:\Users\Someone\Games")]
    [InlineData(@"C:\Games")]
    public void TryNormalizeRoot_AllowsGameSubfolders(string path)
    {
        var normalized = GamePathGuard.TryNormalizeRoot(path, out var reason);
        Assert.NotNull(normalized);
        Assert.Null(reason);
        Assert.EndsWith(Path.DirectorySeparatorChar.ToString(), normalized);
    }

    [Fact]
    public void TryNormalizeRoot_ResolvesJunctionToRealTarget()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "KasmilosTests_" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(tempRoot, "target");
        var link = Path.Combine(tempRoot, "link");
        try
        {
            Directory.CreateDirectory(target);
            using var mklink = Process.Start(new ProcessStartInfo(
                "cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            mklink!.WaitForExit();
            Assert.Equal(0, mklink.ExitCode);

            var normalized = GamePathGuard.TryNormalizeRoot(link, out _);

            Assert.NotNull(normalized);
            Assert.StartsWith(target + Path.DirectorySeparatorChar, normalized, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(link))
            {
                Directory.Delete(link, recursive: false);
            }

            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }

            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}

public class ProcessEnforcerSafetyTests
{
    [Fact]
    public void KillImmediate_RefusesSystemAndSelfPids()
    {
        var enforcer = new ProcessEnforcer(NullLogger<ProcessEnforcer>.Instance);

        Assert.False(enforcer.KillImmediate(4));
        Assert.False(enforcer.KillImmediate(Environment.ProcessId, Environment.ProcessPath));
    }

    [Fact]
    public void KillImmediate_RefusesWhenImagePathDoesNotMatchExpectedPath()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "KasmilosTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var exePath = Path.Combine(tempDir, "ping.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), exePath);

        Process? process = null;
        try
        {
            process = Process.Start(new ProcessStartInfo(exePath, "-n 30 127.0.0.1")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            var enforcer = new ProcessEnforcer(NullLogger<ProcessEnforcer>.Instance);

            Assert.False(enforcer.KillImmediate(process.Id, Path.Combine(tempDir, "other.exe")));
            Assert.False(process.HasExited);

            Assert.True(enforcer.KillImmediate(process.Id, exePath));
            Assert.True(process.WaitForExit(5000));
        }
        finally
        {
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                    }
                }
                catch (InvalidOperationException)
                {
                }

                process.Dispose();
            }

            Directory.Delete(tempDir, recursive: true);
        }
    }
}
