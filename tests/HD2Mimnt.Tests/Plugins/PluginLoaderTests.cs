using System.Reflection;
using System.Runtime.Versioning;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.IPC;
using HD2Mimnt.PluginHost;

namespace HD2Mimnt.Tests.Plugins;

public sealed class PluginLoaderTests
{
    private static string FixtureDirectory => Path.Combine(AppContext.BaseDirectory, "PluginFixtures", "net48");

    [Fact]
    public async Task LoadPluginAsync_Net48AssemblyWithDependency_ShouldExecuteCommand()
    {
        using var loader = new PluginLoader("framework-fixture");

        var plugin = await loader.LoadPluginAsync(
            Path.Combine(FixtureDirectory, "HD2Mimnt.PluginFixtures.dll"),
            Path.Combine(FixtureDirectory, "manifest.json"));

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
        var manager = new PluginHostManager();
        const string pluginId = "com.hd2mimnt.fixtures.framework";

        try
        {
            var started = await manager.StartPluginAsync(pluginId,
                Path.Combine(FixtureDirectory, "HD2Mimnt.PluginFixtures.dll"),
                Path.Combine(FixtureDirectory, "manifest.json"));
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
}
