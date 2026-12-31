using HD2Mimnt.Core.Migration;
using HD2Mimnt.Core.Platforms;
using HD2Mimnt.UI.ViewModels;

namespace HD2Mimnt.Tests.Platforms;

public sealed class ProtonPathsTests
{
    [Fact]
    public void PrefixPaths_MapDriveCUserAndAppData()
    {
        const string prefix = "/home/awa/.local/share/Steam/steamapps/compatdata/553850/pfx";
        Assert.Equal(Path.Combine(prefix, "drive_c"), ProtonPaths.GetPrefixDriveC(prefix));
        Assert.Equal(Path.Combine(prefix, "drive_c", "users", "steamuser"),
            ProtonPaths.GetWindowsUserDirectory(prefix));
        Assert.Equal(Path.Combine(prefix, "drive_c", "users", "steamuser", "AppData", "Roaming"),
            ProtonPaths.GetWindowsUserAppData(prefix));
        Assert.Equal(Path.Combine(prefix, "drive_c", "users", "steamuser", "AppData", "Local"),
            ProtonPaths.GetWindowsUserLocalAppData(prefix));
        Assert.Equal(Path.Combine(prefix, "drive_c", "users", "steamuser", "AppData", "Roaming", "Arrowhead", "Helldivers 2"),
            ProtonPaths.GetHelldiversConfigDirectory(prefix));
        Assert.Equal(Path.Combine(prefix, "drive_c", "users", "custom"),
            ProtonPaths.GetWindowsUserDirectory(prefix, "custom"));
    }

    [Fact]
    public void ResolvePrefixForLibrary_ReturnsPrefixOnlyWhenPresent()
    {
        const string library = "/home/awa/.local/share/Steam";
        var expected = Path.Combine(library, "steamapps", "compatdata", "553850", "pfx");
        Assert.Null(ProtonPaths.ResolvePrefixForLibrary(library, _ => false));
        Assert.Equal(expected, ProtonPaths.ResolvePrefixForLibrary(library, path => path == expected));
        Assert.Contains("Steam Play", ProtonPaths.SteamPlayRequiredHint);
    }

    [Fact]
    public void MigrationDefaultDataPath_OnLinux_RequiresProtonPrefix()
    {
        Assert.Equal(string.Empty, ManagerMigrationViewModel.GetDefaultDataPath(
            ExternalManagerKind.Echelon, isWindows: false, protonPrefix: null));
        Assert.Equal(string.Empty, ManagerMigrationViewModel.GetDefaultDataPath(
            ExternalManagerKind.HD2Arsenal, isWindows: false, protonPrefix: " "));

        const string prefix = "/home/awa/.local/share/Steam/steamapps/compatdata/553850/pfx";
        Assert.Equal(Path.Combine(prefix, "drive_c", "users", "steamuser", "AppData", "Roaming", "Echelon"),
            ManagerMigrationViewModel.GetDefaultDataPath(ExternalManagerKind.Echelon, false, prefix));
        Assert.Equal(Path.Combine(prefix, "drive_c", "users", "steamuser", "AppData", "Local", "hd2arsenal"),
            ManagerMigrationViewModel.GetDefaultDataPath(ExternalManagerKind.HD2Arsenal, false, prefix));
        Assert.Equal(Path.Combine(prefix, "drive_c", "users", "steamuser", "AppData", "Local", "HD2ModManager", "Mods"),
            ManagerMigrationViewModel.GetDefaultDataPath(ExternalManagerKind.Helldivers2ModManager, false, prefix));
    }

    [Fact]
    public void MigrationDefaultDataPath_OnWindows_UsesAppDataFolders()
    {
        Assert.EndsWith(Path.Combine("Echelon"), ManagerMigrationViewModel.GetDefaultDataPath(
            ExternalManagerKind.Echelon, isWindows: true, protonPrefix: null));
        Assert.EndsWith(Path.Combine("hd2arsenal"), ManagerMigrationViewModel.GetDefaultDataPath(
            ExternalManagerKind.HD2Arsenal, isWindows: true, protonPrefix: null));
        Assert.EndsWith(Path.Combine("HD2ModManager", "Mods"), ManagerMigrationViewModel.GetDefaultDataPath(
            ExternalManagerKind.Helldivers2ModManager, isWindows: true, protonPrefix: null));
    }
}
