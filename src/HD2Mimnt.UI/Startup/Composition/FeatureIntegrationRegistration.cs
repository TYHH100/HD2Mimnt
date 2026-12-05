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

internal static class FeatureIntegrationRegistration
{
    public static void AddFeatureIntegrations(this IServiceCollection services, AppComposition composition)
    {
        var storageLocations = composition.Locations;
        var appDataPath = composition.AppDataPath;
        services.AddSingleton<HD2Mimnt.Core.Hd2IAS.IHd2IASPackageReader, HD2Mimnt.Infrastructure.Hd2IAS.PackageManifestReader>();
        services.AddSingleton<HD2Mimnt.Core.Hd2IAS.IHd2IASRuntimeInspector, HD2Mimnt.Infrastructure.Hd2IAS.RuntimeCompatibilityChecker>();
        services.AddSingleton<HD2Mimnt.Core.Hd2IAS.IHd2IASLuaCompiler, HD2Mimnt.Infrastructure.Hd2IAS.LuaCompilerValidator>();
        services.AddKeyedSingleton<System.Net.Http.HttpClient>("hd2ias-updates", (_, _) =>
            new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) });
        services.AddSingleton<HD2Mimnt.Core.Hd2IAS.IHd2IASUpdateSource>(sp =>
            new HD2Mimnt.Infrastructure.Hd2IAS.GitHubUpdateSource(
                sp.GetRequiredKeyedService<System.Net.Http.HttpClient>("hd2ias-updates"),
                sp.GetRequiredService<IHttpDownloadService>()));
        services.AddSingleton(sp => new HD2Mimnt.Infrastructure.Hd2IAS.Hd2IASDeploymentStore(Path.Combine(storageLocations.AppDataPath, "HD2IAS"),
            Path.Combine(storageLocations.CachePath, "HD2IAS"), sp.GetRequiredService<HD2Mimnt.Core.Hd2IAS.IHd2IASPackageReader>()));
        services.AddSingleton(sp => new Hd2IASIntegrationService(
            sp.GetRequiredService<HD2Mimnt.Core.Hd2IAS.IHd2IASPackageReader>(),
            sp.GetRequiredService<HD2Mimnt.Core.Hd2IAS.IHd2IASRuntimeInspector>(),
            sp.GetRequiredService<HD2Mimnt.Core.Hd2IAS.IHd2IASLuaCompiler>(),
            sp.GetRequiredService<HD2Mimnt.Core.Hd2IAS.IHd2IASUpdateSource>(),
            Path.Combine(storageLocations.CachePath, "HD2IAS"),
            sp.GetRequiredService<HD2Mimnt.Infrastructure.Hd2IAS.Hd2IASDeploymentStore>(),
            sp.GetRequiredService<IDeploymentRepository>(), sp.GetRequiredService<ModService>()));
        services.AddTransient<Hd2IASManagementViewModel>();
        // 新版 IAS 系统（HD2IntegratedArmorSystem）：位置/Runtime 发现 + armor 配套生成。
        services.AddSingleton<HD2Mimnt.Core.Interfaces.IIasSystemService>(sp =>
            new IasSystemService(sp.GetRequiredService<ModService>(), sp.GetRequiredService<SettingsService>()));
        services.AddSingleton<HD2Mimnt.Core.Interfaces.IIasCompanionService>(sp =>
            new IasCompanionService(
                sp.GetRequiredService<HD2Mimnt.Core.Interfaces.IIasSystemService>(),
                sp.GetRequiredService<ModService>(),
                sp.GetRequiredService<HD2Mimnt.Core.Interfaces.IDeploymentRepository>(),
                sp.GetRequiredService<SettingsService>(),
                Path.Combine(appDataPath, "IAS-Transactions"),
                Path.Combine(appDataPath, "Cache", "IAS-Generator"),
                Path.Combine(appDataPath, "IAS-System", "deployment.json"),
                sp.GetRequiredService<HD2Mimnt.Core.Hd2IAS.IIasCompanionToolchain>()));
        services.AddTransient<IasSystemViewModel>();
        services.AddSingleton<HD2Mimnt.Core.Hd2IAS.IHd2ClConversionService>(sp =>
            new Hd2ClConversionService(sp.GetRequiredService<ModService>(),
                sp.GetRequiredService<ProfileService>(), sp.GetRequiredService<SettingsService>(),
                sp.GetRequiredService<TaskService>(),
                sp.GetRequiredService<IHd2ClArtifactBuilder>(),
                sp.GetRequiredService<IHd2ClVariantPlanner>(),
                sp.GetRequiredService<IArchiveWriter>()));
        services.AddSingleton<HD2Mimnt.Core.Hd2IAS.IMmdAdaptationService>(sp =>
            new MmdAdaptationService(sp.GetRequiredService<ModService>(),
                sp.GetRequiredService<ProfileService>(), sp.GetRequiredService<TaskService>(),
                sp.GetRequiredService<IArchiveWriter>()));
        services.AddTransient<Hd2ClViewModel>();
        services.AddTransient(sp => new MmdAdaptationViewModel(
            sp.GetRequiredService<HD2Mimnt.Core.Hd2IAS.IMmdAdaptationService>(),
            sp.GetRequiredService<NotificationService>(),
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<IHd2ClMmdSourceInfoPrompt>()));
        services.AddTransient<HellForgeViewModel>();
        services.AddTransient(sp => new NotificationPanelViewModel(
            sp.GetRequiredService<NotificationService>()));
    }
}
