using HD2Mimnt.UI.Services;

namespace HD2Mimnt.Tests.Services;

public sealed class BackgroundImageResolverTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hd2mimnt-bg-resolver-" + Guid.NewGuid().ToString("N"));

    public BackgroundImageResolverTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Resolve_RandomOnStartup_ShouldPickOnlySupportedFolderImages()
    {
        var folder = Path.Combine(_root, "backgrounds");
        Directory.CreateDirectory(folder);
        var first = Path.Combine(folder, "a.png");
        var second = Path.Combine(folder, "b.JPG");
        File.WriteAllText(first, "a");
        File.WriteAllText(second, "b");
        File.WriteAllText(Path.Combine(folder, "note.txt"), "ignored");

        // 排序后索引 0 为 a.png、索引 1 为 b.JPG；固定随机数验证确实使用随机索引。
        Assert.Equal(first, BackgroundImageResolver.Resolve(null, folder, randomOnStartup: true, new FixedRandom(0)));
        Assert.Equal(second, BackgroundImageResolver.Resolve(null, folder, randomOnStartup: true, new FixedRandom(1)));
    }

    [Fact]
    public void Resolve_RandomOff_ShouldPreferExistingSingleImageOverFolder()
    {
        var folder = Path.Combine(_root, "backgrounds");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "folder.png"), "folder");
        var single = Path.Combine(_root, "single.png");
        File.WriteAllText(single, "single");

        Assert.Equal(single, BackgroundImageResolver.Resolve(single, folder, randomOnStartup: false));
    }

    [Fact]
    public void Resolve_SingleImageMissing_ShouldFallbackToFirstFolderImage()
    {
        var folder = Path.Combine(_root, "backgrounds");
        Directory.CreateDirectory(folder);
        var first = Path.Combine(folder, "a.png");
        File.WriteAllText(Path.Combine(folder, "b.png"), "b");
        File.WriteAllText(first, "a");

        Assert.Equal(first, BackgroundImageResolver.Resolve(Path.Combine(_root, "missing.png"), folder, randomOnStartup: false));
    }

    [Fact]
    public void Resolve_FolderEmptyOrMissing_ShouldReturnNullOrSingleImage()
    {
        var empty = Path.Combine(_root, "empty");
        Directory.CreateDirectory(empty);
        File.WriteAllText(Path.Combine(empty, "readme.txt"), "no image");

        Assert.Null(BackgroundImageResolver.Resolve(null, empty, randomOnStartup: true));
        Assert.Null(BackgroundImageResolver.Resolve(null, Path.Combine(_root, "missing-folder"), randomOnStartup: true));

        var single = Path.Combine(_root, "single.png");
        File.WriteAllText(single, "single");
        Assert.Equal(single, BackgroundImageResolver.Resolve(single, Path.Combine(_root, "missing-folder"), randomOnStartup: true));
    }

    [Fact]
    public void Resolve_NoSource_ShouldReturnNull()
    {
        Assert.Null(BackgroundImageResolver.Resolve(string.Empty, string.Empty, randomOnStartup: false));
        Assert.Null(BackgroundImageResolver.Resolve(null, null, randomOnStartup: true));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class FixedRandom(int value) : Random
    {
        public override int Next(int maxValue) => Math.Clamp(value, 0, maxValue - 1);
    }
}
