using System.Threading;
using System.Threading.Tasks;
using HD2Mimnt.PluginFixtures.Dependency;
using HD2Mimnt.PluginSDK;

namespace HD2Mimnt.PluginFixtures;

public sealed class FrameworkFixturePlugin : IPlugin
{
    public PluginManifest Manifest { get; } = new()
    {
        Id = "com.hd2mimnt.fixtures.framework",
        Name = "Framework fixture",
        Version = "1.0.0",
        ApiVersion = PluginSdkInfo.Version,
        Runtime = "net48",
        Assembly = "HD2Mimnt.PluginFixtures.dll",
        EntryType = typeof(FrameworkFixturePlugin).FullName!
    };

    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ShutdownAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public sealed class FrameworkFixtureCommand : IPluginCommand
{
    public PluginCommandDescriptor Descriptor { get; } = new() { Name = "framework-fixture", DisplayName = "Framework fixture" };

    public Task<PluginResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(PluginResult.Ok(FixtureDependency.Message));
}
