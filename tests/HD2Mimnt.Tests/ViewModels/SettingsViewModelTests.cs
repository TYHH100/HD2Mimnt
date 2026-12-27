using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Infrastructure.Services;
using HD2Mimnt.UI.Services;
using HD2Mimnt.UI.ViewModels;
using Moq;
using Microsoft.Data.Sqlite;

namespace HD2Mimnt.Tests.ViewModels;

public sealed class SettingsViewModelTests : IDisposable
{
    private readonly string _rootDirectory;
    private readonly SettingsService _settingsService;
    private readonly GameDetectionService _gameDetectionService;
    private readonly Mock<IImageCacheService> _imageCache = new();

    public SettingsViewModelTests()
    {
        _rootDirectory = Path.Combine(Path.GetTempPath(), $"hd2mimnt-settings-vm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_rootDirectory);
        _settingsService = new SettingsService(_rootDirectory);
        _gameDetectionService = new GameDetectionService(_settingsService,
            new HellForgeSessionService(new HellForgeService(_settingsService)));
        _imageCache.Setup(service => service.GetStats()).Returns(new ImageCacheStats());
    }

    [Fact]
    public async Task GameCategory_FailedSecondSetting_ShouldKeepOldDatabaseAndRuntimeState()
    {
        var game = Path.Combine(_rootDirectory, "Helldivers 2");
        foreach (var name in new[] { "data", "tools", "bin" }) Directory.CreateDirectory(Path.Combine(game, name));
        await File.WriteAllTextAsync(Path.Combine(game, "bin", "helldivers2.exe"), string.Empty);
        await _settingsService.SetSettingsAsync(new Dictionary<string, object>
        { [SettingKeys.GamePath] = "previous-game", [SettingKeys.GameAutoDetect] = true });
        await _gameDetectionService.ApplyConfiguredPathAsync("previous-game");
        using var vm = CreateViewModel(game);
        vm.AutoDetectGame = false;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = Path.Combine(_rootDirectory, "hd2mimnt.db"), Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER fail_game BEFORE UPDATE ON Settings WHEN NEW.Key = 'Game.AutoDetect' BEGIN SELECT RAISE(ABORT, 'test failure'); END";
        command.ExecuteNonQuery();
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Contains("保存设置失败", vm.StatusMessage);
        Assert.Equal("previous-game", _settingsService.GetSetting(SettingKeys.GamePath, ""));
        Assert.Equal("previous-game", _gameDetectionService.CurrentGameInfo!.Path);
        Assert.True(_settingsService.GetSetting(SettingKeys.GameAutoDetect, false));
    }

    [Fact]
    public async Task AppearanceCategory_ShouldSaveWithoutOtherValidationAndResetOnlyAppearance()
    {
        await _settingsService.SetSettingsAsync(new Dictionary<string, object>
        {
            [SettingKeys.GamePath] = "saved-game",
            [SettingKeys.ProfilesLockLoaders] = false,
            [SettingKeys.DownloadParallelSegments] = 8,
            [SettingKeys.HiddenEntries] = new[] { "settings.cache" }
        });
        using var vm = CreateViewModel("invalid-game-path");
        await vm.LoadAsync();
        vm.SelectedCategory = "外观";
        vm.GamePath = "invalid-game-path";
        vm.DownloadParallelSegments = 0;
        vm.Theme = "Light";
        vm.CardOpacity = 70;
        vm.FontSource = AppFontService.SourceFile;
        vm.FontFamilyName = "Segoe UI";
        vm.FontFilePath = @"C:\Fonts\demo.ttf";
        vm.GlassIntensity = 30;
        vm.GlassBlur = 32;
        // 可调模糊玻璃默认关闭：走系统玻璃，模糊半径由系统固定，滑块置灰。
        Assert.False(vm.GlassLiveBackdrop);
        Assert.False(vm.IsGlassBlurEnabled);
        // 开启后才改用自绘玻璃，模糊滑块才有作用对象。
        vm.GlassLiveBackdrop = true;
        Assert.True(vm.IsGlassBlurEnabled);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal("设置已保存", vm.StatusMessage);
        Assert.Equal("Light", _settingsService.GetSetting(SettingKeys.Theme, "Dark"));
        Assert.Equal(70d, _settingsService.GetSetting(SettingKeys.CardOpacity, 100d));
        Assert.Equal(30d, _settingsService.GetSetting(SettingKeys.GlassIntensity, 0d));
        Assert.Equal(32d, _settingsService.GetSetting(SettingKeys.GlassBlur, 0d));
        Assert.True(_settingsService.GetSetting(SettingKeys.GlassLiveBackdrop, false));
        Assert.Equal(AppFontService.SourceFile, _settingsService.GetSetting(SettingKeys.FontSource, ""));
        Assert.Equal("Segoe UI", _settingsService.GetSetting(SettingKeys.FontFamilyName, ""));
        Assert.Equal(@"C:\Fonts\demo.ttf", _settingsService.GetSetting(SettingKeys.FontFilePath, ""));
        Assert.Equal("saved-game", _settingsService.GetSetting(SettingKeys.GamePath, ""));
        await vm.ResetCommand.ExecuteAsync(null);
        Assert.Equal("Dark", vm.Theme);
        Assert.Equal(100d, vm.CardOpacity);
        Assert.Equal(GlassMaterialService.DefaultIntensity, vm.GlassIntensity);
        Assert.Equal(GlassMaterialService.DefaultIntensity, _settingsService.GetSetting(SettingKeys.GlassIntensity, 0d));
        Assert.Equal(LiveBackdropService.DefaultBlur, vm.GlassBlur);
        Assert.Equal(LiveBackdropService.DefaultBlur, _settingsService.GetSetting(SettingKeys.GlassBlur, 0d));
        Assert.False(vm.GlassLiveBackdrop);
        Assert.False(_settingsService.GetSetting(SettingKeys.GlassLiveBackdrop, true));
        Assert.Equal(AppFontService.SourceDefault, vm.FontSource);
        Assert.Empty(vm.FontFilePath);
        Assert.Equal(AppFontService.SourceDefault, _settingsService.GetSetting(SettingKeys.FontSource, ""));
        Assert.Equal("saved-game", _settingsService.GetSetting(SettingKeys.GamePath, ""));
        Assert.False(_settingsService.GetSetting(SettingKeys.ProfilesLockLoaders, true));
        Assert.Equal(8, _settingsService.GetSetting(SettingKeys.DownloadParallelSegments, 4));
        Assert.Equal(new[] { "settings.cache" }, _settingsService.GetSetting(SettingKeys.HiddenEntries, Array.Empty<string>()));
    }

    [Theory]
    [InlineData("配置文件", "Deployment.DefaultMethod", "Profiles.LockLoaders")]
    [InlineData("模组库", "Search.Fuzzy", "Library.ImportAutoClose")]
    public async Task MergedCategory_FailedSave_ShouldRollBackAllSections(string category, string failureKey, string firstKey)
    {
        await _settingsService.SetSettingAsync(firstKey, false);
        using var vm = CreateViewModel("invalid-game-path");
        await vm.LoadAsync(); vm.SelectedCategory = category;
        vm.LockLoaders = true; vm.ImportAutoClose = true; vm.SearchFuzzy = true;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = Path.Combine(_rootDirectory, "hd2mimnt.db"), Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"CREATE TRIGGER fail_save BEFORE INSERT ON Settings WHEN NEW.Key = '{failureKey}' BEGIN SELECT RAISE(ABORT, 'test save failure'); END";
        command.ExecuteNonQuery();
        var events = 0;
        _settingsService.SettingChanged += (_, _) => events++;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Contains("保存设置失败", vm.StatusMessage);
        Assert.False(_settingsService.GetSetting(firstKey, true));
        Assert.False(new SettingsService(_rootDirectory).GetSetting(firstKey, true));
        Assert.Equal(0, events);
    }

    [Fact]
    public async Task LibraryCategory_LuaAutoExtract_ShouldDefaultOffAndSaveReload()
    {
        // 默认关闭：未写入任何设置时加载结果必须为 false。
        using var vm = CreateViewModel("invalid-game-path");
        await vm.LoadAsync();
        Assert.False(vm.LuaAutoExtract);
        vm.SelectedCategory = "模组库";
        vm.LuaAutoExtract = true;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(_settingsService.GetSetting(SettingKeys.LuaAutoExtract, false));
        using var reloaded = CreateViewModel("invalid-game-path");
        await reloaded.LoadAsync();
        Assert.True(reloaded.LuaAutoExtract);
    }

    [Theory]
    [InlineData("配置文件", "Deployment.DefaultMethod", "Profiles.LockLoaders")]
    [InlineData("模组库", "Search.Fuzzy", "Library.ImportAutoClose")]
    public async Task MergedCategory_FailedReset_ShouldPreserveAllSectionsAndReportFailure(string category, string failureKey, string firstKey)
    {
        await _settingsService.SetSettingsAsync(new Dictionary<string, object>
        { [firstKey] = true, [failureKey] = true });
        using var vm = CreateViewModel("invalid-game-path");
        await vm.LoadAsync(); vm.SelectedCategory = category;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = Path.Combine(_rootDirectory, "hd2mimnt.db"), Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"CREATE TRIGGER fail_reset BEFORE DELETE ON Settings WHEN OLD.Key = '{failureKey}' BEGIN SELECT RAISE(ABORT, 'test reset failure'); END";
        command.ExecuteNonQuery();
        var events = 0;
        _settingsService.SettingChanged += (_, _) => events++;
        Assert.Null(await Record.ExceptionAsync(() => vm.ResetCommand.ExecuteAsync(null)));
        Assert.Contains("失败", vm.StatusMessage);
        Assert.True(_settingsService.GetSetting(firstKey, false));
        Assert.True(new SettingsService(_rootDirectory).GetSetting(firstKey, false));
        Assert.Equal(0, events);
    }

    [Fact]
    public async Task BackgroundSelection_FailedWrite_ShouldKeepOldPathAndReportFailure()
    {
        await _settingsService.SetSettingAsync(SettingKeys.BackgroundImagePath, "previous.png");
        using var vm = CreateViewModel("invalid-game-path");
        await vm.LoadAsync();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = Path.Combine(_rootDirectory, "hd2mimnt.db"), Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER fail_background BEFORE UPDATE ON Settings BEGIN SELECT RAISE(ABORT, 'test failure'); END";
        command.ExecuteNonQuery();
        var changed = 0;
        vm.AppearanceChanged += (_, _) => changed++;
        Assert.Null(await Record.ExceptionAsync(() => vm.SetBackgroundImagePathAsync("new.png")));
        Assert.Equal("previous.png", vm.BackgroundImagePath);
        Assert.Contains("失败", vm.StatusMessage);
        Assert.Null(await Record.ExceptionAsync(() => vm.ClearBackgroundImageCommand.ExecuteAsync(null)));
        Assert.Equal("previous.png", vm.BackgroundImagePath);
        Assert.Equal(0, changed);
    }

    [Fact]
    public async Task BackgroundFolder_FailedWrite_ShouldKeepOldFolderAndReportFailure()
    {
        await _settingsService.SetSettingAsync(SettingKeys.BackgroundImageFolder, "previous-folder");
        using var vm = CreateViewModel("invalid-game-path");
        await vm.LoadAsync();
        Assert.Equal("previous-folder", vm.BackgroundImageFolder);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = Path.Combine(_rootDirectory, "hd2mimnt.db"), Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER fail_background_folder BEFORE UPDATE ON Settings BEGIN SELECT RAISE(ABORT, 'test failure'); END";
        command.ExecuteNonQuery();
        var changed = 0;
        vm.AppearanceChanged += (_, _) => changed++;
        Assert.Null(await Record.ExceptionAsync(() => vm.SetBackgroundImageFolderAsync("new-folder")));
        Assert.Equal("previous-folder", vm.BackgroundImageFolder);
        Assert.Contains("失败", vm.StatusMessage);
        Assert.Null(await Record.ExceptionAsync(() => vm.ClearBackgroundImageFolderCommand.ExecuteAsync(null)));
        Assert.Equal("previous-folder", vm.BackgroundImageFolder);
        Assert.Equal(0, changed);
    }

    [Fact]
    public async Task BackgroundRandomToggle_ShouldPersistOnSaveAndResetWithAppearance()
    {
        using var vm = CreateViewModel("invalid-game-path");
        await vm.LoadAsync();
        vm.SelectedCategory = "外观";
        vm.BackgroundImageFolder = "folder-a";
        vm.BackgroundRandomOnStartup = true;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal("folder-a", _settingsService.GetSetting(SettingKeys.BackgroundImageFolder, ""));
        Assert.True(_settingsService.GetSetting(SettingKeys.BackgroundRandomOnStartup, false));
        await vm.ResetCommand.ExecuteAsync(null);
        Assert.Equal(string.Empty, vm.BackgroundImageFolder);
        Assert.False(vm.BackgroundRandomOnStartup);
        Assert.Equal(string.Empty, _settingsService.GetSetting(SettingKeys.BackgroundImageFolder, ""));
        Assert.False(_settingsService.GetSetting(SettingKeys.BackgroundRandomOnStartup, true));
    }

    [Fact]
    public async Task MergedCategories_ShouldKeepSectionVisibilityAndLegacyEntryIds()
    {
        using var vm = CreateViewModel("invalid-game-path");
        Assert.Equal(14, vm.SettingsCategories.Count());
        Assert.Contains("关于", vm.SettingsCategories);
        Assert.Contains("实验功能", vm.SettingsCategories);
        Assert.Contains("模组创建", vm.SettingsCategories);
        foreach (var (previous, current) in new[] { ("部署", "配置文件"), ("搜索", "模组库"), ("缓存", "存储位置") })
        {
            Assert.DoesNotContain(previous, vm.SettingsCategories);
            vm.SelectedCategory = previous;
            Assert.Equal(current, vm.SelectedCategory);
        }
        vm.SelectedCategory = "模组库";
        Assert.True(vm.IsLibraryCategoryVisible);
        Assert.True(vm.IsSearchCategoryVisible);
        await _settingsService.SetSettingAsync(SettingKeys.HiddenEntries, new[] { "settings.library" });
        await vm.LoadAsync();
        Assert.Equal("模组库", vm.SelectedCategory);
        Assert.False(vm.IsLibraryCategoryVisible);
        Assert.True(vm.IsSearchCategoryVisible);
        await _settingsService.SetSettingAsync(SettingKeys.HiddenEntries, new[] { "settings.library", "settings.search" });
        await vm.LoadAsync();
        Assert.DoesNotContain("模组库", vm.SettingsCategories);
        Assert.Equal("入口自定义", vm.SelectedCategory);
    }

    [Fact]
    public async Task ExperimentalCategory_ShouldDefaultOffAndPersistToggle()
    {
        using var vm = CreateViewModel("invalid-game-path");
        await vm.LoadAsync();
        vm.SelectedCategory = "实验功能";
        Assert.True(vm.IsExperimentalCategoryVisible);
        // 实验功能默认关闭，界面入口不应在首次启动时出现。
        Assert.False(vm.TextureDownscaleEnabled);
        Assert.False(_settingsService.GetSetting(SettingKeys.TextureDownscaleEnabled, false));
        Assert.False(vm.ResourceRelationshipsEnabled);
        Assert.False(_settingsService.GetSetting(SettingKeys.ResourceRelationshipsEnabled, false));

        vm.TextureDownscaleEnabled = true;
        vm.ResourceRelationshipsEnabled = true;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(_settingsService.GetSetting(SettingKeys.TextureDownscaleEnabled, false));
        Assert.True(_settingsService.GetSetting(SettingKeys.ResourceRelationshipsEnabled, false));

        await vm.ResetCommand.ExecuteAsync(null);
        Assert.False(vm.TextureDownscaleEnabled);
        Assert.False(vm.ResourceRelationshipsEnabled);
        // 重置后回到默认值：开关关闭，入口不再出现。
        Assert.False(_settingsService.GetSetting(SettingKeys.TextureDownscaleEnabled, false));
        Assert.False(_settingsService.GetSetting(SettingKeys.ResourceRelationshipsEnabled, false));
        // 重置只清实验分类，不牵动其它设置。
        Assert.True(vm.IsExperimentalCategoryVisible);
    }

    [Fact]
    public async Task CreatorCategory_ShouldDefaultOnSaveTogglesAndResetOnlyCreator()
    {
        using var vm = CreateViewModel("invalid-game-path");
        await vm.LoadAsync();
        vm.SelectedCategory = "模组创建";
        Assert.True(vm.IsCreatorCategoryVisible);
        // 两个联动默认开启：不打开设置也应该有跳转与双击回顶。
        Assert.True(vm.CreatorJumpToSubOption);
        Assert.True(vm.CreatorDoubleClickScrollTop);
        Assert.True(vm.CreatorEnableOptionTree);
        Assert.True(vm.CreatorAutoExpandOptionTree);

        vm.CreatorJumpToSubOption = false;
        vm.CreatorDoubleClickScrollTop = false;
        vm.CreatorEnableOptionTree = false;
        vm.CreatorAutoExpandOptionTree = false;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.False(_settingsService.GetSetting(SettingKeys.CreatorJumpToSubOption, true));
        Assert.False(_settingsService.GetSetting(SettingKeys.CreatorDoubleClickScrollTop, true));
        Assert.False(_settingsService.GetSetting(SettingKeys.CreatorEnableOptionTree, true));
        Assert.False(_settingsService.GetSetting(SettingKeys.CreatorAutoExpandOptionTree, true));

        await _settingsService.SetSettingAsync(SettingKeys.ShowModThumbnails, false);
        await vm.ResetCommand.ExecuteAsync(null);
        Assert.True(vm.CreatorJumpToSubOption);
        Assert.True(vm.CreatorDoubleClickScrollTop);
        Assert.True(vm.CreatorEnableOptionTree);
        Assert.True(vm.CreatorAutoExpandOptionTree);
        Assert.True(_settingsService.GetSetting(SettingKeys.CreatorJumpToSubOption, true));
        // 重置只清 Creator 前缀，不牵动模组库。
        Assert.False(_settingsService.GetSetting(SettingKeys.ShowModThumbnails, true));
    }

    [Theory]
    [InlineData("配置文件")]
    [InlineData("模组库")]
    public async Task MergedCategory_ShouldSaveBothSectionsAndResetOnlyItsSettings(string category)
    {
        await _settingsService.SetSettingAsync(SettingKeys.Theme, "Light");
        await _settingsService.SetSettingAsync(SettingKeys.DownloadParallelSegments, 8);
        using var vm = CreateViewModel("invalid-game-path");
        await vm.LoadAsync();
        vm.SelectedCategory = category;
        vm.AutoAddImportedMods = true;
        vm.DefaultDeploymentMethod = HD2Mimnt.Core.Enums.DeploymentMethod.HardLink;
        vm.DeployBottomToTop = true;
        vm.CheckBeforeDeploy = false;
        vm.ImportAutoClose = true;
        vm.SearchFuzzy = true;
        vm.SearchPinyin = true;
        await vm.SaveCommand.ExecuteAsync(null);
        var saved = new SettingsService(_rootDirectory);
        if (category == "配置文件")
        {
            Assert.True(saved.GetSetting(SettingKeys.ProfilesAutoAddImportedMods, false));
            Assert.Equal("HardLink", saved.GetSetting(SettingKeys.DefaultDeploymentMethod, ""));
            Assert.Equal("BottomToTop", saved.GetSetting(SettingKeys.DefaultDeploymentOrder, ""));
            Assert.False(saved.GetSetting(SettingKeys.DeploymentCheckBeforeDeploy, true));
            Assert.False(saved.GetSetting(SettingKeys.ImportAutoClose, false));
        }
        else
        {
            Assert.True(saved.GetSetting(SettingKeys.ImportAutoClose, false));
            Assert.True(saved.GetSetting(SettingKeys.SearchFuzzy, false));
            Assert.True(saved.GetSetting(SettingKeys.SearchPinyin, false));
            Assert.False(saved.GetSetting(SettingKeys.ProfilesAutoAddImportedMods, false));
        }
        await vm.ResetCommand.ExecuteAsync(null);
        Assert.False(vm.AutoAddImportedMods);
        Assert.Equal(HD2Mimnt.Core.Enums.DeploymentMethod.Copy, vm.DefaultDeploymentMethod);
        Assert.False(vm.ImportAutoClose);
        Assert.False(vm.SearchFuzzy);
        Assert.False(vm.SearchPinyin);
        Assert.Equal("Light", _settingsService.GetSetting(SettingKeys.Theme, "Dark"));
        Assert.Equal(8, _settingsService.GetSetting(SettingKeys.DownloadParallelSegments, 4));
    }

    [Fact]
    public async Task CompatibilityCategory_SavesWithoutGamePathPersistsAndResetsOnlyItsOwnSettings()
    {
        await _settingsService.SetSettingAsync(SettingKeys.Theme, "Light");
        using var vm = CreateViewModel("Z:/missing/game");
        await vm.LoadAsync(); vm.SelectedCategory = "兼容性";
        Assert.Contains("兼容性", vm.SettingsCategories); Assert.True(vm.IsCompatibilityCategoryVisible);
        Assert.False(vm.CompatibilityCheckOnStartup); Assert.False(vm.CompatibilityEnableBatchRepair);
        Assert.False(vm.CompatibilityAutoCheckImport);
        vm.CompatibilityCheckOnStartup = true; vm.CompatibilityEnableBatchRepair = true; vm.CompatibilityAutoCheckImport = true;
        await vm.SaveCommand.ExecuteAsync(null);
        var reopened = new SettingsService(_rootDirectory);
        Assert.True(reopened.GetSetting(SettingKeys.CompatibilityCheckOnStartup, false));
        Assert.True(reopened.GetSetting(SettingKeys.CompatibilityEnableBatchRepair, false));
        Assert.True(reopened.GetSetting(SettingKeys.CompatibilityAutoCheckImport, false));
        using var reloaded = new SettingsViewModel(reopened, _gameDetectionService, new NotificationService(), _imageCache.Object);
        await reloaded.LoadAsync(); Assert.True(reloaded.CompatibilityCheckOnStartup); Assert.True(reloaded.CompatibilityEnableBatchRepair);
        Assert.True(reloaded.CompatibilityAutoCheckImport);
        await vm.ResetCommand.ExecuteAsync(null);
        Assert.False(vm.CompatibilityCheckOnStartup); Assert.False(vm.CompatibilityEnableBatchRepair);
        Assert.False(vm.CompatibilityAutoCheckImport);
        Assert.Equal("Light", _settingsService.GetSetting(SettingKeys.Theme, "Dark"));
    }

    [Fact]
    public async Task EntryVisibility_ShouldSaveIndependentlyPersistAndResetOnlyEntries()
    {
        using var vm = CreateViewModel("invalid-game-path");
        vm.SelectedCategory = "入口自定义";
        await _settingsService.SetSettingAsync(SettingKeys.Theme, "Light");
        foreach (var entry in vm.NavigationEntries.Concat(vm.SettingsEntries)) entry.IsVisible = false;
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.False(vm.ShowBrowseEntry);
        Assert.Equal(new[] { "入口自定义" }, vm.SettingsCategories);
        Assert.True(vm.IsEntriesCategoryVisible);
        var saved = new SettingsService(_rootDirectory);
        Assert.Equal(vm.NavigationEntries.Count + vm.SettingsEntries.Count, saved.GetSetting(SettingKeys.HiddenEntries, Array.Empty<string>()).Length);
        using var reopened = new SettingsViewModel(saved, _gameDetectionService, new NotificationService(), _imageCache.Object);
        Assert.False(reopened.ShowProfilesEntry);
        Assert.False(reopened.ShowToolsEntry);
        Assert.Equal("入口自定义", reopened.SelectedCategory);

        await vm.ResetCommand.ExecuteAsync(null);
        Assert.All(vm.NavigationEntries.Concat(vm.SettingsEntries), entry => Assert.True(entry.IsVisible));
        Assert.True(vm.ShowBrowseEntry);
        Assert.Contains("存储位置", vm.SettingsCategories);
        Assert.Equal("Light", _settingsService.GetSetting(SettingKeys.Theme, "Dark"));
    }

    [Fact]
    public async Task ToolEntryVisibility_ShouldPersistFilterAndFallBackToFirstVisibleCategory()
    {
        using var vm = CreateViewModel("invalid-game-path");
        vm.SelectedCategory = "入口自定义";
        Assert.Equal(MoreViewModel.AllCategories.Count, vm.ToolEntries.Count);

        vm.ToolEntries.Single(entry => entry.Id == "tools.logs").IsVisible = false;
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Contains("tools.logs", new SettingsService(_rootDirectory)
            .GetSetting(SettingKeys.HiddenEntries, Array.Empty<string>()));

        var more = new MoreViewModel { SelectedCategory = "日志" };
        more.ApplyHiddenEntries(vm.HiddenEntryIds);
        Assert.DoesNotContain("日志", more.Categories);
        Assert.Equal("直链下载", more.SelectedCategory);
        Assert.False(more.IsLogsVisible);

        more.ApplyHiddenEntries(Array.Empty<string>());
        Assert.Contains("日志", more.Categories);
        Assert.Equal(MoreViewModel.AllCategories.Count, more.Categories.Length);
    }

    [Fact]
    public void ToolCategories_AllHidden_ShouldExposeEmptyState()
    {
        var more = new MoreViewModel();
        more.ApplyHiddenEntries(MoreViewModel.AllCategories.Select(category => category.Id).ToArray());

        Assert.Empty(more.Categories);
        Assert.False(more.HasVisibleCategories);
        Assert.Equal(string.Empty, more.SelectedCategory);
    }

    [Fact]
    public async Task ProfilePreferences_ShouldDefaultOffSaveWithoutGamePathAndReset()
    {
        var vm = CreateViewModel("invalid-game-path");
        await vm.LoadAsync();
        Assert.False(vm.AutoCheckConflicts);
        Assert.True(vm.LockLoaders);
        Assert.False(vm.FreeLoaderOrder);
        Assert.False(vm.AutoAddImportedMods);
        Assert.False(vm.ChooseGroupWhenAdding);
        Assert.False(vm.PinExpandedGroups);
        Assert.False(vm.ModOptionsCardLayout);
        vm.AutoAddImportedMods = true;
        vm.ChooseGroupWhenAdding = true;
        vm.PinExpandedGroups = true;
        vm.ModOptionsCardLayout = true;
        vm.FreeLoaderOrder = true;
        vm.GamePath = "invalid-game-path";
        vm.SelectedCategory = "配置文件";
        vm.AutoCheckConflicts = true;
        vm.LockLoaders = false;
        bool? applied = null;
        vm.AutoCheckConflictsChanged += (_, enabled) => applied = enabled;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(applied);
        Assert.Equal("配置文件设置已保存", vm.StatusMessage);
        var reopened = new SettingsService(_rootDirectory);
        Assert.True(await reopened.GetSettingAsync(SettingKeys.ProfilesAutoCheckConflicts, false));
        Assert.True(await reopened.GetSettingAsync(SettingKeys.ProfilesAutoAddImportedMods, false));
        Assert.True(await reopened.GetSettingAsync(SettingKeys.ProfilesChooseGroupWhenAdding, false));
        Assert.True(await reopened.GetSettingAsync(SettingKeys.ProfilesPinExpandedGroups, false));
        Assert.True(await reopened.GetSettingAsync(SettingKeys.ProfilesModOptionsCardLayout, false));
        Assert.False(await reopened.GetSettingAsync(SettingKeys.ProfilesLockLoaders, true));
        Assert.False(await reopened.GetSettingAsync(SettingKeys.ProfilesFreeLoaderOrder, true));
        await vm.LoadAsync();
        Assert.True(vm.AutoCheckConflicts);
        Assert.False(vm.FreeLoaderOrder);
        await vm.ResetCommand.ExecuteAsync(null);
        Assert.False(vm.AutoCheckConflicts);
        Assert.False(applied);
        Assert.False(vm.AutoAddImportedMods);
        Assert.False(vm.ChooseGroupWhenAdding);
        Assert.False(vm.PinExpandedGroups);
        Assert.False(vm.ModOptionsCardLayout);
        Assert.False(vm.FreeLoaderOrder);
        Assert.True(vm.LockLoaders);
    }

    [Fact]
    public async Task FreeLoaderOrder_ShouldPersistWhileLockedAndResetWhenLockingOff()
    {
        using var vm = CreateViewModel("invalid-game-path");
        await vm.LoadAsync();
        vm.SelectedCategory = "配置文件";
        vm.LockLoaders = true;
        vm.FreeLoaderOrder = true;
        await vm.SaveCommand.ExecuteAsync(null);
        var reopened = new SettingsService(_rootDirectory);
        Assert.True(await reopened.GetSettingAsync(SettingKeys.ProfilesFreeLoaderOrder, false));

        vm.LockLoaders = false;
        Assert.False(vm.FreeLoaderOrder);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.False(await new SettingsService(_rootDirectory)
            .GetSettingAsync(SettingKeys.ProfilesFreeLoaderOrder, true));
    }

    [Fact]
    public async Task SaveCommand_WithValidGamePath_ShouldPersistAndUpdateRuntimeDetection()
    {
        var gameDirectory = Path.Combine(_rootDirectory, "Helldivers 2");
        foreach (var name in new[] { "data", "tools", "bin" })
            Directory.CreateDirectory(Path.Combine(gameDirectory, name));
        await File.WriteAllTextAsync(Path.Combine(gameDirectory, "bin", "helldivers2.exe"), string.Empty);
        var viewModel = CreateViewModel(gameDirectory);

        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.Equal(GameStatus.Found, _gameDetectionService.CurrentGameInfo?.Status);
        Assert.Equal(gameDirectory, _gameDetectionService.CurrentGameInfo?.Path);
        Assert.Equal(gameDirectory, await _settingsService.GetSettingAsync(SettingKeys.GamePath, string.Empty));
    }

    [Fact]
    public async Task SaveCommand_WithInvalidGamePath_ShouldKeepRuntimeStateInvalid()
    {
        var invalidDirectory = Path.Combine(_rootDirectory, "invalid");
        Directory.CreateDirectory(invalidDirectory);
        var viewModel = CreateViewModel(invalidDirectory);

        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.Equal(GameStatus.Invalid, _gameDetectionService.CurrentGameInfo?.Status);
        Assert.Contains("保存设置失败", viewModel.StatusMessage, StringComparison.Ordinal);
        Assert.Equal(string.Empty, await _settingsService.GetSettingAsync(SettingKeys.GamePath, string.Empty));
    }

    [Fact]
    public async Task GameCategory_HellForgeSource_ShouldSaveAndKeepOfficialPathForSwitchBack()
    {
        var official = CreateOfficialGameDirectory();
        var hellForge = CreateHellForgeInstallation();
        using var vm = CreateViewModel(official);

        vm.IsOfficialGameSource = false;
        vm.HellForgePath = hellForge;
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal("设置已保存", vm.StatusMessage);
        Assert.Equal(HD2Mimnt.Core.Enums.GameInstallationMode.HellForge, _settingsService.GetGameInstallationMode());
        Assert.Equal(hellForge, _settingsService.GetSetting(SettingKeys.HellForgePath, string.Empty));
        Assert.Equal(official, _settingsService.GetSetting(SettingKeys.GamePath, string.Empty));
        Assert.Equal(Path.Combine(hellForge, "game"), _gameDetectionService.CurrentGameInfo?.Path);

        vm.IsOfficialGameSource = true;
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(HD2Mimnt.Core.Enums.GameInstallationMode.Official, _settingsService.GetGameInstallationMode());
        Assert.Equal(official, _gameDetectionService.CurrentGameInfo?.Path);
    }

    [Fact]
    public async Task LoadAsync_WithHellForgeMode_ShouldLoadBothPathsAndSource()
    {
        var official = CreateOfficialGameDirectory();
        var hellForge = CreateHellForgeInstallation();
        await _settingsService.SetSettingsAsync(new Dictionary<string, object>
        {
            [SettingKeys.GameMode] = HD2Mimnt.Core.Enums.GameInstallationMode.HellForge.ToString(),
            [SettingKeys.GamePath] = official,
            [SettingKeys.HellForgePath] = hellForge
        });
        using var vm = CreateViewModel(string.Empty);

        await vm.LoadAsync();

        Assert.False(vm.IsOfficialGameSource);
        Assert.True(vm.IsHellForgeGameSource);
        Assert.Equal(official, vm.GamePath);
        Assert.Equal(hellForge, vm.HellForgePath);
    }

    [Fact]
    public async Task GameCategory_InvalidHellForgePath_ShouldKeepSavedOfficialMode()
    {
        var official = CreateOfficialGameDirectory();
        await _settingsService.SetSettingsAsync(new Dictionary<string, object>
        {
            [SettingKeys.GameMode] = HD2Mimnt.Core.Enums.GameInstallationMode.Official.ToString(),
            [SettingKeys.GamePath] = official,
            [SettingKeys.GameAutoDetect] = false
        });
        using var vm = CreateViewModel(official);
        await vm.LoadAsync();

        vm.IsOfficialGameSource = false;
        vm.HellForgePath = Path.Combine(_rootDirectory, "missing");
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Contains("保存设置失败", vm.StatusMessage);
        Assert.Equal(HD2Mimnt.Core.Enums.GameInstallationMode.Official, _settingsService.GetGameInstallationMode());
        Assert.Equal(official, _settingsService.GetSetting(SettingKeys.GamePath, string.Empty));
        Assert.Equal(string.Empty, _settingsService.GetSetting(SettingKeys.HellForgePath, string.Empty));
    }

    [Fact]
    public async Task DownloadCategory_Should_Save_Independently_And_Reload()
    {
        var viewModel = CreateViewModel("invalid-game-path");
        viewModel.SelectedCategory = "下载";
        viewModel.DownloadParallelSegments = 8;
        viewModel.DownloadSegmentSizeKiB = 768;
        viewModel.DownloadMaxRetries = 5;
        viewModel.DownloadRetryDelayMs = 1200;
        viewModel.DownloadEnableResume = false;
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.Equal("下载设置已保存，下次下载生效", viewModel.StatusMessage);
        Assert.Equal(string.Empty, await _settingsService.GetSettingAsync(SettingKeys.GamePath, string.Empty));
        var reopened = new DownloadSettingsService(new SettingsService(_rootDirectory));
        var options = await reopened.GetOptionsAsync();
        Assert.Equal(8, options.MaxParallelSegments);
        Assert.Equal(768 * 1024, options.MinimumSegmentSize);
        Assert.Equal(5, options.MaxRetries);
        Assert.Equal(TimeSpan.FromMilliseconds(1200), options.RetryDelay);
        Assert.False(options.EnableResume);
        var reloaded = CreateViewModel("");
        await reloaded.LoadAsync();
        Assert.Equal(8, reloaded.DownloadParallelSegments);
        Assert.Equal(768, reloaded.DownloadSegmentSizeKiB);
        Assert.Equal(5, reloaded.DownloadMaxRetries);
        Assert.Equal(1200, reloaded.DownloadRetryDelayMs);
        Assert.False(reloaded.DownloadEnableResume);
    }

    [Fact]
    public async Task DownloadCategory_Reset_Should_Keep_Other_Settings()
    {
        await _settingsService.SetSettingAsync(SettingKeys.Theme, "Light");
        await new DownloadSettingsService(_settingsService).SaveAsync(new DownloadOptions
        {
            MaxParallelSegments = 9, MinimumSegmentSize = 8 * 1024 * 1024, EnableResume = false
        });
        var vm = CreateViewModel("");
        vm.SelectedCategory = "下载";
        await vm.ResetCommand.ExecuteAsync(null);
        Assert.Equal(4, vm.DownloadParallelSegments);
        Assert.Equal(256, vm.DownloadSegmentSizeKiB);
        Assert.Equal(2, vm.DownloadMaxRetries);
        Assert.Equal(500, vm.DownloadRetryDelayMs);
        Assert.True(vm.DownloadEnableResume);
        Assert.Equal("Light", await _settingsService.GetSettingAsync(SettingKeys.Theme, "Dark"));
    }

    [Fact]
    public async Task DownloadCategory_Above_64_Connections_Should_Save_With_Warning()
    {
        var notifications = new NotificationService();
        var viewModel = CreateViewModel("", notifications);
        viewModel.SelectedCategory = "下载";
        viewModel.DownloadParallelSegments = 128;
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.Contains("并发连接数超过 64", viewModel.StatusMessage);
        var notification = Assert.Single(notifications.GetRecentNotifications());
        Assert.Equal(NotificationLevel.Warning, notification.Level);
        var options = await new DownloadSettingsService(new SettingsService(_rootDirectory)).GetOptionsAsync();
        Assert.Equal(128, options.MaxParallelSegments);
    }

    [Theory]
    [InlineData(0, 4, 2, 500)]
    [InlineData(257, 4, 2, 500)]
    [InlineData(4, 0, 2, 500)]
    [InlineData(4, 262145, 2, 500)]
    [InlineData(4, 4, 11, 500)]
    [InlineData(4, 4, 2, -1)]
    public async Task DownloadCategory_Invalid_Values_Should_Not_Persist(int parallel, int size, int retries, int delay)
    {
        var vm = CreateViewModel("");
        vm.SelectedCategory = "下载";
        vm.DownloadParallelSegments = parallel;
        vm.DownloadSegmentSizeKiB = size;
        vm.DownloadMaxRetries = retries;
        vm.DownloadRetryDelayMs = delay;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Contains("保存设置失败", vm.StatusMessage);
        Assert.Empty(await _settingsService.GetAllSettingsAsync());
    }

    private string CreateOfficialGameDirectory()
    {
        var official = Path.Combine(_rootDirectory, "Helldivers 2");
        foreach (var name in new[] { "data", "tools", "bin" })
            Directory.CreateDirectory(Path.Combine(official, name));
        File.WriteAllText(Path.Combine(official, "bin", "helldivers2.exe"), string.Empty);
        return official;
    }

    private string CreateHellForgeInstallation()
    {
        var root = Path.Combine(_rootDirectory, "HellForge");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "hellforge-install.json"), "{}");
        var game = Path.Combine(root, "game");
        foreach (var name in new[] { "data", "tools", "bin" })
            Directory.CreateDirectory(Path.Combine(game, name));
        File.WriteAllText(Path.Combine(game, "bin", "helldivers2.exe"), string.Empty);
        return root;
    }

    [Fact]
    public void AboutCategory_ShouldExposeLicenseLinksAndOpenInBrowser()
    {
        var launcher = new RecordingBrowserLauncher();
        using var vm = new SettingsViewModel(
            _settingsService, _gameDetectionService, new NotificationService(), _imageCache.Object,
            browserLauncher: launcher);
        vm.SelectedCategory = "关于";
        Assert.True(vm.IsAboutCategoryVisible);
        Assert.False(vm.IsSaveBarVisible);
        Assert.Contains(vm.Licenses, item => item.Name.Contains("hd2-repatcher") && item.License == "MIT"
            && item.Url == "https://github.com/RaidingForPants/hd2-repatcher");
        Assert.Contains(vm.Licenses, item => item.Name == "HD2SDK-AQ-Edition"
            && item.Url == "https://github.com/Estecsky/HD2SDK-AQ-Edition");
        Assert.Contains(vm.Licenses, item => item.Name.Contains("hd2-mod-crates")
            && item.Url == "https://github.com/eigeen/hd2-mod-crates");
        Assert.Contains(vm.Licenses, item => item.Name.Contains("filediver")
            && item.License == "BSD-3-Clause" && item.Url == "https://github.com/xypwn/filediver");
        vm.OpenLinkCommand.Execute("https://example.com/license");
        Assert.Equal("https://example.com/license", Assert.Single(launcher.Urls));
    }

    private sealed class RecordingBrowserLauncher : IBrowserLauncher
    {
        public List<string> Urls { get; } = new();
        public void Open(string url) => Urls.Add(url);
    }

    private SettingsViewModel CreateViewModel(string gamePath, NotificationService? notificationService = null)
    {
        var viewModel = new SettingsViewModel(
            _settingsService,
            _gameDetectionService,
            notificationService ?? new NotificationService(),
            _imageCache.Object)
        {
            GamePath = gamePath
        };
        return viewModel;
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDirectory))
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
    }
}
