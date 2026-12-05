using HD2Mimnt.Application.Services;
using HD2Mimnt.Application.Services.AI;
using HD2Mimnt.Application.Localization;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.NativeCompanion;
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
                sp.GetRequiredService<IWorkerHostManager>());
            // 重 IO 任务在 HD2Mimnt.Worker 独立进程执行，崩溃/卡死不影响主 UI。
            // 注册放在 DI 工厂里，UI 测试只构建服务容器也能拿到完整任务图。
            taskService.RegisterProcessWorker("Validation");
            taskService.RegisterProcessWorker("Deployment");
            taskService.RegisterProcessWorker("Cleanup");
            taskService.RegisterProcessWorker("HellForgeSync");
            taskService.RegisterProcessWorker("Import");
            taskService.RegisterProcessWorker("Hd2ClConversion");
            taskService.RegisterProcessWorker("MmdAdaptation");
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

        // MDL3 原生伴生组件安装（签名校验；3.0+ 落位 %ProgramData%\MDL3，2.x 落位 %LOCALAPPDATA%\MDL3）。
        services.AddSingleton(sp => new Mdl3CompanionService(
            sp.GetRequiredService<IMdl3CompanionInstaller>(),
            sp.GetRequiredService<IEacCertificateInstaller>(),
            sp.GetService<ILogger<Mdl3CompanionService>>()));

        services.AddSingleton(sp => new DeploymentService(
            sp.GetRequiredService<IProfileRepository>(),
            sp.GetRequiredService<IModRepository>(),
            sp.GetRequiredService<IDeploymentRepository>(),
            sp.GetServices<IDeploymentMethod>(),
            sp.GetService<ILogger<DeploymentService>>(),
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<DeploymentStateMigrationService>(),
            // IAS armor 配套生成在部署成功后触发；延迟解析避免 ModService↔DeploymentService 构造环。
            () => sp.GetService<HD2Mimnt.Core.Interfaces.IIasCompanionService>(),
            sp.GetRequiredService<Mdl3CompanionService>()));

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
