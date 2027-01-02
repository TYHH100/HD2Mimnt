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

internal static class PreviewRegistration
{
    public static void AddPreview(this IServiceCollection services, AppComposition composition)
    {
        services.AddSingleton<ModCompatibilityViewModel>();
        // 预览解析/解码/音频播放都放到独立 Worker 进程：关闭预览即终止进程，内存立即归还。
        services.AddSingleton<PreviewWorkerSession>();
        services.AddSingleton<IPreviewWorkerSession>(sp =>
            sp.GetRequiredService<PreviewWorkerSession>());
        services.AddSingleton<IModelPreviewReader>(sp =>
            new RemoteModelPreviewReader(sp.GetRequiredService<PreviewWorkerSession>()));
        services.AddSingleton<ModelPreviewService>();
        // 插件提供的预览材质着色器桥接：未安装对应插件时直接返回空扩展，不产生额外开销。
        services.AddSingleton<ModelPreviewMaterialShaderPlugin>();
        services.AddSingleton<ModelPreviewViewModel>();

        services.AddSingleton<IAudioPreviewReader>(sp =>
            new RemoteAudioPreviewReader(sp.GetRequiredService<PreviewWorkerSession>()));
        services.AddSingleton<IAudioPlaybackEngine>(sp =>
            new RemoteAudioPlaybackEngine(sp.GetRequiredService<PreviewWorkerSession>()));
        services.AddSingleton<HD2Mimnt.Infrastructure.AudioPreview.GameAudioBaselineProvider>();
        services.AddSingleton<IGameAudioBaselineProvider>(sp => sp.GetRequiredService<HD2Mimnt.Infrastructure.AudioPreview.GameAudioBaselineProvider>());
        services.AddSingleton<AudioPreviewService>();
        services.AddSingleton<AudioPreviewViewModel>();
    }
}
