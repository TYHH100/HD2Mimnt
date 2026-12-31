using HD2Mimnt.Core.IO;

namespace HD2Mimnt.Tests.IO;

public sealed class PathComparerTests
{
    [Fact]
    public void Equals_FollowsPlatformCaseSensitivity()
    {
        var left = Path.Combine("data", "Data", "a.patch_0");
        var right = Path.Combine("data", "data", "a.patch_0");
        Assert.Equal(!OperatingSystem.IsWindows(), !PathComparer.Equals(left, right));
    }

    [Fact]
    public void Comparer_MatchesComparisonRule()
    {
        var set = new HashSet<string>(PathComparer.Comparer)
        {
            Path.Combine("Data", "File.txt"),
            Path.Combine("Data", "file.txt")
        };
        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 2, set.Count);
    }

    [Fact]
    public void PathGuard_IsInsideRoot_RespectsPlatformCaseSensitivity()
    {
        var temp = Path.Combine(Path.GetTempPath(), "PathComparerTests");
        var root = Path.Combine(temp, "Root");
        var inside = Path.Combine(temp, "root", "file.txt");
        Assert.Equal(OperatingSystem.IsWindows(), PathGuard.IsInsideRoot(root, inside));
    }

    [Fact]
    public void NormalizeKey_OnlyUppercasesOnWindows()
    {
        Assert.Equal(OperatingSystem.IsWindows() ? "DATA/FILE.TXT" : "Data/File.txt",
            PathComparer.NormalizeKey("Data/File.txt"));
    }

    [Fact]
    [Trait("Platform", "Linux")]
    public void LinuxOnly_SameDirectoryFilesDifferingByCase_AreDistinct()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "hd2mimnt-case-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "Data.txt"), "upper");
            File.WriteAllText(Path.Combine(root, "data.txt"), "lower");
            var files = Directory.EnumerateFiles(root).Select(Path.GetFileName).OfType<string>()
                .ToHashSet(PathComparer.Comparer);
            Assert.Equal(2, files.Count);
            Assert.Contains("Data.txt", files);
            Assert.Contains("data.txt", files);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
