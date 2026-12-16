using Kasmilos.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kasmilos.Tests;

public class GameDetectionTests
{
    private static GameDetector CreateDetector() => new(NullLogger<GameDetector>.Instance);

    private static string CreateTempRoot() =>
        Path.Combine(Path.GetTempPath(), "KasmilosTests_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void ChromiumElectron_WithPakFilesNearExe_IsNotGame()
    {
        var root = CreateTempRoot();
        var gameDir = Path.Combine(root, "chrome-app");
        try
        {
            Directory.CreateDirectory(gameDir);
            var exe = Path.Combine(gameDir, "chrome.exe");
            File.WriteAllText(exe, string.Empty);
            File.WriteAllText(Path.Combine(gameDir, "resources.pak"), string.Empty);
            File.WriteAllText(Path.Combine(gameDir, "chrome_100_percent.pak"), string.Empty);

            Assert.False(CreateDetector().IsEligibleGameExecutable(exe));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void LghubUpdater_WithPakFilesNearExe_IsNotGame()
    {
        var root = CreateTempRoot();
        var gameDir = Path.Combine(root, "logi");
        try
        {
            Directory.CreateDirectory(gameDir);
            var exe = Path.Combine(gameDir, "lghub_updater.exe");
            File.WriteAllText(exe, string.Empty);
            File.WriteAllText(Path.Combine(gameDir, "resources.pak"), string.Empty);
            File.WriteAllText(Path.Combine(gameDir, "UnityPlayer.dll"), string.Empty);

            Assert.False(CreateDetector().IsEligibleGameExecutable(exe));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void AppDataRoamingApp_WithSiblingMarkersInRoaming_IsNotGame()
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var testId = Guid.NewGuid().ToString("N");
        var appDir = Path.Combine(roaming, "KasmilosTests_" + testId);
        var siblingDataDir = Path.Combine(roaming, "KasmilosTests_" + testId + "_Data");
        var siblingPak = Path.Combine(roaming, "KasmilosTests_" + testId + ".pak");
        try
        {
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(siblingDataDir);
            File.WriteAllText(siblingPak, string.Empty);
            var appExe = Path.Combine(appDir, "app.exe");
            File.WriteAllText(appExe, string.Empty);

            var telegramExe = Path.Combine(appDir, "Telegram.exe");
            File.WriteAllText(telegramExe, string.Empty);

            var detector = CreateDetector();
            Assert.True(GamePathGuard.IsSharedContainerDirectory(roaming));
            Assert.False(detector.IsEligibleGameExecutable(appExe));
            Assert.False(detector.IsEligibleGameExecutable(telegramExe));
        }
        finally
        {
            if (Directory.Exists(appDir))
            {
                Directory.Delete(appDir, recursive: true);
            }

            if (Directory.Exists(siblingDataDir))
            {
                Directory.Delete(siblingDataDir, recursive: true);
            }

            if (File.Exists(siblingPak))
            {
                File.Delete(siblingPak);
            }
        }
    }

    [Fact]
    public void ArbitraryExe_WithForeignPckAndCacheData_IsNotGame()
    {
        var root = CreateTempRoot();
        var dir = Path.Combine(root, "utility");
        try
        {
            Directory.CreateDirectory(dir);
            var exe = Path.Combine(dir, "foo.exe");
            File.WriteAllText(exe, string.Empty);
            File.WriteAllText(Path.Combine(dir, "bar.pck"), string.Empty);
            Directory.CreateDirectory(Path.Combine(dir, "Cache_Data"));

            Assert.False(CreateDetector().IsEligibleGameExecutable(exe));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void UnityGame_WithMatchingDataFolderOrUnityPlayerDll_IsGame()
    {
        var root = CreateTempRoot();
        var dataDirGame = Path.Combine(root, "unity-data");
        var dllDirGame = Path.Combine(root, "unity-dll");
        try
        {
            Directory.CreateDirectory(dataDirGame);
            Directory.CreateDirectory(Path.Combine(dataDirGame, "MyGame_Data"));
            var dataExe = Path.Combine(dataDirGame, "MyGame.exe");
            File.WriteAllText(dataExe, string.Empty);

            Directory.CreateDirectory(dllDirGame);
            File.WriteAllText(Path.Combine(dllDirGame, "UnityPlayer.dll"), string.Empty);
            var dllExe = Path.Combine(dllDirGame, "OtherGame.exe");
            File.WriteAllText(dllExe, string.Empty);

            var detector = CreateDetector();
            Assert.True(detector.IsEligibleGameExecutable(dataExe));
            Assert.True(detector.IsEligibleGameExecutable(dllExe));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void GodotGame_WithMatchingPck_IsGame()
    {
        var root = CreateTempRoot();
        var dir = Path.Combine(root, "godot");
        try
        {
            Directory.CreateDirectory(dir);
            var exe = Path.Combine(dir, "MyGame.exe");
            File.WriteAllText(exe, string.Empty);
            File.WriteAllText(Path.Combine(dir, "MyGame.pck"), string.Empty);

            Assert.True(CreateDetector().IsEligibleGameExecutable(exe));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void UnrealGame_ByShippingExeOrContentPaks_IsGame()
    {
        var root = CreateTempRoot();
        var shippingDir = Path.Combine(root, "unreal-shipping");
        var paksDir = Path.Combine(root, "unreal-paks");
        try
        {
            Directory.CreateDirectory(shippingDir);
            var shippingExe = Path.Combine(shippingDir, "MyGame-Win64-Shipping.exe");
            File.WriteAllText(shippingExe, string.Empty);

            Directory.CreateDirectory(paksDir);
            var paksGameDir = Path.Combine(paksDir, "Content", "Paks");
            Directory.CreateDirectory(paksGameDir);
            File.WriteAllText(Path.Combine(paksGameDir, "game.pak"), string.Empty);
            var paksExe = Path.Combine(paksDir, "MyGame.exe");
            File.WriteAllText(paksExe, string.Empty);

            var detector = CreateDetector();
            Assert.True(detector.IsEligibleGameExecutable(shippingExe));
            Assert.True(detector.IsEligibleGameExecutable(paksExe));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void SteamAndEpicRoots_AreGames()
    {
        var detector = CreateDetector();
        detector.UpdateCustomRoots(
        [
            @"C:\Games",
            @"C:\GOG Games",
            @"C:\Program Files (x86)\Steam\steamapps\common",
            @"C:\Program Files\Epic Games"
        ]);

        Assert.True(detector.IsEligibleGameExecutable(@"C:\Games\SomeGame\SomeGame.exe"));
        Assert.True(detector.IsEligibleGameExecutable(
            @"C:\Program Files (x86)\Steam\steamapps\common\SomeGame\SomeGame.exe"));
        Assert.True(detector.IsEligibleGameExecutable(
            @"C:\Program Files\Epic Games\SomeGame\SomeGame.exe"));
    }

    [Theory]
    [InlineData("chrome.exe")]
    [InlineData("msedge.exe")]
    [InlineData("firefox.exe")]
    [InlineData("Telegram.exe")]
    [InlineData("Discord.exe")]
    [InlineData("steam.exe")]
    [InlineData("EpicGamesLauncher.exe")]
    [InlineData("battle.net.exe")]
    [InlineData("lghub_updater.exe")]
    [InlineData("MyGame_updater.exe")]
    public void IneligibleExecutables_AreRejectedEvenWithGameMarkers(string exeName)
    {
        var root = CreateTempRoot();
        var dir = Path.Combine(root, "app");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "UnityPlayer.dll"), string.Empty);
            Directory.CreateDirectory(Path.Combine(dir, Path.GetFileNameWithoutExtension(exeName) + "_Data"));
            var exe = Path.Combine(dir, exeName);
            File.WriteAllText(exe, string.Empty);

            Assert.False(CreateDetector().IsEligibleGameExecutable(exe));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(@"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher\UplayWebCore.exe --type=gpu-process --field-trial-handle=1")]
    [InlineData(@"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher\UplayWebCore.exe --type=utility --utility-sub-type=network.mojom.NetworkService")]
    [InlineData(@"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher\UplayWebCore.exe --type=renderer --lang=ru")]
    [InlineData(@"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher\UplayWebCore.exe --type=crashpad-handler")]
    public void IsWebSubprocessCommandLine_ChromiumSubprocessFlags_AreRejected(string commandLine)
    {
        Assert.True(CreateDetector().IsWebSubprocessCommandLine(commandLine));
    }

    [Theory]
    [InlineData(@"C:\Games\GhostRecon\GRW.exe -uplay_steam_mode -uplay_steam_mode")]
    [InlineData(@"C:\Games\SomeGame\SomeGame.exe --type=gpu-processor-path")]
    [InlineData(@"C:\Games\SomeGame\--type=renderer.exe")]
    [InlineData(@"C:\Games\SomeGame\SomeGame.exe --windowed")]
    [InlineData("")]
    [InlineData(null)]
    public void IsWebSubprocessCommandLine_RegularGameArguments_AreAccepted(string? commandLine)
    {
        Assert.False(CreateDetector().IsWebSubprocessCommandLine(commandLine));
    }

    [Theory]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\SomeGame\_CommonRedist\vcredist\2019\vc_redist.x64.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\SomeGame\Redist\dxsetup.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\SomeGame\Support\Software\Game\Setup.exe")]
    [InlineData(@"C:\Games\SomeGame\EasyAntiCheat\EasyAntiCheat.exe")]
    public void IsUtilitySubdirectory_UtilitySegments_AreRejected(string path)
    {
        Assert.True(GamePathGuard.IsUtilitySubdirectory(path));
        var detector = CreateDetector();
        detector.UpdateCustomRoots([@"C:\Games", @"C:\Program Files (x86)\Steam\steamapps\common"]);
        Assert.False(detector.IsEligibleGameExecutable(path));
    }

    [Fact]
    public void IsUtilitySubdirectory_RegularSupportFolder_IsNotRejected()
    {
        const string path = @"C:\Program Files (x86)\Steam\steamapps\common\Support\MyGame.exe";
        Assert.False(GamePathGuard.IsUtilitySubdirectory(path));

        var detector = CreateDetector();
        detector.UpdateCustomRoots([@"C:\Program Files (x86)\Steam\steamapps\common"]);
        Assert.True(detector.IsEligibleGameExecutable(path));
    }

    [Theory]
    [InlineData("UbisoftConnectInstaller.exe")]
    [InlineData("uplay_installer_x64.exe")]
    [InlineData("vcredist_x64.exe")]
    [InlineData("faceitclient.exe")]
    [InlineData("BEService.exe")]
    public void InstallersAndAntiCheats_AreRejected(string exeName)
    {
        var root = CreateTempRoot();
        var dir = Path.Combine(root, "game");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "UnityPlayer.dll"), string.Empty);
            var exe = Path.Combine(dir, exeName);
            File.WriteAllText(exe, string.Empty);

            Assert.False(CreateDetector().IsEligibleGameExecutable(exe));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("GRW.exe")]
    [InlineData("Cyberpunk2077.exe")]
    [InlineData("MyGame.exe")]
    public void RealGameExecutables_WithinGameRoot_AreEligible(string exeName)
    {
        var detector = CreateDetector();
        detector.UpdateCustomRoots([@"C:\Games"]);

        Assert.True(detector.IsEligibleGameExecutable($@"C:\Games\{Path.GetFileNameWithoutExtension(exeName)}\{exeName}"));
    }

    [Fact]
    public void IsSharedContainerDirectory_BlocksOnlyContainerItself()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Path.Combine(profile, "AppData");
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var temp = Path.GetTempPath();

        Assert.True(GamePathGuard.IsSharedContainerDirectory(@"C:\Program Files"));
        Assert.True(GamePathGuard.IsSharedContainerDirectory(@"C:\Program Files (x86)"));
        Assert.True(GamePathGuard.IsSharedContainerDirectory(@"C:\Users"));
        Assert.True(GamePathGuard.IsSharedContainerDirectory(profile));
        Assert.True(GamePathGuard.IsSharedContainerDirectory(appData));
        Assert.True(GamePathGuard.IsSharedContainerDirectory(localAppData));
        Assert.True(GamePathGuard.IsSharedContainerDirectory(Path.Combine(appData, "Local")));
        Assert.True(GamePathGuard.IsSharedContainerDirectory(Path.Combine(appData, "LocalLow")));
        Assert.True(GamePathGuard.IsSharedContainerDirectory(roaming));
        Assert.True(GamePathGuard.IsSharedContainerDirectory(Path.Combine(appData, "Local", "Programs")));
        Assert.True(GamePathGuard.IsSharedContainerDirectory(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)));
        Assert.True(GamePathGuard.IsSharedContainerDirectory(Path.Combine(profile, "Downloads")));
        Assert.True(GamePathGuard.IsSharedContainerDirectory(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)));
        Assert.True(GamePathGuard.IsSharedContainerDirectory(temp));

        Assert.False(GamePathGuard.IsSharedContainerDirectory(Path.Combine(appData, "Roaming", "SomeGame")));
        Assert.False(GamePathGuard.IsSharedContainerDirectory(@"C:\Program Files\Epic Games"));
        Assert.False(GamePathGuard.IsSharedContainerDirectory(@"C:\Games"));
    }
}
