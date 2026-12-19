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
using HD2Mimnt.Infrastructure.Ports;
using HD2Mimnt.Infrastructure.Archive;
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

internal static class InfrastructureRegistration
{
    public static void AddInfrastructure(this IServiceCollection services, AppComposition composition)
    {
        var appDataPath = composition.AppDataPath;
        var diagnosticLogSettings = composition.Diagnostics;
        services.AddSingleton(diagnosticLogSettings);

        // Core 端口 → Infrastructure 适配器；需要宿主上下文的端口由各自模块另行注册。
        services.AddInfrastructurePorts();
        services.AddSingleton<IArchiveExtractor>(sp => new PasswordAwareArchiveExtractor(
            sp.GetRequiredService<ArchivePasswordService>(),
            sp.GetRequiredService<IPasswordArchiveExtractor>()));
        // 筛选只读内存快照，避免记录设置日志时重新获取设置锁。
        services.AddLogging(builder =>
        {
            // 全局下限放到最低，让 DiagnosticLogSettings 的内存快照成为唯一门槛；
            // 否则工厂默认 Information 会先于 filter 拦截 Debug/Trace，开发版无法真正全开。
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddConsole();
            // 按天分片 + 保留天数由 DiagnosticLogSettings 快照提供，避免写日志时读设置库。
            builder.AddProvider(new FileLogProvider(
                Path.Combine(appDataPath, "Logs"), "application", () => diagnosticLogSettings.RetentionDays));
            builder.AddFilter((_, level) => diagnosticLogSettings.IsEnabled(level));
        });
    }
}
