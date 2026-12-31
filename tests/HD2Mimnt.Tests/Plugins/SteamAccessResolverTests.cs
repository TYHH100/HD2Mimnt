using HD2Mimnt.Application.Services.Plugins.Sandbox;
using Xunit;

namespace HD2Mimnt.Tests.Plugins;

public class SteamAccessResolverTests
{
    [Fact]
    public void ParseLibraryFolders_UnescapesVdfPaths()
    {
        var vdf = """
            "libraryfolders"
            {
                "0"
                {
                    "path"		"D:\\Steam"
                    "label"		""
                }
                "1"
                {
                    "path"		"G:\\AppData\\SteamLibrary"
                }
            }
            """;

        var paths = SteamAccessResolver.ParseLibraryFolders(vdf);

        Assert.Equal(new[] { @"D:\Steam", @"G:\AppData\SteamLibrary" }, paths);
    }

    [Fact]
    public void Resolve_GrantsOnlyMinimalSteamFilesAndConfigDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "hd2mimnt-steam-access-" + Guid.NewGuid().ToString("N"));
        var steamRoot = Path.Combine(root, "Steam");
        var libraryRoot = Path.Combine(root, "Library");
        var gameDir = Path.Combine(libraryRoot, "steamapps", "common", "Helldivers 2");
        var gameBin = Path.Combine(gameDir, "bin");
        var configDir = Path.Combine(root, "Arrowhead", "Helldivers2");
        Directory.CreateDirectory(steamRoot);
        Directory.CreateDirectory(gameBin);
        Directory.CreateDirectory(configDir);
        try
        {
            foreach (var name in new[] { "steam.exe", "steamclient64.dll", "steamclient.dll", "tier0_s64.dll", "vstdlib_s64.dll", "Steam.dll", "steamui.dll" })
            {
                File.WriteAllText(Path.Combine(steamRoot, name), "stub");
            }
            File.WriteAllText(Path.Combine(gameBin, "steam_api64.dll"), "stub");
            File.WriteAllText(Path.Combine(gameBin, "helldivers2.exe"), "stub");
            var vdfDir = Path.Combine(steamRoot, "steamapps");
            Directory.CreateDirectory(vdfDir);
            File.WriteAllText(Path.Combine(vdfDir, "libraryfolders.vdf"),
                $"\"path\"\t\"{libraryRoot.Replace("\\", "\\\\")}\"");

            var info = SteamAccessResolver.Resolve(
                getEnvironmentVariable: _ => null,
                additionalRoots: new[] { steamRoot, libraryRoot },
                configDirectory: configDir);

            Assert.Equal(Path.GetFullPath(steamRoot), info.SteamDirectory);
            Assert.Equal(Path.GetFullPath(gameDir), info.GameDirectory);
            Assert.Equal(Path.GetFullPath(Path.Combine(gameBin, "steam_api64.dll")), info.SteamApiDllPath);

            // 只放行白名单文件：Steam.dll / steamui.dll / helldivers2.exe 不得进入
            var files = info.ReadOnlyFiles.Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { "steam.exe", "steam_api64.dll", "steamclient.dll", "steamclient64.dll", "tier0_s64.dll", "vstdlib_s64.dll" }, files);
            Assert.DoesNotContain(info.ReadOnlyFiles, f => Directory.Exists(f));

            // 只读目录仅游戏用户配置，不递归放开 Steam 或游戏安装目录
            Assert.Equal(new[] { Path.GetFullPath(configDir) }, info.ReadOnlyDirectories);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
