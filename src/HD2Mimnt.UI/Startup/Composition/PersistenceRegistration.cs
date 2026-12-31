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

internal static class PersistenceRegistration
{
    public static void AddPersistence(this IServiceCollection services, AppComposition composition)
    {
        var dbPath = composition.DatabasePath;
        var imageCachePath = composition.ImageCachePath;
        // 基础设施层
        services.AddSingleton(sp => new HD2MimntDbContext(dbPath));
        services.AddSingleton<ISettingsRepository>(_ => new SettingsRepository(dbPath));
        services.AddSingleton<IModRepository, ModRepository>();
        services.AddSingleton<IProfileRepository, ProfileRepository>();
        services.AddSingleton<ITaskRepository, TaskRepository>();
        services.AddSingleton<IExternalToolRepository, ExternalToolRepository>();
        services.AddSingleton<IPluginRepository, PluginRepository>();
        services.AddSingleton<IPluginPermissionRepository, PluginPermissionRepository>();
        services.AddSingleton<IPluginExecutionRepository, PluginExecutionRepository>();
        services.AddSingleton<IPluginAuditRepository, PluginAuditRepository>();
        services.AddSingleton<IPlatformCredentialStore, PlatformCredentialStore>();
        services.AddSingleton<IAIProviderConfigRepository, AIProviderConfigRepository>();
        services.AddSingleton<IAIService, AIService>();

        // 插件安全边界：密钥守卫、AI 中介、违规上报、只读数据代理、事件分发
        services.AddSingleton<IPluginSecretGuard, PluginSecretGuard>();
        services.AddSingleton<IPluginAiBroker, PluginAiBroker>();
        services.AddSingleton<IPluginDataBroker>(sp => new PluginDataBroker(
            sp.GetRequiredService<HD2Mimnt.Core.Interfaces.IPluginPermissionChecker>(),
            sp.GetRequiredService<IModRepository>(),
            sp.GetRequiredService<IProfileRepository>(),
            sp.GetRequiredService<IDeploymentRepository>(),
            sp.GetService<IModContentIndexRepository>(),
            sp.GetService<ModContentIndexService>(),
            sp.GetService<ICompatibilityResultStore>(),
            sp.GetService<SettingsService>(),
            sp.GetService<ILogger<PluginDataBroker>>()));
        services.AddSingleton<IPluginEventDispatcher, PluginEventDispatcher>();
        // 会话级授权：安装时选“仅本次允许”的权限只留在内存，重启失效
        services.AddSingleton<HD2Mimnt.Core.Interfaces.IPluginGrantSession, HD2Mimnt.Core.Interfaces.PluginGrantSession>();
        // 权限统一判定：PluginService 的权限检查与宿主启动快照共用
        services.AddSingleton<HD2Mimnt.Core.Interfaces.IPluginPermissionChecker, HD2Mimnt.Application.Services.PluginPermissionChecker>();
        services.AddSingleton<IPluginSecurityReporter, PluginSecurityReporter>();
        // 审计日志：唯一写入入口负责脱敏与敏感分类；追踪上下文串联一次顶层操作及其内部子调用
        services.AddSingleton<PluginAuditContext>();
        services.AddSingleton<IPluginAuditService>(sp => new PluginAuditService(
            sp.GetRequiredService<IPluginAuditRepository>(),
            sp.GetRequiredService<IPluginSecretGuard>(),
            sp.GetService<ILogger<PluginAuditService>>()));
        services.AddSingleton<IPluginHostManager>(sp => new PluginHostManager(
            storage: composition.Storage,
            logger: sp.GetService<ILogger<PluginHostManager>>(),
            aiBroker: sp.GetRequiredService<IPluginAiBroker>(),
            securityReporter: sp.GetRequiredService<IPluginSecurityReporter>(),
            secretGuard: sp.GetRequiredService<IPluginSecretGuard>(),
            loggerFactory: sp.GetService<ILoggerFactory>(),
            permissionChecker: sp.GetRequiredService<HD2Mimnt.Core.Interfaces.IPluginPermissionChecker>(),
            dataBroker: sp.GetRequiredService<IPluginDataBroker>(),
            auditService: sp.GetRequiredService<IPluginAuditService>(),
            auditContext: sp.GetRequiredService<PluginAuditContext>(),
            pluginRepository: sp.GetRequiredService<HD2Mimnt.Core.Interfaces.IPluginRepository>()));
        services.AddSingleton<OptionTranslationService>();
    }
}
