using System.Text.Json;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.IPC;
using HD2Mimnt.PluginSDK;
using Moq;
using Xunit;

namespace HD2Mimnt.Tests.Plugins;

/// <summary>
/// 真实宿主进程（HD2Mimnt.PluginHost.exe）端到端回归：
/// Lua 命令经通用请求通道读取只读数据（主程序代理），并能接收事件通知与返回结果。
/// </summary>
public class PluginHostDataChannelTests : IDisposable
{
    private const string PluginId = "com.hd2mimnt.fixtures.data-channel";
    private readonly string _directory;

    public PluginHostDataChannelTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "hd2mimnt-plugin-host-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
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

    [Fact]
    public async Task RealHost_ReadsModsViaDataChannel_AndHandlesEvent()
    {
        var manifestPath = Path.Combine(_directory, "manifest.json");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "id": "com.hd2mimnt.fixtures.data-channel",
              "name": "数据通道测试",
              "version": "1.0.0",
              "apiVersion": "1.6.0",
              "kind": "lua",
              "script": "main.lua",
              "events": ["mod.imported"],
              "commands": [{ "name": "list", "displayName": "列出模组" }]
            }
            """);
        var scriptPath = Path.Combine(_directory, "main.lua");
        await File.WriteAllTextAsync(scriptPath, """
            function on_command(name, args)
              local all = hd2.mods.all()
              return hd2.result.ok("mods:" .. tostring(#all) .. ":" .. tostring(all[1].name))
            end

            function on_mod_imported(mod)
              return hd2.result.ok("imported:" .. tostring(mod.name))
            end
            """);

        var modId = Guid.NewGuid();
        var broker = new Mock<IPluginDataBroker>();
        string? capturedCapability = null;
        string? capturedOperation = null;
        broker.Setup(b => b.HandleAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string?, string, CancellationToken>((capability, operation, _, _, _) =>
            {
                capturedCapability = capability;
                capturedOperation = operation;
            })
            .ReturnsAsync(() => PluginDataOutcome.Ok(JsonSerializer.Serialize(
                new List<PluginModInfo> { new() { Id = modId, Name = "示例模组" } },
                PluginDataJson.Options)));

        var checker = new Mock<IPluginPermissionChecker>();
        checker.Setup(c => c.GetPermissionModeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Sandbox");
        checker.Setup(c => c.GetGrantedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string> { "mods.read" });

        var manager = new PluginHostManager(permissionChecker: checker.Object, dataBroker: broker.Object);
        try
        {
            var started = await manager.StartPluginAsync(PluginId, scriptPath, manifestPath);
            Assert.True(started.Success, started.Error);

            var command = await manager.ExecutePluginCommandAsync(PluginId, "list");
            Assert.True(command.Success, command.Error);
            Assert.Equal("mods:1:示例模组", command.Message);

            var eventResult = await manager.ExecutePluginEventAsync(
                PluginId, "mod.imported", "{\"name\":\"示例\"}", TimeSpan.FromSeconds(5));
            Assert.True(eventResult.Success, eventResult.Error);
            Assert.Equal("imported:示例", eventResult.Message);

            broker.Verify(b => b.HandleAsync(
                PluginDataCapabilities.Mods, PluginDataOperations.GetAllMods, null,
                PluginId, It.IsAny<CancellationToken>()), Times.Once);
            Assert.Equal(PluginDataCapabilities.Mods, capturedCapability);
            Assert.Equal(PluginDataOperations.GetAllMods, capturedOperation);
        }
        finally
        {
            await manager.StopPluginAsync(PluginId);
        }
    }
}
