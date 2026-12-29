using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.PluginSDK;
using Moq;
using Xunit;

namespace HD2Mimnt.Tests.Services;

/// <summary>
/// 插件事件分发：只投递给声明了对应事件的已启用插件，未声明/停用/纯网页插件跳过，
/// 别名归一化，事件失败不向调用方抛出。
/// </summary>
public class PluginEventDispatcherTests : IDisposable
{
    private readonly Mock<IPluginService> _pluginService = new();
    private readonly Mock<IPluginRepository> _pluginRepo = new();
    private readonly PluginEventDispatcher _dispatcher;
    private readonly string _directory;

    public PluginEventDispatcherTests()
    {
        _dispatcher = new PluginEventDispatcher(_pluginService.Object, _pluginRepo.Object);
        _directory = Path.Combine(Path.GetTempPath(), "hd2mimnt-plugin-event-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _pluginService
            .Setup(s => s.ExecutePluginEventAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PluginOperationResult.SuccessResult());
        _pluginService
            .Setup(s => s.CheckPermissionAsync(It.IsAny<string>(), PluginPermissions.EventsReceive, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private Plugin CreatePlugin(string id, bool enabled, string? eventsJson)
    {
        var manifestPath = Path.Combine(_directory, $"{id}.manifest.json");
        var events = eventsJson is null ? string.Empty : $", \"events\": {eventsJson}";
        File.WriteAllText(manifestPath, $$"""
            {
              "id": "{{id}}",
              "name": "事件测试",
              "version": "1.0.0",
              "apiVersion": "1.6.0",
              "kind": "lua",
              "script": "main.lua"{{events}}
            }
            """);
        return new Plugin { Id = id, Name = "事件测试", ManifestPath = manifestPath, Enabled = enabled };
    }

    [Fact]
    public async Task DispatchNow_CallsServiceForDeclaredEvent()
    {
        var plugin = CreatePlugin("com.test.events", enabled: true, eventsJson: "[\"mod.imported\"]");
        _pluginRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<Plugin> { plugin });

        await _dispatcher.DispatchNowAsync(new PluginEvent("mod.imported", "{\"name\":\"示例\"}"));

        _pluginService.Verify(s => s.ExecutePluginEventAsync(
            "com.test.events", "mod.imported", "{\"name\":\"示例\"}", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DispatchNow_NormalizesAliasBeforeDispatch()
    {
        var plugin = CreatePlugin("com.test.alias", enabled: true, eventsJson: "[\"on_mod_deleted\"]");
        _pluginRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<Plugin> { plugin });

        await _dispatcher.DispatchNowAsync(new PluginEvent("mod.deleted", "{}"));

        _pluginService.Verify(s => s.ExecutePluginEventAsync(
            "com.test.alias", "mod.deleted", "{}", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DispatchNow_SkipsPluginWithoutEventDeclaration()
    {
        var plugin = CreatePlugin("com.test.none", enabled: true, eventsJson: null);
        _pluginRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<Plugin> { plugin });

        await _dispatcher.DispatchNowAsync(new PluginEvent("mod.imported", "{}"));

        _pluginService.Verify(s => s.ExecutePluginEventAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DispatchNow_SkipsDisabledPlugin()
    {
        var plugin = CreatePlugin("com.test.disabled", enabled: false, eventsJson: "[\"mod.imported\"]");
        _pluginRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<Plugin> { plugin });

        await _dispatcher.DispatchNowAsync(new PluginEvent("mod.imported", "{}"));

        _pluginService.Verify(s => s.ExecutePluginEventAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DispatchNow_UnknownEvent_DoesNothing()
    {
        var plugin = CreatePlugin("com.test.unknown", enabled: true, eventsJson: "[\"mod.imported\"]");
        _pluginRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<Plugin> { plugin });

        await _dispatcher.DispatchNowAsync(new PluginEvent("not.an.event", "{}"));

        _pluginService.Verify(s => s.ExecutePluginEventAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DispatchNow_ServiceFailure_DoesNotThrow()
    {
        var plugin = CreatePlugin("com.test.failure", enabled: true, eventsJson: "[\"deployment.post\"]");
        _pluginRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<Plugin> { plugin });
        _pluginService
            .Setup(s => s.ExecutePluginEventAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        var exception = await Record.ExceptionAsync(() => _dispatcher.DispatchNowAsync(new PluginEvent("deployment.post", "{}")));

        Assert.Null(exception);
    }
}
