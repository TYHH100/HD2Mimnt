using System.Text;
using HD2Mimnt.Infrastructure.Scheduling;

namespace HD2Mimnt.Tests.Scheduling;

public sealed class ProtonGameProcessLocatorTests : IDisposable
{
    private const string GameDirectory = "/home/awa/.local/share/Steam/steamapps/common/Helldivers 2";
    private const string GameExeInWine =
        "Z:\\home\\awa\\.local\\share\\Steam\\steamapps\\common\\Helldivers 2\\bin\\helldivers2.exe";
    private readonly string _procRoot;

    public ProtonGameProcessLocatorTests()
    {
        _procRoot = Path.Combine(Path.GetTempPath(), "hd2mimnt-proc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_procRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_procRoot, recursive: true); } catch (IOException) { }
    }

    private void WriteProcess(int pid, string comm, params string[] arguments)
    {
        var directory = Path.Combine(_procRoot, pid.ToString());
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "comm"), comm + "\n");
        var payload = string.Join('\0', arguments) + "\0";
        File.WriteAllBytes(Path.Combine(directory, "cmdline"), Encoding.UTF8.GetBytes(payload));
    }

    [Fact]
    public void FindGameProcess_MatchesWineCmdlinePathAndIgnoresAuxiliaryProcesses()
    {
        WriteProcess(100, "wineserver", "wineserver");
        WriteProcess(200, "services.exe", "C:\\windows\\system32\\services.exe");
        WriteProcess(250, "helldivers2.exe", "Z:\\somewhere\\else\\bin\\helldivers2.exe");
        WriteProcess(300, "helldivers2.exe", "Z:\\home\\awa\\.local\\share\\Steam\\steamapps\\common\\Helldivers 2\\bin\\helldivers2.exe",
            "-steam");

        var found = new ProtonGameProcessLocator(_procRoot).FindGameProcess(GameDirectory);

        Assert.NotNull(found);
        Assert.Equal(300, found!.ProcessId);
        Assert.Equal(Path.GetFullPath(Path.Combine(GameDirectory, "bin", "helldivers2.exe")), found.ImagePath);
    }

    [Fact]
    public void FindGameProcess_PrefersGameCommOverFallback()
    {
        WriteProcess(400, "wine64-preloader", GameExeInWine);
        WriteProcess(500, "helldivers2.exe", GameExeInWine);

        var found = new ProtonGameProcessLocator(_procRoot).FindGameProcess(GameDirectory);

        Assert.NotNull(found);
        Assert.Equal(500, found!.ProcessId);
    }

    [Fact]
    public void FindGameProcess_ReturnsNullWhenNoProcessMatchesGameDirectory()
    {
        WriteProcess(100, "wineserver", "wineserver");
        WriteProcess(200, "helldivers2.exe", "Z:\\home\\awa\\SteamLibrary\\steamapps\\common\\Helldivers 2\\bin\\helldivers2.exe");

        Assert.Null(new ProtonGameProcessLocator(_procRoot).FindGameProcess(GameDirectory));
        Assert.Null(new ProtonGameProcessLocator(_procRoot).FindGameProcess(" "));
        Assert.Null(new ProtonGameProcessLocator(Path.Combine(_procRoot, "missing")).FindGameProcess(GameDirectory));
    }

    [Theory]
    [InlineData("Z:\\home\\a\\Helldivers 2\\bin\\helldivers2.exe", "/home/a/Helldivers 2/bin/helldivers2.exe")]
    [InlineData("\"/home/a/bin/helldivers2.exe\"", "/home/a/bin/helldivers2.exe")]
    [InlineData("C:/users/steamuser/bin/helldivers2.exe", "/users/steamuser/bin/helldivers2.exe")]
    [InlineData("relative/helldivers2.exe", null)]
    [InlineData("", null)]
    public void NormalizeGamePath_NormalizesWineAndUnixPaths(string input, string? expected)
    {
        Assert.Equal(expected, ProtonGameProcessLocator.NormalizeGamePath(input));
    }
}
