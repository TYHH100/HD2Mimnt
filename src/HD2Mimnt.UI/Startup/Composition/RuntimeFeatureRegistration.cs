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

internal static class RuntimeFeatureRegistration
{
    public static void AddRuntimeFeatures(this IServiceCollection services, AppComposition composition)
    {
        var appDataPath = composition.AppDataPath;
        var dbPath = composition.DatabasePath;
        var storageLocations = composition.Locations;
        services.AddSingleton(sp => new BackupService(
            appDataPath,
            sp.GetRequiredService<HD2MimntDbContext>(),
            sp.GetRequiredService<SettingsService>()));
        services.AddSingleton<HD2Mimnt.Core.Interop.IOfflineInteropSource>(_ =>
            new HD2Mimnt.Infrastructure.Interop.OfflineInteropSnapshotReader(dbPath));
        services.AddSingleton(_ => new HD2Mimnt.Infrastructure.Interop.OfflineInteropPublisher(composition.Storage.BootstrapPath));
        services.AddSingleton<IOfflineInteropPublisher>(sp => sp.GetRequiredService<HD2Mimnt.Infrastructure.Interop.OfflineInteropPublisher>());
        services.AddSingleton<OfflineInteropService>();
        services.AddSingleton<IFileLogService>(new FileLogService(
            Path.Combine(appDataPath, "Logs"), () => composition.Diagnostics.RetentionDays));

        services.AddSingleton(sp => new GameDetectionService(
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<HellForgeSessionService>(),
            sp.GetService<ILogger<GameDetectionService>>()));

        // 游戏运行时 CPU 调度：拓扑/控制器/观察器都在 Infrastructure，UI 只经过 Application 服务。
        services.AddSingleton<ICpuTopologyProvider, Win32CpuTopologyProvider>();
        services.AddSingleton<IProcessSchedulingNativeApi, Win32ProcessSchedulingNativeApi>();
        services.AddSingleton<IProcessSchedulingController>(sp => new Win32ProcessSchedulingController(
            sp.GetRequiredService<IProcessSchedulingNativeApi>()));
        services.AddSingleton<IGameProcessLocator, GameProcessLocator>();
        services.AddSingleton<IGameCpuSchedulingService>(sp => new GameCpuSchedulingService(
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<ICpuTopologyProvider>(),
            sp.GetRequiredService<IProcessSchedulingController>(),
            sp.GetRequiredService<IGameProcessLocator>(),
            sp.GetService<ILogger<GameCpuSchedulingService>>()));
        services.AddSingleton(sp => new HellForgeService(
            sp.GetRequiredService<SettingsService>(),
            sp.GetService<ILogger<HellForgeService>>()));
        services.AddSingleton(sp => new HellForgeSessionService(
            sp.GetRequiredService<HellForgeService>(),
            sp.GetService<ILogger<HellForgeSessionService>>()));
        services.AddSingleton(sp => new HellForgeModSyncService(
            sp.GetRequiredService<HellForgeService>(),
            sp.GetRequiredService<IProfileRepository>(),
            sp.GetRequiredService<IModRepository>(),
            sp.GetRequiredService<SettingsService>(),
            sp.GetServices<IDeploymentMethod>(),
            Path.Combine(appDataPath, "hellforge-sync.json"),
            sp.GetService<ILogger<HellForgeModSyncService>>(),
            Path.Combine(storageLocations.CachePath, "HellForgeSync")));

        services.AddSingleton<NotificationService>();
        services.AddSingleton<ConfirmationService>();
        services.AddSingleton<IConfirmationService>(sp => sp.GetRequiredService<ConfirmationService>());
        services.AddSingleton<Hd2ClVariantPromptService>();
        services.AddSingleton<IHd2ClVariantPrompt>(sp => sp.GetRequiredService<Hd2ClVariantPromptService>());
        services.AddSingleton<Ias2VariantPromptService>();
        services.AddSingleton<IIas2VariantPrompt>(sp => sp.GetRequiredService<Ias2VariantPromptService>());
        services.AddSingleton<MmdSourceInfoPromptService>();
        services.AddSingleton<IHd2ClMmdSourceInfoPrompt>(sp => sp.GetRequiredService<MmdSourceInfoPromptService>());
        services.AddSingleton<ImagePreviewService>();
    }
}
