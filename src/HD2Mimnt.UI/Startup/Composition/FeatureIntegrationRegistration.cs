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
        services.AddSingleton<HD2Mimnt.Core.Hd2IAS.IIas2Converter,
            HD2Mimnt.Infrastructure.ModelConversion.Ias2.Ias2Converter>();
        services.AddSingleton<HD2Mimnt.Core.Hd2IAS.IIas2ConversionService>(sp =>
            new Ias2ConversionService(sp.GetRequiredService<HD2Mimnt.Core.Hd2IAS.IIas2Converter>(),
                sp.GetRequiredService<ModService>(),
                sp.GetRequiredService<ProfileService>(), sp.GetRequiredService<SettingsService>(),
                sp.GetRequiredService<TaskService>(),
                sp.GetRequiredService<IHd2ClVariantPlanner>()));
        services.AddTransient<Ias2ViewModel>();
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
