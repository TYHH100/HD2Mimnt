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

internal static class TaskDeploymentAndSettingsRegistration
{
    public static void AddTasksDeploymentAndSettings(this IServiceCollection services, AppComposition composition)
    {
        var appDataPath = composition.AppDataPath;
        // Task Center
        services.AddSingleton<IWorkerHostManager>(sp => new WorkerHostManager(
            sp.GetService<ILogger<WorkerHostManager>>()));
        services.AddSingleton(sp =>
        {
            var taskService = new TaskService(
                sp.GetRequiredService<ITaskRepository>(),
                sp,
                sp.GetRequiredService<IWorkerHostManager>(),
                sp.GetService<ILogger<TaskService>>());
            // 重 IO 任务在 HD2Mimnt.Worker 独立进程执行，崩溃/卡死不影响主 UI。
            // 注册放在 DI 工厂里，UI 测试只构建服务容器也能拿到完整任务图。
            taskService.RegisterProcessWorker("Validation");
            taskService.RegisterProcessWorker("Deployment");
            taskService.RegisterProcessWorker("Cleanup");
            taskService.RegisterProcessWorker("HellForgeSync");
            taskService.RegisterProcessWorker("Import");
            return taskService;
        });
        services.AddSingleton<PlatformDownloadTaskRunner>();

        // 部署相关（补充缺失的注册）
        services.AddSingleton<IDeploymentRepository, DeploymentRepository>();
        services.AddSingleton<DeploymentStateMigrationService>();
        services.AddSingleton<IDeploymentStateMigration>(sp => sp.GetRequiredService<DeploymentStateMigrationService>());

        // 注册三种部署方法
        services.AddSingleton<IDeploymentMethod, CopyDeploymentMethod>();
        services.AddSingleton<IDeploymentMethod, SymbolicLinkDeploymentMethod>();
        services.AddSingleton<IDeploymentMethod, HardLinkDeploymentMethod>();

        services.AddSingleton(sp => new DeploymentService(
            sp.GetRequiredService<IProfileRepository>(),
            sp.GetRequiredService<IModRepository>(),
            sp.GetRequiredService<IDeploymentRepository>(),
            sp.GetServices<IDeploymentMethod>(),
            sp.GetService<ILogger<DeploymentService>>(),
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<DeploymentStateMigrationService>(),
            sp.GetRequiredService<IPluginEventDispatcher>()));

        // 配置变更后的防抖自动部署；与手动部署共用 Worker 进程任务通道。
        services.AddSingleton(sp => new AutoDeployService(
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<ProfileService>(),
            new AutoDeployTaskRunner(sp.GetRequiredService<TaskService>()),
            sp.GetRequiredService<NotificationService>(),
            sp.GetRequiredService<GameDetectionService>()));

        // 新增核心服务
        services.AddSingleton(sp =>
        {
            var settings = new SettingsService(
            sp.GetRequiredService<ISettingsRepository>(),
            appDataPath,
            sp.GetService<ILogger<SettingsService>>());
            composition.Diagnostics.Attach(settings);
            return settings;
        });

        services.AddSingleton<ISystemLanguageProvider, SystemLanguageProvider>();
        services.AddSingleton<TranslationCatalog>();
        services.AddSingleton<LocalizationService>();
        services.AddSingleton<ILocalizationService>(sp => sp.GetRequiredService<LocalizationService>());
        services.AddSingleton(sp =>
        {
            var adapter = UiLocalization.Current;
            adapter.Attach(sp.GetRequiredService<ILocalizationService>());
            return adapter;
        });
    }
}
