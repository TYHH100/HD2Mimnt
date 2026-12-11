using HD2Mimnt.Core.IO;

namespace HD2Mimnt.Tests.IO;

public sealed class PluginPackageLayoutTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hd2mimnt-plugin-layout-{Guid.NewGuid():N}");

    public PluginPackageLayoutTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void ResolveEntryPath_RootAssembly_ShouldTakePrecedence()
    {
        var rootAssembly = WriteFile("Plugin.dll");
        WriteFile(Path.Combine("net10.0", "Plugin.dll"));
        WriteFile(Path.Combine("net48", "Plugin.dll"));

        var resolved = PluginPackageLayout.ResolveEntryPath(_root, "Plugin.dll");

        Assert.Equal(rootAssembly, resolved);
    }

    [Fact]
    public void ResolveEntryPath_MultipleTargets_ShouldPreferNet10()
    {
        var net10Assembly = WriteFile(Path.Combine("net10.0", "Plugin.dll"));
        WriteFile(Path.Combine("net48", "Plugin.dll"));

        var resolved = PluginPackageLayout.ResolveEntryPath(_root, "Plugin.dll");

        Assert.Equal(net10Assembly, resolved);
    }

    [Fact]
    public void ResolveEntryPath_OnlyNet48_ShouldResolveFallback()
    {
        var net48Assembly = WriteFile(Path.Combine("net48", "Plugin.dll"));

        var resolved = PluginPackageLayout.ResolveEntryPath(_root, "Plugin.dll");

        Assert.Equal(net48Assembly, resolved);
    }

    [Fact]
    public void ResolveEntryPath_ExplicitSubdirectory_ShouldNotApplyFallback()
    {
        WriteFile(Path.Combine("net48", "Plugin.dll"));

        var resolved = PluginPackageLayout.ResolveEntryPath(_root, Path.Combine("missing", "Plugin.dll"));

        Assert.Equal(Path.Combine(_root, "missing", "Plugin.dll"), resolved);
        Assert.False(File.Exists(resolved));
    }

    [Fact]
    public void ResolveEntryPath_Traversal_ShouldBeRejected()
    {
        Assert.Throws<InvalidDataException>(() =>
            PluginPackageLayout.ResolveEntryPath(_root, Path.Combine("..", "outside.dll")));
    }

    private string WriteFile(string relativePath)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "fixture");
        return path;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
