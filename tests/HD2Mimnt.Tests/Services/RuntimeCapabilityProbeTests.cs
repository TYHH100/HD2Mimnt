using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.UI.Services;
using Moq;

namespace HD2Mimnt.Tests.Services;

public sealed class RuntimeCapabilityProbeTests
{
    [Fact]
    public void Capture_IsolatedSandbox_ReturnsAllEntriesInFixedOrder()
    {
        var sandbox = new Mock<IPluginSandbox>();
        sandbox.Setup(s => s.Probe(It.IsAny<PluginSandboxPolicy>())).Returns(PluginSandboxStatus.Bubblewrap());
        var baseDirectory = Path.Combine(Path.GetTempPath(), "hd2mimnt-probe-" + Guid.NewGuid().ToString("N"));

        var entries = RuntimeCapabilityProbe.Capture(sandbox.Object, baseDirectory, () => 42, isWindows: false);

        Assert.Equal(["os", "sandbox", "bwrap", "fonts", "7zip"], entries.Select(e => e.Name));
        Assert.Equal("bubblewrap", entries.Single(e => e.Name == "sandbox").Value);
        Assert.Equal("42", entries.Single(e => e.Name == "fonts").Value);
        Assert.Contains(Path.Combine("Tools", "7zip", "7zz"), entries.Single(e => e.Name == "7zip").Value);
    }

    [Fact]
    public void Capture_UnisolatedSandbox_ReportsReason()
    {
        var sandbox = new Mock<IPluginSandbox>();
        sandbox.Setup(s => s.Probe(It.IsAny<PluginSandboxPolicy>()))
            .Returns(PluginSandboxStatus.None("未找到 bubblewrap（bwrap）"));
        var baseDirectory = Path.Combine(Path.GetTempPath(), "hd2mimnt-probe-" + Guid.NewGuid().ToString("N"));

        var entries = RuntimeCapabilityProbe.Capture(sandbox.Object, baseDirectory, () => 0, isWindows: true);

        Assert.Equal("未隔离（未找到 bubblewrap（bwrap））", entries.Single(e => e.Name == "sandbox").Value);
    }

    [Fact]
    public void Capture_FontProbeThrows_ReportsFailureWithoutThrowing()
    {
        var sandbox = new Mock<IPluginSandbox>();
        sandbox.Setup(s => s.Probe(It.IsAny<PluginSandboxPolicy>())).Returns(PluginSandboxStatus.None());

        var entries = RuntimeCapabilityProbe.Capture(
            sandbox.Object,
            Path.Combine(Path.GetTempPath(), "hd2mimnt-probe"),
            () => throw new InvalidOperationException("boom"),
            isWindows: true);

        Assert.Equal("枚举失败（InvalidOperationException）", entries.Single(e => e.Name == "fonts").Value);
    }

    [Fact]
    public void DescribeSevenZip_ExistingTool_ReturnsFullPath()
    {
        var root = Path.Combine(Path.GetTempPath(), "hd2mimnt-probe-" + Guid.NewGuid().ToString("N"));
        var toolDirectory = Path.Combine(root, "Tools", "7zip");
        Directory.CreateDirectory(toolDirectory);
        var expected = Path.Combine(toolDirectory, "7zz");
        try
        {
            File.WriteAllText(expected, string.Empty);

            Assert.Equal(expected, RuntimeCapabilityProbe.DescribeSevenZip(root, isWindows: false));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DescribeSevenZip_MissingTool_ReportsRelativePath()
    {
        var root = Path.Combine(Path.GetTempPath(), "hd2mimnt-probe-" + Guid.NewGuid().ToString("N"));

        var description = RuntimeCapabilityProbe.DescribeSevenZip(root, isWindows: true);

        Assert.Equal($"缺失（{Path.Combine("Tools", "7zip", "7za.exe")}）", description);
    }

    [Fact]
    public void DescribeBubblewrap_Windows_ReportsNotApplicableWithoutTouchingLinuxPaths()
        => Assert.Equal("不适用（Windows）", RuntimeCapabilityProbe.DescribeBubblewrap(isWindows: true));

    [Fact]
    public void Format_JoinsEntriesAsKeyValuePairs()
    {
        var text = RuntimeCapabilityProbe.Format(
        [
            new RuntimeCapabilityEntry("os", "Linux"),
            new RuntimeCapabilityEntry("fonts", "12"),
        ]);

        Assert.Equal("os=Linux；fonts=12", text);
    }
}
