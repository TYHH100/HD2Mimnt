using HD2Mimnt.Application.Services;
using HD2Mimnt.Application.Services.AI;
using HD2Mimnt.Application.Localization;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Platforms;
using HD2Mimnt.Core.AudioPreview;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Repositories;
using HD2Mimnt.Infrastructure.Scheduling;
using HD2Mimnt.Infrastructure.Services;
using HD2Mimnt.Infrastructure.Deployment;
using HD2Mimnt.Infrastructure.Analysis;
using HD2Mimnt.Infrastructure.Downloads;
using HD2Mimnt.Infrastructure.Localization;
using HD2Mimnt.Infrastructure.Platforms;
using HD2Mimnt.Infrastructure.Storage;
using HD2Mimnt.Infrastructure.Migration;
using HD2Mimnt.Infrastructure.ModelPreview;
using HD2Mimnt.UI.ViewModels;
using HD2Mimnt.UI.Services;
using HD2Mimnt.UI.Controls;
using HD2Mimnt.UI.Localization;
using HD2Mimnt.UI.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.IO;

namespace HD2Mimnt.UI.Startup.Composition;

internal static class ModManagementRegistration
{
    public static void AddModManagement(this IServiceCollection services, AppComposition composition)
    {
        var storageLocations = composition.Locations;
        var modsStoragePath = composition.ModsPath;
        // 应用层
        services.AddSingleton(sp => new McpSupportService(
            ExecutablePathResolver.Resolve(AppContext.BaseDirectory, "HD2Mimnt.Agent"),
            Environment.GetEnvironmentVariable("HD2MIMNT_DATA_PATH")));
        services.AddTransient<McpSupportViewModel>();
        services.AddSingleton<ArchivePasswordService>();
        services.AddSingleton(sp => new ModService(
            sp.GetRequiredService<IModRepository>(),
            modsStoragePath,
            sp.GetRequiredService<IArchiveExtractor>(),
            sp.GetService<ILogger<ModService>>(),
            sp.GetRequiredService<DeploymentService>(), storageLocations.TempPath,
            sp.GetRequiredService<SettingsService>(), sp.GetRequiredService<ProfileService>(),
            sp.GetRequiredService<IPluginEventDispatcher>()));
        services.AddSingleton(sp => new TestDataService(
            sp.GetRequiredService<ModService>()));

        services.AddSingleton(sp => new ProfileService(
            sp.GetRequiredService<IProfileRepository>(),
            sp.GetRequiredService<IModRepository>(),
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<IDeploymentRepository>()));
        services.AddSingleton<ModBinarySearchService>();

        // 外部管理器迁移：读取器只读源数据，实际复制和落库由 Application 服务完成。
        services.AddSingleton<IExternalManagerReader, Helldivers2ModManagerReader>();
        services.AddSingleton<IExternalManagerReader, EchelonReader>();
        services.AddSingleton<IExternalManagerReader, Hd2ArsenalReader>();
        services.AddSingleton<IExternalManagerWriter, Helldivers2ModManagerWriter>();
        services.AddSingleton<IExternalManagerWriter, EchelonWriter>();
        services.AddSingleton<IExternalManagerWriter, Hd2ArsenalWriter>();
        services.AddSingleton<ExternalManagerExportService>();
        services.AddTransient<ManagerMigrationViewModel>();
        services.AddSingleton(sp => new ExternalManagerMigrationService(
            sp.GetServices<IExternalManagerReader>(),
            sp.GetRequiredService<ModService>(),
            sp.GetRequiredService<ProfileService>(),
            sp.GetRequiredService<SettingsService>(),
            sp.GetService<ILogger<ExternalManagerMigrationService>>()));

        services.AddSingleton<IModContentIndexRepository, ModContentIndexRepository>();
        services.AddSingleton(sp => new ModContentIndexService(
            sp.GetRequiredService<IModRepository>(),
            sp.GetRequiredService<IModContentIndexRepository>(),
            sp.GetService<ILogger<ModContentIndexService>>()));
        services.AddSingleton(sp => new ConflictDetectionService(
            sp.GetRequiredService<IProfileRepository>(),
            sp.GetRequiredService<IModRepository>(),
            sp.GetService<SettingsService>(),
            sp.GetRequiredService<ModContentIndexService>()));
        services.AddSingleton(sp => new ModResourceRelationshipService(
            sp.GetRequiredService<IModRepository>(),
            sp.GetRequiredService<IProfileRepository>(),
            sp.GetService<SettingsService>(),
            sp.GetRequiredService<ModContentIndexService>()));
        services.AddSingleton<ModGpuUsageService>();
        services.AddSingleton<IModCompatibilityAnalyzer, ModCompatibilityAnalyzer>();
        services.AddSingleton<ICompatibilityResultStore, CompatibilityResultRepository>();
        services.AddSingleton(sp => new ModContentSearchService(
            sp.GetRequiredService<IModRepository>(),
            sp.GetRequiredService<IModContentIndexRepository>(),
            sp.GetRequiredService<IProfileRepository>(),
            sp.GetService<SettingsService>(),
            sp.GetService<ILogger<ModContentSearchService>>(),
            sp.GetRequiredService<ModContentIndexService>()));
        services.AddKeyedSingleton<System.Net.Http.HttpClient>("compatibility-names", (_, _) => new System.Net.Http.HttpClient
            { Timeout = TimeSpan.FromSeconds(15) });
        services.AddSingleton<ICompatibilityResourceNames>(sp => new CompatibilityResourceNameProvider(
            sp.GetRequiredKeyedService<System.Net.Http.HttpClient>("compatibility-names"), storageLocations.CachePath));
        // 护甲套装索引同样在运行时下载并持久化到 CachePath，与 Worker 共用同一份缓存文件。
        services.AddSingleton<IArmorSetIndexProvider>(sp => new ArmorSetIndexProvider(
            sp.GetRequiredKeyedService<System.Net.Http.HttpClient>("compatibility-names"), storageLocations.CachePath));
        services.AddSingleton<IGameUnitReferenceReader>(_ => new GameUnitReferenceReader(storageLocations.CachePath));
        services.AddSingleton<IGameSoundBankReader>(sp => (GameUnitReferenceReader)sp.GetRequiredService<IGameUnitReferenceReader>());
        services.AddSingleton<HD2Mimnt.Infrastructure.SoundFix.SoundFixInspector>();
        services.AddSingleton<ISoundFixInspector>(sp =>
            sp.GetRequiredService<HD2Mimnt.Infrastructure.SoundFix.SoundFixInspector>());
        services.AddSingleton(sp => new SoundFixService(sp.GetRequiredService<IModRepository>(), sp.GetRequiredService<ModService>(),
            sp.GetRequiredService<ISoundFixInspector>(), sp.GetRequiredService<ISoundFixBackupStore>(),
            sp.GetRequiredService<SettingsService>(), Path.Combine(storageLocations.AppDataPath, "SoundFixBackups")));
        services.AddTransient<SoundFixViewModel>();
        services.AddSingleton(sp => new HD2Mimnt.Infrastructure.Textures.TextureDownscaleService());
        services.AddSingleton(sp => new TextureDownscaleService(sp.GetRequiredService<IModRepository>(),
            sp.GetRequiredService<ModService>(), sp.GetRequiredService<ModGpuUsageService>(),
            Path.Combine(storageLocations.AppDataPath, "TextureDownscaleBackups"),
            sp.GetRequiredService<IPatchResourceInspector>(),
            sp.GetRequiredService<ITextureDownscaler>()));
        services.AddSingleton(sp => new TextureThumbnailService(sp.GetRequiredService<IModRepository>(),
            sp.GetRequiredService<IPatchResourceInspector>()));
        services.AddSingleton(sp => new TextureBackupService(
            Path.Combine(storageLocations.AppDataPath, "TextureDownscaleBackups")));
        services.AddSingleton<TextureDownscaleViewModel>();
        services.AddTransient<ModBinarySearchViewModel>();
        services.AddSingleton<ModCompatibilityService>();
        services.AddSingleton<ILuaExtractionStore, LuaExtractionRepository>();
        services.AddSingleton<LuaExtractionService>();

        services.AddSingleton<IExternalToolService>(sp => new ExternalToolService(
            sp.GetRequiredService<IExternalToolRepository>(),
            sp.GetRequiredService<ILogger<ExternalToolService>>()));
        services.AddSingleton<IPluginService>(sp => new PluginService(
            sp.GetRequiredService<IPluginRepository>(),
            sp.GetRequiredService<IPluginPermissionRepository>(),
            sp.GetRequiredService<IPluginExecutionRepository>(),
            sp.GetRequiredService<IPluginHostManager>(),
            permissionChecker: sp.GetRequiredService<HD2Mimnt.Core.Interfaces.IPluginPermissionChecker>(),
            installedPluginsPath: storageLocations.InstalledPluginsPath,
            auditService: sp.GetRequiredService<IPluginAuditService>(),
            auditContext: sp.GetRequiredService<PluginAuditContext>(),
            archiveExtractor: sp.GetRequiredService<IArchiveExtractor>(),
            tempDirectory: storageLocations.TempPath));

        services.AddSingleton(sp => new SearchService(
            sp.GetRequiredService<IModRepository>(),
            sp.GetService<ILogger<SearchService>>()));
    }
}
