using HD2Mimnt.Application.Services;
using HD2Mimnt.Application.Services.AI;
using HD2Mimnt.Application.Localization;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.Tutorials;
using HD2Mimnt.Core.Entities;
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
using HD2Mimnt.Infrastructure.NativeCompanion;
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

internal static class UiViewModelRegistration
{
    public static void AddViewModels(this IServiceCollection services, AppComposition composition)
    {
        // 功能引导配置：一人一份文件放在应用数据目录，制作器、预览与后续插件注入共用。
        var tutorialsPath = Path.Combine(composition.AppDataPath, "Tutorials");
        services.AddSingleton<ITutorialDefinitionStore>(_ => new TutorialDefinitionStore(tutorialsPath));
        services.AddSingleton(sp => new TutorialDefinitionService(sp.GetRequiredService<ITutorialDefinitionStore>()));

        // 演示场景：预览时注入虚拟数据（如一条不存在的模组详情），只存在内存，预览结束即撤除。
        services.AddSingleton<ITutorialDemoScene>(_ => new ModDetailDemoScene(TutorialDemoHosts.MainWindow));
        services.AddSingleton<ITutorialDemoScene>(_ => new ModelPreviewDemoScene(TutorialDemoHosts.ModelPreview));
        services.AddSingleton<ITutorialDemoScene>(_ => new ModListedDemoScene(TutorialDemoHosts.MainWindow));
        services.AddSingleton(sp => new TutorialDemoSceneRegistry(sp.GetServices<ITutorialDemoScene>()));
        services.AddSingleton<TutorialGuideCoordinator>();

        // UI 层 ViewModels
        services.AddTransient(sp => new LibraryViewModel(
            sp.GetRequiredService<ModService>(),
            sp.GetRequiredService<SearchService>(),
            sp.GetRequiredService<ProfileService>(),
            sp.GetRequiredService<NotificationService>(),
            sp.GetRequiredService<DeploymentService>(),
            sp.GetRequiredService<GameDetectionService>(),
            sp.GetRequiredService<IConfirmationService>(),
            sp.GetRequiredService<ImagePreviewService>(),
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<ModLinkService>(),
            sp.GetRequiredService<ModOnlineService>(),
            sp.GetRequiredService<IWebsiteDownloadLauncher>(),
            sp.GetRequiredService<BrowserDownloadHandoffService>(),
            sp.GetRequiredService<ModCompatibilityViewModel>(),
            sp.GetRequiredService<PlatformDownloadTaskRunner>(), sp.GetRequiredService<ModelPreviewViewModel>(), sp.GetRequiredService<AudioPreviewViewModel>(),
            sp.GetRequiredService<LuaExtractionService>(), sp.GetRequiredService<IPluginService>(),
            sp.GetRequiredService<TaskService>(), sp.GetRequiredService<HD2Mimnt.Core.Hd2IAS.IHd2ClConversionService>(),
            sp.GetRequiredService<IHd2ClVariantPrompt>(), sp.GetRequiredService<ModGpuUsageService>(),
            sp.GetRequiredService<HellForgeModSyncService>(), sp.GetRequiredService<TextureDownscaleViewModel>(),
            sp.GetRequiredService<HD2Mimnt.Core.Hd2IAS.IIas2ConversionService>(),
            sp.GetRequiredService<IIas2VariantPrompt>()));

        services.AddTransient(sp => new ProfileViewModel(
            sp.GetRequiredService<ProfileService>(),
            sp.GetRequiredService<ModService>(),
            sp.GetRequiredService<NotificationService>(),
            sp.GetRequiredService<IConfirmationService>(),
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<ImagePreviewService>(),
            sp.GetRequiredService<DeploymentService>(),
            sp.GetRequiredService<ModCompatibilityViewModel>(), sp.GetRequiredService<ModelPreviewViewModel>(), sp.GetRequiredService<AudioPreviewViewModel>(),
            sp.GetRequiredService<OptionTranslationService>(),
            sp.GetRequiredService<HD2Mimnt.Core.Hd2IAS.IHd2ClConversionService>(),
            sp.GetRequiredService<IHd2ClVariantPrompt>(), sp.GetRequiredService<ModGpuUsageService>(),
            sp.GetRequiredService<HD2Mimnt.Core.Hd2IAS.IIas2ConversionService>(),
            sp.GetRequiredService<IIas2VariantPrompt>()));

        services.AddTransient(sp => new ConflictsViewModel(
            sp.GetRequiredService<ConflictDetectionService>(),
            sp.GetRequiredService<ProfileService>(),
            sp.GetRequiredService<NotificationService>()));

        services.AddTransient(sp => new SettingsViewModel(
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<GameDetectionService>(),
            sp.GetRequiredService<NotificationService>(),
            sp.GetRequiredService<IImageCacheService>(),
            sp.GetRequiredService<DownloadSettingsService>(),
            sp.GetRequiredService<UiLocalization>(),
            sp.GetRequiredService<StorageSettingsService>(),
            sp.GetRequiredService<NexusModsAccountViewModel>(), sp.GetRequiredService<AyakaModsAccountViewModel>(),
            sp.GetRequiredService<IConfirmationService>(), sp.GetRequiredService<ModCompatibilityService>(),
            sp.GetRequiredService<AiTranslationSettingsViewModel>(),
            sp.GetRequiredService<AppUpdateViewModel>(), sp.GetRequiredService<IBrowserLauncher>(),
            sp.GetRequiredService<IGameCpuSchedulingService>()));
        services.AddTransient(sp => new TaskCenterViewModel(
            sp.GetRequiredService<TaskService>(),
            sp.GetRequiredService<IConfirmationService>()));
        services.AddTransient(sp => new ExternalToolsViewModel(
            sp.GetRequiredService<IExternalToolService>(),
            sp.GetRequiredService<ConfirmationService>()));
        services.AddTransient(sp => new PluginManagementViewModel(
            sp.GetRequiredService<IPluginService>(),
            sp.GetRequiredService<ConfirmationService>()));
        services.AddTransient(sp => new AiTranslationSettingsViewModel(
            sp.GetRequiredService<IAIService>(),
            sp.GetRequiredService<IAIProviderConfigRepository>(),
            sp.GetRequiredService<SettingsService>()));
        services.AddTransient(sp => new BackupViewModel(
            sp.GetRequiredService<BackupService>(),
            sp.GetRequiredService<ConfirmationService>(),
            sp.GetRequiredService<NotificationService>()));
        services.AddTransient(sp => new LogViewModel(
            sp.GetRequiredService<IFileLogService>(), sp.GetRequiredService<SettingsService>()));
    }
}
