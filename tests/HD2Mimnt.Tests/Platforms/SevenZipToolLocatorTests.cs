using HD2Mimnt.Core.Platforms;

namespace HD2Mimnt.Tests.Platforms;

public sealed class SevenZipToolLocatorTests
{
    [Theory]
    [InlineData(true, "7za.exe")]
    [InlineData(false, "7zz")]
    public void ExecutableName_PlatformSpecific_ReturnsExpectedName(bool isWindows, string expected)
        => Assert.Equal(expected, SevenZipToolLocator.ExecutableName(isWindows));

    [Theory]
    [InlineData(true, "7za.exe")]
    [InlineData(false, "7zz")]
    public void Resolve_ExplicitPlatform_CombinesBaseDirectoryAndToolDirectory(bool isWindows, string fileName)
    {
        var baseDirectory = Path.Combine(Path.GetTempPath(), "hd2mimnt-tools");

        Assert.Equal(
            Path.Combine(baseDirectory, "Tools", "7zip", fileName),
            SevenZipToolLocator.Resolve(baseDirectory, isWindows));
    }

    [Fact]
    public void ExecutableName_Default_UsesCurrentPlatform()
    {
        var expected = OperatingSystem.IsWindows() ? "7za.exe" : "7zz";
        Assert.Equal(expected, SevenZipToolLocator.ExecutableName());
    }

    [Fact]
    public void Find_BundledBinaryPresent_PrefersBundledOverPath()
    {
        var root = CreateEmptyDirectory();
        try
        {
            var bundledDirectory = Path.Combine(root, "Tools", "7zip");
            Directory.CreateDirectory(bundledDirectory);
            var bundled = Path.Combine(bundledDirectory, "7zz");
            File.WriteAllBytes(bundled, []);

            Assert.Equal(bundled, SevenZipToolLocator.Find(root, isWindows: false, pathVariable: root + Path.PathSeparator + GetTempDirectory()));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Find_LinuxWithoutBundledBinary_FallsBackToPath()
    {
        var root = CreateEmptyDirectory();
        var pathDirectory = CreateEmptyDirectory();
        try
        {
            var fromPath = Path.Combine(pathDirectory, "7z");
            File.WriteAllBytes(fromPath, []);

            Assert.Equal(fromPath, SevenZipToolLocator.Find(root, isWindows: false, pathVariable: pathDirectory));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(pathDirectory, recursive: true);
        }
    }

    [Fact]
    public void Find_WindowsWithoutBundledBinary_DoesNotUsePath()
    {
        var root = CreateEmptyDirectory();
        var pathDirectory = CreateEmptyDirectory();
        try
        {
            File.WriteAllBytes(Path.Combine(pathDirectory, "7za.exe"), []);

            Assert.Null(SevenZipToolLocator.Find(root, isWindows: true, pathVariable: pathDirectory));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(pathDirectory, recursive: true);
        }
    }

    [Fact]
    public void FindOnPath_Linux_PrefersSevenZipOverSevenZ()
    {
        var pathDirectory = CreateEmptyDirectory();
        try
        {
            var sevenZ = Path.Combine(pathDirectory, "7z");
            File.WriteAllBytes(sevenZ, []);
            Assert.Equal(sevenZ, SevenZipToolLocator.FindOnPath(pathDirectory, isWindows: false));

            var sevenZip = Path.Combine(pathDirectory, "7zz");
            File.WriteAllBytes(sevenZip, []);
            Assert.Equal(sevenZip, SevenZipToolLocator.FindOnPath(pathDirectory, isWindows: false));
        }
        finally
        {
            Directory.Delete(pathDirectory, recursive: true);
        }
    }

    private static string CreateEmptyDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "hd2mimnt-sevenzip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string GetTempDirectory() => Path.GetTempPath();
}
