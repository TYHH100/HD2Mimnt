using HD2Mimnt.Infrastructure.ModelConversion.Ias2;
using Xunit;

namespace HD2Mimnt.Tests.ModelConversion;

public sealed class Ias2PreviewTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ias2-preview-" + Guid.NewGuid().ToString("N"));

    public Ias2PreviewTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void Resolve_ManagerThumbnailWins()
    {
        var thumbnail = Write("thumb.png", [1, 2, 3]);
        Write("manifest.json", """{"IconPath":"icon.png"}"""u8.ToArray());
        Write("icon.png", [9, 9]);

        var preview = Ias2Preview.Resolve(_root, thumbnail);

        Assert.NotNull(preview);
        Assert.Equal("preview.png", preview.Name);
        Assert.Equal([1, 2, 3], preview.Data);
    }

    [Fact]
    public void Resolve_FallsBackToDeclaredIcon()
    {
        Write("manifest.json", """{"IconPath":"art/cover.jpg"}"""u8.ToArray());
        Directory.CreateDirectory(Path.Combine(_root, "art"));
        Write("art/cover.jpg", [7, 7, 7]);

        var preview = Ias2Preview.Resolve(_root, null);

        Assert.NotNull(preview);
        Assert.Equal("preview.jpg", preview.Name);
        Assert.Equal([7, 7, 7], preview.Data);
    }

    [Fact]
    public void Resolve_FallsBackToRootImage()
    {
        Write("screenshot.png", [5]);

        var preview = Ias2Preview.Resolve(_root, null);

        Assert.NotNull(preview);
        Assert.Equal([5], preview.Data);
    }

    [Fact]
    public void Resolve_PrefersNamedImageOverAlphabetical()
    {
        Write("aaa.png", [1]);
        Write("preview.png", [2]);

        Assert.Equal([2], Ias2Preview.Resolve(_root, null)!.Data);
    }

    [Fact]
    public void Resolve_IgnoresIconOutsideModRoot()
    {
        var outside = Path.Combine(Path.GetTempPath(), "ias2-outside-" + Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(outside, [3]);
        try
        {
            var json = "{\"IconPath\":\"" + outside.Replace("\\", "/") + "\"}";
            Write("manifest.json", System.Text.Encoding.UTF8.GetBytes(json));

            Assert.Null(Ias2Preview.Resolve(_root, null));
        }
        finally
        {
            try { File.Delete(outside); } catch (IOException) { }
        }
    }

    [Fact]
    public void Resolve_NoImageReturnsNull()
    {
        Write("manifest.json", """{"Name":"没有图"}"""u8.ToArray());

        Assert.Null(Ias2Preview.Resolve(_root, null));
    }

    [Fact]
    public void Resolve_MissingThumbnailFallsThrough()
    {
        Write("preview.png", [4]);

        var preview = Ias2Preview.Resolve(_root, Path.Combine(_root, "gone.png"));

        Assert.NotNull(preview);
        Assert.Equal([4], preview.Data);
    }

    private string Write(string relative, byte[] data)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        return path;
    }
}
