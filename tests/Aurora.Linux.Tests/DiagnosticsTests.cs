using System.IO.Compression;
using System.Runtime.Versioning;
using System.Text.Json;
using AdofaiModManager.Linux;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class DiagnosticsTests
{
    [Fact]
    [SupportedOSPlatform("linux")]
    public void ExportsPrivateArchivesWithRedactedLogsAndAllowlistedSettings()
    {
        using var game = new TestGame();
        var settings = new AppSettings
        {
            GamePath = game.Root,
            ApiKey = "private-api-key",
            CustomSiteApiKey = "private+\"quoted/key",
            CustomSiteUrl = "https://private-url.example/?token=hidden",
            Theme = "Dark",
        };
        var config = Path.Combine(game.Root, "config");
        var player = Directory.CreateDirectory(Path.Combine(config, "unity3d/7th Beat Games/A Dance Of Fire And Ice"));
        var umm = Directory.CreateDirectory(game.Mods().LoaderPath);
        File.WriteAllText(Path.Combine(player.FullName, "Player.log"), $"Player: {settings.ApiKey}");
        File.WriteAllText(Path.Combine(player.FullName, "Player-prev.log"), "https://user:private-url@example.org/?x=hidden");
        File.WriteAllText(Path.Combine(umm.FullName, "Log.txt"), $"UMM: {Uri.EscapeDataString(settings.CustomSiteApiKey)}");
        File.WriteAllText(Path.Combine(game.Root, "debug.log"),
            $"Debug: {JsonSerializer.Serialize(settings.CustomSiteApiKey)}\n[client] X-Api-Key: hidden\nAuthorization: Bearer hidden");
        File.WriteAllText(Path.Combine(game.Root, "unrelated.log"), "private file");

        var zip = Diagnostics.Export(game.Root, settings, game.Root, [config]);
        var second = Diagnostics.Export(game.Root, settings, game.Root, [config]);
        Assert.NotEqual(zip, second);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(zip));
        using var archive = ZipFile.OpenRead(zip);
        Assert.Null(archive.GetEntry("logs/unrelated.log"));
        Assert.NotNull(archive.GetEntry("system.txt"));
        Assert.Contains("Debug:", Read(archive, "logs/debug.log"));
        Assert.Contains("UMM:", Read(archive, "game/UMM-Log.txt"));
        Assert.Contains("Player:", Read(archive, "game/Player.log"));
        Assert.Contains("example.org", Read(archive, "game/Player-prev.log"));
        using var summary = JsonDocument.Parse(Read(archive, "settings.json"));
        Assert.Equal("Dark", summary.RootElement.GetProperty("Theme").GetString());
        Assert.False(summary.RootElement.TryGetProperty("ApiKey", out _));
        Assert.False(summary.RootElement.TryGetProperty("CustomSiteApiKey", out _));
        foreach (var entry in archive.Entries)
        {
            var text = Read(archive, entry.FullName);
            Assert.DoesNotContain("private", text);
            Assert.DoesNotContain("hidden", text);
        }
    }

    [Fact]
    public void UsesSelectedProtonPrefixInsteadOfNativeLogs()
    {
        using var root = new TestGame();
        var apps = Path.Combine(root.Root, "steamapps");
        var game = Directory.CreateDirectory(Path.Combine(apps, "common", SteamGameLocator.GameFolderName));
        File.WriteAllText(Path.Combine(game.FullName, "A Dance of Fire and Ice.exe"), "");
        var proton = Directory.CreateDirectory(Path.Combine(apps,
            "compatdata/977950/pfx/drive_c/users/steamuser/AppData/LocalLow/7th Beat Games/A Dance of Fire and Ice"));
        var native = Directory.CreateDirectory(Path.Combine(root.Root, "unity3d/7th Beat Games/A Dance of Fire and Ice"));
        File.WriteAllText(Path.Combine(proton.FullName, "Player.log"), "Proton");
        File.WriteAllText(Path.Combine(native.FullName, "Player.log"), "Native");

        var path = Diagnostics.Export(root.Root, new AppSettings { GamePath = game.FullName }, root.Root, [root.Root]);
        using var zip = ZipFile.OpenRead(path);
        Assert.Equal("Proton", Read(zip, "game/Player.log"));
    }

    [Fact]
    public void OversizedLog_DropsPartialFirstLineAndKeepsTheLatestMessage()
    {
        using var root = new TestGame();
        File.WriteAllText(Path.Combine(root.Root, "debug.log"), new string('x', 4 * 1024 * 1024) + "hidden\nlatest");

        var path = Diagnostics.Export(root.Root, new AppSettings(), root.Root, []);
        using var zip = ZipFile.OpenRead(path);
        var log = Read(zip, "logs/debug.log");
        Assert.DoesNotContain("hidden", log);
        Assert.EndsWith("latest", log);
    }

    [Fact]
    public void MissingGameAndLinkedLogs_DoNotExposeOtherFiles()
    {
        using var root = new TestGame();
        var secret = Path.Combine(root.Root, "private.txt");
        File.WriteAllText(secret, "not a log");
        File.CreateSymbolicLink(Path.Combine(root.Root, "crash.log"), secret);

        var path = Diagnostics.Export(root.Root, new AppSettings(), root.Root, []);
        using var zip = ZipFile.OpenRead(path);
        Assert.NotNull(zip.GetEntry("system.txt"));
        Assert.NotNull(zip.GetEntry("logs/crash.log.error.txt"));
        Assert.Null(zip.GetEntry("logs/crash.log"));
        Assert.Null(zip.GetEntry("game/Player.log"));
    }

    private static string Read(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }
}
