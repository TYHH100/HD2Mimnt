using HD2Mimnt.Core.IO;
using HD2Mimnt.Infrastructure.Deployment;

namespace HD2Mimnt.Tests.IO;

public sealed class FileIdentityTests
{
    [Fact]
    public void IsSameFile_MissingPaths_ReturnsFalse()
    {
        var root = Path.Combine(Path.GetTempPath(), "hd2-fileidentity-" + Guid.NewGuid().ToString("N"));
        Assert.False(FileIdentity.IsSameFile(Path.Combine(root, "a"), Path.Combine(root, "b")));
    }

    [Fact]
    public void IsSameVolume_NonExistentChildPath_UsesNearestExistingAncestor()
    {
        var root = Path.Combine(Path.GetTempPath(), "hd2-fileidentity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Assert.True(FileIdentity.IsSameVolume(root, Path.Combine(root, "a", "b", "c.bin")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task IsSameFile_LinuxHardLink_DetectsSameFileAndRejectsCopies()
    {
        if (!OperatingSystem.IsLinux()) return;

        var root = Path.Combine(Path.GetTempPath(), "hd2-fileidentity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "source.bin");
            var link = Path.Combine(root, "link.bin");
            var copy = Path.Combine(root, "copy.bin");
            await File.WriteAllBytesAsync(source, [1, 2, 3]);

            // 只有一条链接的普通文件不是“目标指向源”的硬链接关系。
            Assert.False(FileIdentity.IsSameFile(source, source));

            var method = new HardLinkDeploymentMethod();
            Assert.True(await method.DeployFileAsync(source, link));
            Assert.True(FileIdentity.IsSameFile(source, link));
            Assert.True(FileIdentity.IsSameFile(link, source));
            Assert.True(await method.IsUpToDateAsync(source, link));

            File.Copy(source, copy);
            Assert.False(FileIdentity.IsSameFile(source, copy));
            Assert.False(await method.IsUpToDateAsync(source, copy));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
