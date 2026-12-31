using HD2Mimnt.Core.Platforms;

namespace HD2Mimnt.Tests.Platforms;

public sealed class LinuxSteamLocatorTests
{
    [Fact]
    public void CandidateSteamRoots_IncludesMeasuredUbuntuLayouts()
    {
        var roots = LinuxSteamLocator.CandidateSteamRoots("/home/awa");
        var local = Path.Combine("/home/awa", ".local", "share", "Steam");
        var compat = Path.Combine("/home/awa", ".steam", "steam");
        var snap = Path.Combine("/home/awa", "snap", "steam", "common", ".local", "share", "Steam");
        var flatpak = Path.Combine("/home/awa", ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam");

        Assert.Contains(local, roots);
        Assert.Contains(compat, roots);
        Assert.Contains(snap, roots);
        Assert.Contains(flatpak, roots);
        Assert.Equal(local, roots[0]);
    }

    [Fact]
    public void CandidateSteamRoots_XdgDataHome_AddsAndDeduplicates()
    {
        var local = Path.Combine("/home/awa", ".local", "share", "Steam");
        var roots = LinuxSteamLocator.CandidateSteamRoots("/home/awa/", "/home/awa/.local/share/");

        Assert.Equal(1, roots.Count(path => path == local));

        var custom = LinuxSteamLocator.CandidateSteamRoots("/home/awa", "/data/xdg");
        Assert.Contains(Path.Combine("/data/xdg", "Steam"), custom);
    }

    [Fact]
    public void CandidateSteamRoots_WithoutHome_ReturnsOnlyXdgCandidate()
    {
        Assert.Empty(LinuxSteamLocator.CandidateSteamRoots(null));
        Assert.Equal([Path.Combine("/data/xdg", "Steam")], LinuxSteamLocator.CandidateSteamRoots("", "/data/xdg"));
    }

    [Fact]
    public void ParseLibraryFolders_ExtractsPathsAndUnescapesBackslashes()
    {
        const string content = """
            "libraryfolders"
            {
                "0"
                {
                    "path"		"/home/awa/.local/share/Steam"
                    "label"		""
                }
                "1"
                {
                    "path"		"/mnt/games/SteamLibrary"
                }
                "2"
                {
                    "path"		"D:\\SteamLibrary"
                }
            }
            """;

        var libraries = LinuxSteamLocator.ParseLibraryFolders(content);

        Assert.Equal(
            ["/home/awa/.local/share/Steam", "/mnt/games/SteamLibrary", @"D:\SteamLibrary"],
            libraries);
    }

    [Fact]
    public void ParseLibraryFolders_EmptyContent_ReturnsEmpty()
    {
        Assert.Empty(LinuxSteamLocator.ParseLibraryFolders(string.Empty));
        Assert.Empty(LinuxSteamLocator.ParseLibraryFolders("not a vdf"));
    }

    [Fact]
    public void PathHelpers_BuildGameCompatDataAndPrefix()
    {
        const string library = "/home/awa/.local/share/Steam";

        Assert.Equal(Path.Combine(library, "steamapps", "common", "Helldivers 2"),
            LinuxSteamLocator.GetLibraryGameDirectory(library));
        Assert.Equal(Path.Combine(library, "steamapps", "compatdata", "553850"),
            LinuxSteamLocator.GetCompatDataDirectory(library));
        Assert.Equal(Path.Combine(library, "steamapps", "compatdata", "553850", "pfx"),
            LinuxSteamLocator.GetProtonPrefixDirectory(library));
        Assert.Equal(Path.Combine(library, "steamapps", "compatdata", "553850", "pfx"),
            LinuxSteamLocator.GetProtonPrefixDirectory(library, LinuxSteamLocator.GameAppId));
    }

    [Fact]
    public void ResolveProtonPrefix_ReturnsPrefixOnlyWhenDirectoryExists()
    {
        var expected = Path.Combine("/mnt/SteamLibrary", "steamapps", "compatdata", "553850", "pfx");
        var probed = new List<string>();
        string? missing = LinuxSteamLocator.ResolveProtonPrefix("/mnt/SteamLibrary", path =>
        {
            probed.Add(path);
            return false;
        });
        Assert.Null(missing);
        Assert.Equal([expected], probed);

        var existing = LinuxSteamLocator.ResolveProtonPrefix(
            "/mnt/SteamLibrary", path => path == expected);
        Assert.Equal(expected, existing);
    }

    [Fact]
    public void ResolveProtonPrefix_EmptyRoot_ReturnsNullWithoutProbing()
    {
        var called = false;
        var result = LinuxSteamLocator.ResolveProtonPrefix(" ", _ =>
        {
            called = true;
            return true;
        });

        Assert.Null(result);
        Assert.False(called);
    }
}
