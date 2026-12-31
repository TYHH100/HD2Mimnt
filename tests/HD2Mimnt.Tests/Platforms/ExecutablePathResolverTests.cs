using HD2Mimnt.Core.Platforms;

namespace HD2Mimnt.Tests.Platforms;

public sealed class ExecutablePathResolverTests
{
    [Theory]
    [InlineData("HD2Mimnt.PluginHost", true, "HD2Mimnt.PluginHost.exe")]
    [InlineData("HD2Mimnt.PluginHost", false, "HD2Mimnt.PluginHost")]
    [InlineData("HD2Mimnt.Worker", true, "HD2Mimnt.Worker.exe")]
    [InlineData("HD2Mimnt.Worker", false, "HD2Mimnt.Worker")]
    public void ExecutableName_PlatformSpecific_ReturnsExpectedName(string baseName, bool isWindows, string expected)
        => Assert.Equal(expected, ExecutablePathResolver.ExecutableName(baseName, isWindows));

    [Theory]
    [InlineData(true, "HD2Mimnt.Agent.exe")]
    [InlineData(false, "HD2Mimnt.Agent")]
    public void Resolve_ExplicitPlatform_CombinesBaseDirectoryAndName(bool isWindows, string fileName)
    {
        var baseDirectory = Path.Combine(Path.GetTempPath(), "hd2mimnt-base");
        Assert.Equal(
            Path.Combine(baseDirectory, fileName),
            ExecutablePathResolver.Resolve(baseDirectory, "HD2Mimnt.Agent", isWindows));
    }

    [Fact]
    public void ExecutableName_Default_UsesCurrentPlatform()
    {
        var expected = OperatingSystem.IsWindows() ? "HD2Mimnt.Cli.exe" : "HD2Mimnt.Cli";
        Assert.Equal(expected, ExecutablePathResolver.ExecutableName("HD2Mimnt.Cli"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ExecutableName_BlankName_ThrowsArgumentException(string baseName)
        => Assert.Throws<ArgumentException>(() => ExecutablePathResolver.ExecutableName(baseName, isWindows: true));
}
