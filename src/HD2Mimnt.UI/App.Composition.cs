using HD2Mimnt.Application.Services;
using HD2Mimnt.Infrastructure.Storage;
using HD2Mimnt.UI.Services;
using HD2Mimnt.UI.Startup.Composition;
using Microsoft.Extensions.DependencyInjection;
using System.IO;
using HD2Mimnt.Core.Analysis;
using HD2Mimnt.Core.Storage;

namespace HD2Mimnt.UI;

public partial class App
{
    private void ConfigureServices(IServiceCollection services)
    {
        // 先完成上次启动留下的搬迁，再按已提交的目录创建服务。
        if (_startupStorage == null)
        {
            var storageStore = new StorageLocationStore();
            _startupStorage = new StorageSettingsService(storageStore, new StorageMigration(storageStore));
        }
        var storageSettings = _startupStorage;
        var storageLocations = storageSettings.Current;
        var appDataPath = storageLocations.AppDataPath;
        Directory.CreateDirectory(appDataPath);
        // 加载器识别配置：应用目录 Config/LoaderCatalog.json 默认 + <AppData>/loaders.json 覆盖，规则变化由 ruleVersion 驱动重扫。
        HD2Mimnt.Core.Analysis.LoaderRegistry.Initialize(appDataPath);

        Directory.CreateDirectory(storageLocations.ModsPath);
        Directory.CreateDirectory(storageLocations.ImageCachePath);
        Directory.CreateDirectory(storageLocations.DownloadsPath);
        Directory.CreateDirectory(storageLocations.TempPath);
        Directory.CreateDirectory(storageLocations.InstalledPluginsPath);
        services.AddSingleton(storageSettings);
        services.AddSingleton(new PluginWebView2Environment(Path.Combine(storageLocations.TempPath, "PluginWebView2")));

        // 各模块按启动顺序注册；同一模块内保持原有顺序，避免影响多实现的解析顺序。
        var composition = new AppComposition(storageSettings);
        services.AddInfrastructure(composition);
        services.AddPersistence(composition);
        services.AddPlatformsAndDownloads(composition);
        services.AddModManagement(composition);
        services.AddTasksDeploymentAndSettings(composition);
        services.AddRuntimeFeatures(composition);
        services.AddPreview(composition);
        services.AddViewModels(composition);
        services.AddFeatureIntegrations(composition);
        services.AddShellAndUpdate(composition);
    }
}
