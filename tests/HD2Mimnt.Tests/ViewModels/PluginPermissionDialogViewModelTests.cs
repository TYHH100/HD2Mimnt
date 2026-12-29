using HD2Mimnt.PluginSDK;
using HD2Mimnt.UI.ViewModels;
using Xunit;

namespace HD2Mimnt.Tests.ViewModels;

public class PluginPermissionDialogViewModelTests
{
    [Fact]
    public void Initialize_SetsBasicProperties()
    {
        // Arrange
        var viewModel = new PluginPermissionDialogViewModel();

        // Act
        viewModel.Initialize(
            pluginName: "Test Plugin",
            version: "1.0.0",
            author: "Test Author",
            description: "Test Description",
            permissionMode: "Sandbox",
            requestedPermissions: new[] { "ReadModFiles" }
        );

        // Assert
        Assert.Equal("Test Plugin", viewModel.PluginName);
        Assert.Equal("1.0.0", viewModel.PluginVersion);
        Assert.Equal("Test Author", viewModel.PluginAuthor);
        Assert.Equal("Test Description", viewModel.PluginDescription);
        Assert.Equal("Sandbox", viewModel.PermissionMode);
    }

    [Fact]
    public void Initialize_SandboxMode_SetsCorrectIcon()
    {
        // Arrange
        var viewModel = new PluginPermissionDialogViewModel();

        // Act
        viewModel.Initialize("Test", "1.0", "Author", "Desc", "Sandbox", Array.Empty<string>());

        // Assert
        Assert.False(viewModel.IsFullAccess);
        Assert.Equal("Lock", viewModel.PermissionModeIcon);
    }

    [Fact]
    public void Initialize_FullAccessMode_DefaultsToSandboxUntilUserSwitches()
    {
        // Arrange
        var viewModel = new PluginPermissionDialogViewModel();

        // Act
        viewModel.Initialize("Test", "1.0", "Author", "Desc", "FullAccess", new[] { "mods.read", "ai.use", "network" });

        // Assert：清单声明的完全访问不预选，默认按沙盒；敏感权限（AI、外联）不默认勾选
        Assert.False(viewModel.IsFullAccess);
        Assert.Equal("Sandbox", viewModel.SelectedPermissionMode);
        Assert.Equal("Lock", viewModel.PermissionModeIcon);
        Assert.False(viewModel.RequestedPermissions.Single(p => p.Permission == "ai.use").IsGranted);
        Assert.False(viewModel.RequestedPermissions.Single(p => p.Permission == "network").IsGranted);
        Assert.True(viewModel.RequestedPermissions.Single(p => p.Permission == "mods.read").IsGranted);
    }

    [Fact]
    public void Initialize_ManifestFullAccess_StillAllowsExplicitSwitch()
    {
        var viewModel = new PluginPermissionDialogViewModel();
        viewModel.Initialize("Test", "1.0", "Author", "Desc", "FullAccess", Array.Empty<string>());

        viewModel.PermissionModeIndex = 1;

        Assert.True(viewModel.IsFullAccess);
        Assert.Equal("Warning", viewModel.PermissionModeIcon);
    }

    [Fact]
    public void Initialize_FullAccessMode_ShowsWarning()
    {
        // Arrange
        var viewModel = new PluginPermissionDialogViewModel();

        // Act
        viewModel.Initialize("Test", "1.0", "Author", "Desc", "FullAccess", Array.Empty<string>());

        // Assert
        Assert.True(viewModel.ShowWarning);
        Assert.Contains("完全访问模式", viewModel.WarningMessage);
    }

    [Fact]
    public void Initialize_HighRiskPermission_ShowsWarning()
    {
        // Arrange
        var viewModel = new PluginPermissionDialogViewModel();

        // Act
        viewModel.Initialize("Test", "1.0", "Author", "Desc", "Sandbox", new[] { "ExecuteProcesses" });

        // Assert
        Assert.True(viewModel.ShowWarning);
        Assert.Contains("潜在危险权限", viewModel.WarningMessage);
    }

    [Fact]
    public void Initialize_LowRiskPermissions_NoWarning()
    {
        // Arrange
        var viewModel = new PluginPermissionDialogViewModel();

        // Act
        viewModel.Initialize("Test", "1.0", "Author", "Desc", "Sandbox", new[] { "ReadModFiles", "AccessNetwork" });

        // Assert
        Assert.False(viewModel.ShowWarning);
    }

    [Fact]
    public void Initialize_PopulatesRequestedPermissions()
    {
        // Arrange
        var viewModel = new PluginPermissionDialogViewModel();

        // Act
        viewModel.Initialize("Test", "1.0", "Author", "Desc", "Sandbox",
            new[] { "ReadModFiles", "WriteModFiles", "AccessNetwork" });

        // Assert
        Assert.Equal(3, viewModel.RequestedPermissions.Count);
        Assert.Contains(viewModel.RequestedPermissions, p => p.Permission == "ReadModFiles");
        Assert.Contains(viewModel.RequestedPermissions, p => p.Permission == "WriteModFiles");
        Assert.Contains(viewModel.RequestedPermissions, p => p.Permission == "AccessNetwork");
    }

    [Fact]
    public void Initialize_SetsPermissionDisplayNames()
    {
        // Arrange
        var viewModel = new PluginPermissionDialogViewModel();

        // Act
        viewModel.Initialize("Test", "1.0", "Author", "Desc", "Sandbox", new[] { "ReadModFiles" });

        // Assert
        var permission = viewModel.RequestedPermissions.First();
        Assert.Equal("读取模组文件", permission.DisplayName);
        Assert.Equal("Logs", permission.Icon);
        Assert.False(permission.IsHighRisk);
    }

    [Fact]
    public void Initialize_MarksHighRiskPermissions()
    {
        // Arrange
        var viewModel = new PluginPermissionDialogViewModel();

        // Act
        viewModel.Initialize("Test", "1.0", "Author", "Desc", "Sandbox",
            new[] { "ExecuteProcesses", "WriteModFiles", "FileSystemAccess", "RegistryAccess" });

        // Assert
        Assert.All(viewModel.RequestedPermissions, p => Assert.True(p.IsHighRisk));
    }

    [Fact]
    public void Initialize_SetsPermissionDescriptions()
    {
        // Arrange
        var viewModel = new PluginPermissionDialogViewModel();

        // Act
        viewModel.Initialize("Test", "1.0", "Author", "Desc", "Sandbox", new[] { "AccessNetwork" });

        // Assert
        var permission = viewModel.RequestedPermissions.First();
        Assert.Equal("网络访问", permission.DisplayName);
        Assert.Equal("向外部服务发起网络请求", permission.Description);
        Assert.Equal("Globe", permission.Icon);
    }

    [Fact]
    public void AllowOnceCommand_SetsCorrectResult()
    {
        // Arrange
        var viewModel = new PluginPermissionDialogViewModel();

        // Act
        viewModel.AllowOnceCommand.Execute(null);

        // Assert
        Assert.Equal(PluginPermissionDialogResult.AllowOnce, viewModel.Result);
    }

    [Fact]
    public void AllowAlwaysCommand_SetsCorrectResult()
    {
        // Arrange
        var viewModel = new PluginPermissionDialogViewModel();

        // Act
        viewModel.AllowAlwaysCommand.Execute(null);

        // Assert
        Assert.Equal(PluginPermissionDialogResult.AllowAlways, viewModel.Result);
    }

    [Fact]
    public void DenyCommand_SetsCorrectResult()
    {
        // Arrange
        var viewModel = new PluginPermissionDialogViewModel();

        // Act
        viewModel.DenyCommand.Execute(null);

        // Assert
        Assert.Equal(PluginPermissionDialogResult.Deny, viewModel.Result);
    }

    [Fact]
    public void DefaultResult_IsDeny()
    {
        // Arrange & Act
        var viewModel = new PluginPermissionDialogViewModel();

        // Assert
        Assert.Equal(PluginPermissionDialogResult.Deny, viewModel.Result);
    }

    [Fact]
    public void Initialize_CustomPermission_UsesDefaultDisplayName()
    {
        // Arrange
        var viewModel = new PluginPermissionDialogViewModel();

        // Act
        viewModel.Initialize("Test", "1.0", "Author", "Desc", "Sandbox", new[] { "CustomPermission" });

        // Assert
        var permission = viewModel.RequestedPermissions.First();
        Assert.Equal("CustomPermission", permission.DisplayName);
        Assert.Equal("自定义权限", permission.Description);
        Assert.Equal("Lock", permission.Icon);
        Assert.False(permission.IsHighRisk);
    }

    [Theory]
    [InlineData("ReadModFiles", "Logs", false)]
    [InlineData("WriteModFiles", "Edit", true)]
    [InlineData("AccessNetwork", "Globe", false)]
    [InlineData("ExecuteProcesses", "Code", true)]
    [InlineData("ReadDatabase", "Database", false)]
    [InlineData("WriteConfiguration", "Wrench", false)]
    [InlineData("FileSystemAccess", "Folder", true)]
    [InlineData("RegistryAccess", "Settings", true)]
    public void Initialize_KnownPermissions_CorrectIconAndRisk(string permission, string expectedIcon, bool expectedHighRisk)
    {
        // Arrange
        var viewModel = new PluginPermissionDialogViewModel();

        // Act
        viewModel.Initialize("Test", "1.0", "Author", "Desc", "Sandbox", new[] { permission });

        // Assert
        var permissionItem = viewModel.RequestedPermissions.First();
        Assert.Equal(expectedIcon, permissionItem.Icon);
        Assert.Equal(expectedHighRisk, permissionItem.IsHighRisk);
    }

    [Fact]
    public void Initialize_ExpandsModsReadBundleIntoFineGrainedPermissions()
    {
        var viewModel = new PluginPermissionDialogViewModel();

        viewModel.Initialize("Test", "1.0", "Author", "Desc", "Sandbox", new[] { "mods.read" });

        Assert.Equal(4, viewModel.RequestedPermissions.Count);
        Assert.Equal(
            new[] { "mods.read", "mods.files.read", "mods.resources.read", "deployment.read" },
            viewModel.RequestedPermissions.Select(p => p.Permission).ToArray());
        // 非敏感权限在沙盒模式下默认勾选且可编辑
        Assert.All(viewModel.RequestedPermissions, p =>
        {
            Assert.True(p.IsGranted);
            Assert.True(p.CanEdit);
        });
        Assert.Equal("读取模组元数据", viewModel.RequestedPermissions[0].DisplayName);
    }

    [Theory]
    [InlineData("mods.files.read", "读取模组文件", "Folder", false)]
    [InlineData("mods.resources.read", "读取模组资源清单", "Database", false)]
    [InlineData("deployment.read", "读取部署与档案", "Deploy", false)]
    [InlineData("events.receive", "接收宿主事件", "Bell", false)]
    [InlineData("storage.read", "读取插件存储", "Folder", false)]
    [InlineData("storage.write", "写入插件存储", "Folder", true)]
    [InlineData("config.write", "写入配置", "Wrench", false)]
    [InlineData("ui.theme", "更换界面主题", "Sliders", false)]
    public void Initialize_FineGrainedPermissions_HaveMetadata(string permission, string expectedName, string expectedIcon, bool expectedHighRisk)
    {
        var viewModel = new PluginPermissionDialogViewModel();

        viewModel.Initialize("Test", "1.0", "Author", "Desc", "Sandbox", new[] { permission });

        var item = Assert.Single(viewModel.RequestedPermissions);
        Assert.Equal(expectedName, item.DisplayName);
        Assert.Equal(expectedIcon, item.Icon);
        Assert.Equal(expectedHighRisk, item.IsHighRisk);
        Assert.Equal(PluginPermissions.IsHighRisk(permission), item.IsHighRisk);
    }

    [Fact]
    public void PermissionModeIndex_SwitchingToFullAccess_UpdatesStateAndLocksItems()
    {
        var viewModel = new PluginPermissionDialogViewModel();
        viewModel.Initialize("Test", "1.0", "Author", "Desc", "Sandbox", new[] { "mods.read" });

        viewModel.PermissionModeIndex = 1;

        Assert.True(viewModel.IsFullAccess);
        Assert.Equal("FullAccess", viewModel.PermissionMode);
        Assert.Equal("FullAccess", viewModel.SelectedPermissionMode);
        Assert.Equal("Warning", viewModel.PermissionModeIcon);
        Assert.Equal("Full Access", viewModel.PermissionModeDisplay);
        Assert.True(viewModel.ShowWarning);
        Assert.All(viewModel.RequestedPermissions, p => Assert.False(p.CanEdit));
    }

    [Fact]
    public void PermissionModeIndex_SwitchingBackToSandbox_RestoresNonSensitiveDefaults()
    {
        var viewModel = new PluginPermissionDialogViewModel();
        viewModel.Initialize("Test", "1.0", "Author", "Desc", "FullAccess", new[] { "mods.read", "ai.use" });

        // 用户主动切到完全访问：逐项授权不可编辑
        viewModel.PermissionModeIndex = 1;
        Assert.True(viewModel.IsFullAccess);
        Assert.All(viewModel.RequestedPermissions, p => Assert.False(p.CanEdit));

        viewModel.PermissionModeIndex = 0;

        Assert.False(viewModel.IsFullAccess);
        Assert.Equal("Sandbox", viewModel.PermissionMode);
        Assert.Equal("Sandbox", viewModel.SelectedPermissionMode);
        Assert.Equal("Lock", viewModel.PermissionModeIcon);
        Assert.All(viewModel.RequestedPermissions, p => Assert.True(p.CanEdit));
        Assert.True(viewModel.RequestedPermissions.Single(p => p.Permission == "mods.files.read").IsGranted);
        // 敏感权限不自动恢复勾选
        Assert.False(viewModel.RequestedPermissions.Single(p => p.Permission == "ai.use").IsGranted);
    }

    [Fact]
    public void ManagementMode_TogglingToFullAccess_KeepsExistingGrants()
    {
        var plugin = new PluginItemViewModel(
            new HD2Mimnt.Core.Entities.Plugin { Id = "p", Name = "P", Version = "1.0.0", PermissionMode = "Sandbox" },
            new List<HD2Mimnt.Core.Entities.PluginPermission>
            {
                new() { PluginId = "p", Permission = "mods.read", Granted = true },
                new() { PluginId = "p", Permission = "events.receive", Granted = false }
            });
        var viewModel = new PluginPermissionDialogViewModel();
        viewModel.InitializeManagement(plugin);

        viewModel.PermissionModeIndex = 1;

        Assert.True(viewModel.IsFullAccess);
        Assert.Equal("FullAccess", viewModel.SelectedPermissionMode);
        Assert.All(viewModel.RequestedPermissions, p => Assert.False(p.CanEdit));
        // 管理模式下切换模式不改写原有逐项授权，切回沙盒仍按原授权生效
        Assert.True(viewModel.RequestedPermissions.Single(p => p.Permission == "mods.read").IsGranted);
        Assert.False(viewModel.RequestedPermissions.Single(p => p.Permission == "events.receive").IsGranted);
        // 对话框只返回选择结果，由调用方决定是否写回插件
        Assert.Equal("FullAccess", viewModel.SelectedPermissionMode);
        Assert.Equal("Sandbox", plugin.PermissionMode);
    }
}
