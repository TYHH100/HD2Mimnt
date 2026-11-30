using System.Reflection;
using System.Runtime.Versioning;
using HD2Mimnt.Application.Services;
using HD2Mimnt.PluginHost;

namespace HD2Mimnt.Tests.Plugins;

public sealed class PluginLoaderTests : IDisposable
{
    private readonly string _pluginDirectory = Path.Combine(Path.GetTempPath(), $"hd2mimnt-net48-plugin-{Guid.NewGuid():N}");

    [Fact]
    public async Task LoadPluginAsync_Net48AssemblyWithDependency_ShouldExecuteCommand()
    {
        CopyFixture();
        using var loader = new PluginLoader("framework-fixture");

        var plugin = await loader.LoadPluginAsync(
            Path.Combine(_pluginDirectory, "HD2Mimnt.PluginFixtures.dll"),
            Path.Combine(_pluginDirectory, "manifest.json"));

        var targetFramework = plugin.GetType().Assembly
            .GetCustomAttribute<TargetFrameworkAttribute>()!.FrameworkName;
        Assert.Equal(".NETFramework,Version=v4.8", targetFramework);
        Assert.True(loader.TryGetCommand("framework-fixture", out var command));

        var result = await command.ExecuteAsync(null!, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal("net48-dependency-ok", result.Message);
    }

    [Fact]
    public async Task PluginHostManager_Net48AssemblyWithDependency_ShouldExecuteCommand()
    {
        CopyFixture();
        var manager = new PluginHostManager();
        const string pluginId = "com.hd2mimnt.fixtures.framework";

        try
        {
            var started = await manager.StartPluginAsync(pluginId,
                Path.Combine(_pluginDirectory, "HD2Mimnt.PluginFixtures.dll"),
                Path.Combine(_pluginDirectory, "manifest.json"));
            Assert.True(started.Success, started.Error);

            var result = await manager.ExecutePluginCommandAsync(pluginId, "framework-fixture");

            Assert.True(result.Success, result.Error);
            Assert.Equal("net48-dependency-ok", result.Message);
        }
        finally
        {
            await manager.StopPluginAsync(pluginId);
        }
    }

    private void CopyFixture()
    {
        Directory.CreateDirectory(_pluginDirectory);
        var fixtureDirectory = Path.Combine(AppContext.BaseDirectory, "PluginFixtures", "net48");
        foreach (var source in Directory.EnumerateFiles(fixtureDirectory, "*.dll"))
        {
            File.Copy(source, Path.Combine(_pluginDirectory, Path.GetFileName(source)));
        }
        File.Copy(Path.Combine(fixtureDirectory, "manifest.json"), Path.Combine(_pluginDirectory, "manifest.json"));
    }

    public void Dispose()
    {
        if (!Directory.Exists(_pluginDirectory))
        {
            return;
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Directory.Delete(_pluginDirectory, recursive: true);
    }
}
