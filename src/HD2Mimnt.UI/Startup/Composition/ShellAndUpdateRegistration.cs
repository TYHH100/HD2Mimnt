using HD2Mimnt.Application.Services;
using HD2Mimnt.Application.Services.AI;
using HD2Mimnt.Application.Localization;
using HD2Mimnt.Core.Interfaces;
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

internal static class ShellAndUpdateRegistration
{
    public static void AddShellAndUpdate(this IServiceCollection services, AppComposition composition)
    {
        // 应用自更新：检查/下载/安装编排 + "关于"页视图模型
        services.AddKeyedSingleton<System.Net.Http.HttpClient>("app-update", (_, _) => new System.Net.Http.HttpClient());
        services.AddSingleton<HD2Mimnt.Core.Interfaces.IAppUpdateService>(sp =>
            new HD2Mimnt.Application.Services.AppUpdateService(
                new HD2Mimnt.Infrastructure.Updates.GitHubAppUpdateClient(
                    sp.GetRequiredKeyedService<System.Net.Http.HttpClient>("app-update")),
                sp.GetRequiredService<IHttpDownloadService>(),
                sp.GetRequiredService<StorageSettingsService>(),
                logger: sp.GetRequiredService<ILogger<HD2Mimnt.Application.Services.AppUpdateService>>(),
                fallbackReleaseClient: new HD2Mimnt.Infrastructure.Updates.CodebergAppUpdateClient(
                    sp.GetRequiredKeyedService<System.Net.Http.HttpClient>("app-update")),
                settings: sp.GetRequiredService<SettingsService>(),
                downloadOptionsProvider: sp.GetRequiredService<IDownloadOptionsProvider>()));
        services.AddSingleton<AppUpdateViewModel>();

        services.AddTransient(sp => new MainWindowViewModel(
            sp.GetRequiredService<LibraryViewModel>(),
            sp.GetRequiredService<ProfileViewModel>(),
            sp.GetRequiredService<ConflictsViewModel>(),
            sp.GetRequiredService<GameDetectionService>(),
            sp.GetRequiredService<NotificationService>(),
            sp.GetRequiredService<TaskService>(),
            sp.GetRequiredService<TestDataService>(),
            sp.GetRequiredService<ProfileService>(),
            sp.GetRequiredService<ModService>(),
            sp.GetRequiredService<DeploymentService>(),
            sp.GetRequiredService<SettingsViewModel>(),
            sp.GetRequiredService<TaskCenterViewModel>(),
            sp.GetRequiredService<NotificationPanelViewModel>(),
            sp.GetRequiredService<ExternalToolsViewModel>(),
            sp.GetRequiredService<PluginManagementViewModel>(),
            sp.GetRequiredService<BackupViewModel>(),
            sp.GetRequiredService<LogViewModel>(),
            sp.GetRequiredService<ConfirmationService>(),
            sp.GetRequiredService<ImagePreviewService>(),
            sp.GetRequiredService<NexusModsTestService>(),
            sp.GetRequiredService<ManagerMigrationViewModel>(),
            sp.GetRequiredService<BrowseModsViewModel>(),
            sp.GetRequiredService<DirectDownloadViewModel>(),
            sp.GetRequiredService<ModCreationViewModel>(),
            // HD2IAS 管理：上游仍在内测，旧管理页重新开放入口，页内各区块默认折叠。
            sp.GetRequiredService<Hd2IASManagementViewModel>(),
            sp.GetRequiredService<ModCompatibilityViewModel>(), sp.GetRequiredService<SoundFixViewModel>(),
            sp.GetRequiredService<IasSystemViewModel>(),
            sp.GetRequiredService<AppUpdateViewModel>(),
            sp.GetRequiredService<IPluginService>(),
            sp.GetRequiredService<HellForgeViewModel>(),
            sp.GetRequiredService<HellForgeSessionService>(),
            sp.GetRequiredService<Hd2ClViewModel>(),
            sp.GetRequiredService<Hd2ClVariantPromptService>(),
            sp.GetRequiredService<MmdAdaptationViewModel>(),
            sp.GetRequiredService<MmdSourceInfoPromptService>(),
            sp.GetRequiredService<ModBinarySearchViewModel>(),
            sp.GetRequiredService<PluginWebView2Environment>(),
            sp.GetRequiredService<McpSupportViewModel>(),
            sp.GetRequiredService<TutorialDefinitionService>(),
            sp.GetRequiredService<TutorialGuideCoordinator>()));
    }
}
