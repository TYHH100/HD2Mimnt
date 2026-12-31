using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.IPC;
using HD2Mimnt.UI.Services;
using HD2Mimnt.UI.ViewModels;
using Moq;
using Xunit;

namespace HD2Mimnt.Tests.ViewModels;

public class PluginManagementViewModelTests
{
    private readonly Mock<IPluginService> _mockPluginService;
    private readonly PluginManagementViewModel _viewModel;

    public PluginManagementViewModelTests()
    {
        _mockPluginService = new Mock<IPluginService>();
        _viewModel = new PluginManagementViewModel(_mockPluginService.Object);
    }

    [Fact]
    public async Task InitializeAsync_LoadsPlugins()
    {
        // Arrange
        var plugins = new List<Plugin>
        {
            new Plugin { Id = "plugin1", Name = "Plugin 1", Version = "1.0.0", Enabled = true },
            new Plugin { Id = "plugin2", Name = "Plugin 2", Version = "2.0.0", Enabled = false }
        };

        _mockPluginService.Setup(s => s.GetAllPluginsAsync(default)).ReturnsAsync(plugins);
        _mockPluginService.Setup(s => s.GetPluginPermissionsAsync(It.IsAny<string>(), default))
            .ReturnsAsync(new List<PluginPermission>());

        // Act
        await _viewModel.InitializeAsync();

        // Assert
        Assert.Equal(2, _viewModel.InstalledPlugins.Count);
        Assert.Equal("Plugin 1", _viewModel.InstalledPlugins[0].Name);
        Assert.Equal("Plugin 2", _viewModel.InstalledPlugins[1].Name);
    }

    [Fact]
    public void InstallPluginCommand_RaisesManifestPickerRequest()
    {
        var requested = false;
        _viewModel.InstallManifestRequested += (_, _) => requested = true;

        _viewModel.InstallPluginCommand.Execute(null);

        Assert.True(requested);
    }

    [Fact]
    public async Task InstallPluginAsync_Success_RefreshesPlugins()
    {
        _mockPluginService
            .Setup(s => s.InstallPluginAsync("manifest.json", It.IsAny<PluginInstallConsent?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PluginOperationResult.SuccessResult("Installed"));
        _mockPluginService
            .Setup(s => s.GetAllPluginsAsync(default))
            .ReturnsAsync(new List<Plugin>
            {
                new Plugin { Id = "plugin1", Name = "Installed Plugin", Version = "1.0.0" }
            });
        _mockPluginService
            .Setup(s => s.GetPluginPermissionsAsync(It.IsAny<string>(), default))
            .ReturnsAsync(new List<PluginPermission>());

        await _viewModel.InstallPluginAsync("manifest.json");

        Assert.Single(_viewModel.InstalledPlugins);
        Assert.Equal("Installed Plugin", _viewModel.InstalledPlugins[0].Name);
        Assert.Equal("插件安装成功", _viewModel.StatusMessage);
    }

    [Fact]
    public async Task LoadPluginsAsync_UpdatesStatistics()
    {
        // Arrange
        var plugins = new List<Plugin>
        {
            new Plugin { Id = "plugin1", Name = "Plugin 1", Enabled = true },
            new Plugin { Id = "plugin2", Name = "Plugin 2", Enabled = true },
            new Plugin { Id = "plugin3", Name = "Plugin 3", Enabled = false }
        };

        _mockPluginService.Setup(s => s.GetAllPluginsAsync(default)).ReturnsAsync(plugins);
        _mockPluginService.Setup(s => s.GetPluginPermissionsAsync(It.IsAny<string>(), default))
            .ReturnsAsync(new List<PluginPermission>());

        // Act
        await _viewModel.LoadPluginsCommand.ExecuteAsync(null);

        // Assert
        Assert.Equal(3, _viewModel.TotalPlugins);
        Assert.Equal(2, _viewModel.EnabledPlugins);
        Assert.Equal(1, _viewModel.DisabledPlugins);
    }

    [Fact]
    public async Task LoadPluginsAsync_SetsStatusMessage()
    {
        // Arrange
        var plugins = new List<Plugin>
        {
            new Plugin { Id = "plugin1", Name = "Plugin 1" }
        };

        _mockPluginService.Setup(s => s.GetAllPluginsAsync(default)).ReturnsAsync(plugins);
        _mockPluginService.Setup(s => s.GetPluginPermissionsAsync(It.IsAny<string>(), default))
            .ReturnsAsync(new List<PluginPermission>());

        // Act
        await _viewModel.LoadPluginsCommand.ExecuteAsync(null);

        // Assert
        Assert.Equal("已加载 1 个插件", _viewModel.StatusMessage);
    }

    [Fact]
    public async Task LoadPluginsAsync_HandlesError()
    {
        // Arrange
        _mockPluginService.Setup(s => s.GetAllPluginsAsync(default))
            .ThrowsAsync(new Exception("Database error"));

        // Act
        await _viewModel.LoadPluginsCommand.ExecuteAsync(null);

        // Assert
        Assert.Contains("加载插件失败", _viewModel.StatusMessage);
        Assert.Contains("Database error", _viewModel.StatusMessage);
    }

    [Fact]
    public async Task EnablePluginAsync_Success_UpdatesPlugin()
    {
        // Arrange
        var plugin = new Plugin { Id = "plugin1", Name = "Test Plugin", Enabled = false };
        _mockPluginService.Setup(s => s.GetAllPluginsAsync(default)).ReturnsAsync(new List<Plugin> { plugin });
        _mockPluginService.Setup(s => s.GetPluginPermissionsAsync(It.IsAny<string>(), default))
            .ReturnsAsync(new List<PluginPermission>());

        await _viewModel.LoadPluginsCommand.ExecuteAsync(null);
        var pluginItem = _viewModel.InstalledPlugins[0];

        _mockPluginService.Setup(s => s.EnablePluginAsync(plugin.Id, default))
            .ReturnsAsync(PluginOperationResult.SuccessResult("Enabled"));

        // Act
        await _viewModel.EnablePluginCommand.ExecuteAsync(pluginItem);

        // Assert
        Assert.True(pluginItem.IsEnabled);
        Assert.Contains("已启用", _viewModel.StatusMessage);
        Assert.Equal(1, _viewModel.EnabledPlugins);
    }

    [Fact]
    public async Task EnablePluginAsync_Failure_ShowsError()
    {
        // Arrange
        var plugin = new Plugin { Id = "plugin1", Name = "Test Plugin", Enabled = false };
        _mockPluginService.Setup(s => s.GetAllPluginsAsync(default)).ReturnsAsync(new List<Plugin> { plugin });
        _mockPluginService.Setup(s => s.GetPluginPermissionsAsync(It.IsAny<string>(), default))
            .ReturnsAsync(new List<PluginPermission>());

        await _viewModel.LoadPluginsCommand.ExecuteAsync(null);
        var pluginItem = _viewModel.InstalledPlugins[0];

        _mockPluginService.Setup(s => s.EnablePluginAsync(plugin.Id, default))
            .ReturnsAsync(PluginOperationResult.ErrorResult("Plugin not found"));

        // Act
        await _viewModel.EnablePluginCommand.ExecuteAsync(pluginItem);

        // Assert
        Assert.False(pluginItem.IsEnabled);
        Assert.Contains("启用 Test Plugin 失败", _viewModel.StatusMessage);
    }

    [Fact]
    public async Task DisablePluginAsync_Success_UpdatesPlugin()
    {
        // Arrange
        var plugin = new Plugin { Id = "plugin1", Name = "Test Plugin", Enabled = true };
        _mockPluginService.Setup(s => s.GetAllPluginsAsync(default)).ReturnsAsync(new List<Plugin> { plugin });
        _mockPluginService.Setup(s => s.GetPluginPermissionsAsync(It.IsAny<string>(), default))
            .ReturnsAsync(new List<PluginPermission>());

        await _viewModel.LoadPluginsCommand.ExecuteAsync(null);
        var pluginItem = _viewModel.InstalledPlugins[0];

        _mockPluginService.Setup(s => s.DisablePluginAsync(plugin.Id, default))
            .ReturnsAsync(PluginOperationResult.SuccessResult("Disabled"));

        // Act
        await _viewModel.DisablePluginCommand.ExecuteAsync(pluginItem);

        // Assert
        Assert.False(pluginItem.IsEnabled);
        Assert.Contains("已停用", _viewModel.StatusMessage);
        Assert.Equal(0, _viewModel.EnabledPlugins);
    }

    [Fact]
    public async Task UninstallPluginAsync_Success_RemovesPlugin()
    {
        // Arrange
        var plugin = new Plugin { Id = "plugin1", Name = "Test Plugin" };
        _mockPluginService.Setup(s => s.GetAllPluginsAsync(default)).ReturnsAsync(new List<Plugin> { plugin });
        _mockPluginService.Setup(s => s.GetPluginPermissionsAsync(It.IsAny<string>(), default))
            .ReturnsAsync(new List<PluginPermission>());

        await _viewModel.LoadPluginsCommand.ExecuteAsync(null);
        var pluginItem = _viewModel.InstalledPlugins[0];

        _mockPluginService.Setup(s => s.UninstallPluginAsync(plugin.Id, default))
            .ReturnsAsync(PluginOperationResult.SuccessResult("Uninstalled"));

        // Act
        await _viewModel.UninstallPluginCommand.ExecuteAsync(pluginItem);

        // Assert
        Assert.Empty(_viewModel.InstalledPlugins);
        Assert.Contains("已卸载", _viewModel.StatusMessage);
        Assert.Equal(0, _viewModel.TotalPlugins);
    }

    [Fact]
    public async Task ViewExecutionHistoryAsync_LoadsHistory()
    {
        // Arrange
        var plugin = new Plugin { Id = "plugin1", Name = "Test Plugin" };
        var history = new List<PluginExecutionHistory>
        {
            new PluginExecutionHistory { Id = "h1", PluginId = "plugin1", Command = "Test" }
        };

        _mockPluginService.Setup(s => s.GetAllPluginsAsync(default)).ReturnsAsync(new List<Plugin> { plugin });
        _mockPluginService.Setup(s => s.GetPluginPermissionsAsync(It.IsAny<string>(), default))
            .ReturnsAsync(new List<PluginPermission>());
        _mockPluginService.Setup(s => s.GetExecutionHistoryAsync(plugin.Id, PluginExecutionHistoryViewModel.PageSize, 0, default))
            .ReturnsAsync(history);
        PluginExecutionHistoryViewModel? requested = null;
        _viewModel.ExecutionHistoryRequested += (_, vm) => requested = vm;

        await _viewModel.LoadPluginsCommand.ExecuteAsync(null);
        var pluginItem = _viewModel.InstalledPlugins[0];

        // Act
        await _viewModel.ViewExecutionHistoryCommand.ExecuteAsync(pluginItem);

        // Assert：读取全部记录并打开记录窗口
        Assert.Contains("已找到 Test Plugin 的 1 条运行记录", _viewModel.StatusMessage);
        Assert.NotNull(requested);
        Assert.Equal("Test Plugin", requested!.PluginName);
        Assert.Equal(1, requested.TotalCount);
        Assert.True(_viewModel.IsHistoryOpen);
    }

    [Fact]
    public async Task ViewAuditAsync_LoadsAllEntriesAndIntegrity()
    {
        var plugin = new Plugin { Id = "plugin1", Name = "Test Plugin" };
        var entries = new List<PluginAuditEntry>
        {
            new PluginAuditEntry
            {
                Id = "t1", TraceId = "t1", PluginId = "plugin1",
                Kind = PluginAuditKinds.Command, Action = "greet", Summary = "执行命令 greet"
            }
        };
        _mockPluginService.Setup(s => s.GetAllPluginsAsync(default)).ReturnsAsync(new List<Plugin> { plugin });
        _mockPluginService.Setup(s => s.GetPluginPermissionsAsync(It.IsAny<string>(), default))
            .ReturnsAsync(new List<PluginPermission>());
        _mockPluginService.Setup(s => s.GetAuditEntriesAsync(plugin.Id, PluginAuditViewModel.PageSize, 0, default))
            .ReturnsAsync(entries);
        _mockPluginService.Setup(s => s.VerifyAuditIntegrityAsync(plugin.Id, default))
            .ReturnsAsync(PluginAuditIntegrity.Ok(1));
        PluginAuditViewModel? requested = null;
        _viewModel.AuditRequested += (_, vm) => requested = vm;

        await _viewModel.LoadPluginsCommand.ExecuteAsync(null);
        var pluginItem = _viewModel.InstalledPlugins[0];

        await _viewModel.ViewAuditCommand.ExecuteAsync(pluginItem);

        Assert.Contains("已找到 Test Plugin 的 1 条运行记录", _viewModel.StatusMessage);
        Assert.NotNull(requested);
        Assert.Equal("Test Plugin", requested!.PluginName);
        Assert.Equal(1, requested.TotalEntries);
        Assert.True(requested.IsIntegrityOk);
    }

    [Fact]
    public async Task RefreshAsync_ReloadsPlugins()
    {
        // Arrange
        var plugins1 = new List<Plugin> { new Plugin { Id = "plugin1", Name = "Plugin 1" } };
        var plugins2 = new List<Plugin>
        {
            new Plugin { Id = "plugin1", Name = "Plugin 1" },
            new Plugin { Id = "plugin2", Name = "Plugin 2" }
        };

        _mockPluginService.SetupSequence(s => s.GetAllPluginsAsync(default))
            .ReturnsAsync(plugins1)
            .ReturnsAsync(plugins2);
        _mockPluginService.Setup(s => s.GetPluginPermissionsAsync(It.IsAny<string>(), default))
            .ReturnsAsync(new List<PluginPermission>());

        await _viewModel.LoadPluginsCommand.ExecuteAsync(null);
        Assert.Single(_viewModel.InstalledPlugins);

        // Act
        await _viewModel.RefreshCommand.ExecuteAsync(null);

        // Assert
        Assert.Equal(2, _viewModel.InstalledPlugins.Count);
    }

    [Fact]
    public async Task EnablePluginAsync_WithNullPlugin_DoesNothing()
    {
        // Act
        await _viewModel.EnablePluginCommand.ExecuteAsync(null);

        // Assert
        _mockPluginService.Verify(s => s.EnablePluginAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DisablePluginAsync_WithNullPlugin_DoesNothing()
    {
        // Act
        await _viewModel.DisablePluginCommand.ExecuteAsync(null);

        // Assert
        _mockPluginService.Verify(s => s.DisablePluginAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task LoadPluginsAsync_WithDeclaredCommands_PopulatesCommandButtons()
    {
        var plugins = new List<Plugin>
        {
            new Plugin { Id = "plugin1", Name = "Plugin 1", Version = "1.0.0", Enabled = true }
        };
        _mockPluginService.Setup(s => s.GetAllPluginsAsync(default)).ReturnsAsync(plugins);
        _mockPluginService.Setup(s => s.GetPluginPermissionsAsync(It.IsAny<string>(), default))
            .ReturnsAsync(new List<PluginPermission>());
        _mockPluginService.Setup(s => s.GetPluginCommandsAsync("plugin1", default))
            .ReturnsAsync(new List<PluginCommandInfo>
            {
                new() { Name = "scan", DisplayName = "扫描模组" }
            });

        await _viewModel.InitializeAsync();

        var item = Assert.Single(_viewModel.InstalledPlugins);
        var command = Assert.Single(item.Commands);
        Assert.Equal("扫描模组", command.DisplayName);
        Assert.Equal("scan", command.Name);
    }

    [Fact]
    public async Task RunCommandAsync_Success_ReportsResultInStatus()
    {
        _mockPluginService.Setup(s => s.ExecutePluginCommandAsync("plugin1", "scan", null, default))
            .ReturnsAsync(PluginOperationResult.SuccessResult("完成"));

        var item = new PluginItemViewModel(
            new Plugin { Id = "plugin1", Name = "Plugin 1" },
            new List<PluginPermission>(),
            new List<PluginCommandInfo> { new() { Name = "scan", DisplayName = "扫描" } },
            _viewModel.RunCommandAsync);

        await _viewModel.RunCommandAsync(item.Commands[0]);

        Assert.Contains("已执行", _viewModel.StatusMessage);
        Assert.Contains("完成", _viewModel.StatusMessage);
    }

    private static PluginItemViewModel CreateModeItem(string mode = "Sandbox")
        => new(
            new Plugin { Id = "plugin1", Name = "Plugin 1", Version = "1.0.0", Enabled = true, PermissionMode = mode },
            new List<PluginPermission>
            {
                new() { PluginId = "plugin1", Permission = "mods.read", Granted = true },
                new() { PluginId = "plugin1", Permission = "events.receive", Granted = false }
            });

    [Fact]
    public async Task TogglePermissionModeAsync_SandboxToFullAccess_ConfirmsAndUpdatesPlugin()
    {
        var item = CreateModeItem("Sandbox");
        _mockPluginService.Setup(s => s.SetPermissionModeAsync("plugin1", "FullAccess", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PluginOperationResult.SuccessResult());
        _mockPluginService.Setup(s => s.GetPluginPermissionsAsync("plugin1", default))
            .ReturnsAsync(new List<PluginPermission>());

        await _viewModel.TogglePermissionModeCommand.ExecuteAsync(item);

        Assert.Equal("FullAccess", item.PermissionMode);
        Assert.Equal("全", item.PermissionModeIcon);
        _mockPluginService.Verify(s => s.SetPermissionModeAsync("plugin1", "FullAccess", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains("完全访问", _viewModel.StatusMessage);
    }

    [Fact]
    public async Task TogglePermissionModeAsync_FullAccessToSandbox_DoesNotRequireConfirmation()
    {
        var confirmation = new RejectingConfirmationService();
        var viewModel = new PluginManagementViewModel(_mockPluginService.Object, confirmation);
        var item = CreateModeItem("FullAccess");
        _mockPluginService.Setup(s => s.SetPermissionModeAsync("plugin1", "Sandbox", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PluginOperationResult.SuccessResult());
        _mockPluginService.Setup(s => s.GetPluginPermissionsAsync("plugin1", default))
            .ReturnsAsync(new List<PluginPermission>());

        await viewModel.TogglePermissionModeCommand.ExecuteAsync(item);

        Assert.Equal("Sandbox", item.PermissionMode);
        Assert.Equal("沙", item.PermissionModeIcon);
        Assert.Equal(0, confirmation.Calls);
        _mockPluginService.Verify(s => s.SetPermissionModeAsync("plugin1", "Sandbox", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TogglePermissionModeAsync_RejectConfirmation_LeavesModeUnchanged()
    {
        var confirmation = new RejectingConfirmationService();
        var viewModel = new PluginManagementViewModel(_mockPluginService.Object, confirmation);
        var item = CreateModeItem("Sandbox");

        await viewModel.TogglePermissionModeCommand.ExecuteAsync(item);

        Assert.Equal("Sandbox", item.PermissionMode);
        Assert.Equal(1, confirmation.Calls);
        _mockPluginService.Verify(s => s.SetPermissionModeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ApplyPermissionsAsync_SwitchToFullAccess_DoesNotRewritePerPermissionGrants()
    {
        var item = CreateModeItem("Sandbox");
        _mockPluginService.Setup(s => s.SetPermissionModeAsync("plugin1", "FullAccess", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PluginOperationResult.SuccessResult());
        _mockPluginService.Setup(s => s.GetPluginPermissionsAsync("plugin1", default))
            .ReturnsAsync(new List<PluginPermission>());
        var items = new[]
        {
            new PermissionItemViewModel { Permission = "mods.read", IsGranted = false },
            new PermissionItemViewModel { Permission = "events.receive", IsGranted = true }
        };

        await _viewModel.ApplyPermissionsAsync(item, items, "FullAccess");

        Assert.Equal("FullAccess", item.PermissionMode);
        _mockPluginService.Verify(s => s.SetPermissionModeAsync("plugin1", "FullAccess", It.IsAny<CancellationToken>()), Times.Once);
        _mockPluginService.Verify(s => s.GrantPermissionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockPluginService.Verify(s => s.RevokePermissionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ApplyPermissionsAsync_Sandbox_AppliesPerPermissionChanges()
    {
        var item = CreateModeItem("Sandbox");
        _mockPluginService.Setup(s => s.GrantPermissionAsync("plugin1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PluginOperationResult.SuccessResult());
        _mockPluginService.Setup(s => s.RevokePermissionAsync("plugin1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PluginOperationResult.SuccessResult());
        _mockPluginService.Setup(s => s.GetPluginPermissionsAsync("plugin1", default))
            .ReturnsAsync(new List<PluginPermission>());
        var items = new[]
        {
            new PermissionItemViewModel { Permission = "mods.read", IsGranted = false },
            new PermissionItemViewModel { Permission = "events.receive", IsGranted = true }
        };

        await _viewModel.ApplyPermissionsAsync(item, items, "Sandbox");

        _mockPluginService.Verify(s => s.RevokePermissionAsync("plugin1", "mods.read", It.IsAny<CancellationToken>()), Times.Once);
        _mockPluginService.Verify(s => s.GrantPermissionAsync("plugin1", "events.receive", It.IsAny<CancellationToken>()), Times.Once);
        _mockPluginService.Verify(s => s.SetPermissionModeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed class RejectingConfirmationService : HD2Mimnt.UI.Services.IConfirmationService
    {
        public int Calls { get; private set; }

        public Task<bool> ConfirmAsync(string title, string message)
        {
            Calls++;
            return Task.FromResult(false);
        }

        public Task<ConfirmationChoice> AskAsync(string title, string message, string primaryText,
            string secondaryText, string closeText = "Common.Cancel")
            => Task.FromResult(ConfirmationChoice.Secondary);
    }
}
