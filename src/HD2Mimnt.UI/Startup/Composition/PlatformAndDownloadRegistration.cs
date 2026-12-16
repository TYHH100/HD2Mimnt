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

internal static class PlatformAndDownloadRegistration
{
    public static void AddPlatformsAndDownloads(this IServiceCollection services, AppComposition composition)
    {
        var storageLocations = composition.Locations;
        var imageCachePath = composition.ImageCachePath;
        // 图片服务
        services.AddSingleton<IImageCacheService>(sp =>
            new ImageCacheService(imageCachePath, memoryCacheSize: 100));

        // Dedicated archive client: do not share platform API authentication headers.
        services.AddKeyedSingleton<System.Net.Http.HttpClient>("downloads", (_, _) =>
        {
            // HttpClient.Timeout 是“整个响应周期”的总上限（含流式读取响应体），
            // 默认 100 秒会让慢速网络的自更新分段请求必然超时：改为无限总时长，
            // 由 HttpDownloadService 内部的响应头死线与读取空闲看门狗负责超时。
            var client = new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(30)
            })
            { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("HD2Mimnt-ModManager");
            return client;
        });
        services.AddSingleton<IHttpDownloadService>(sp => new HttpDownloadService(
            sp.GetRequiredKeyedService<System.Net.Http.HttpClient>("downloads"),
            sp.GetRequiredService<IDownloadOptionsProvider>(), storageLocations.DownloadsPath, storageLocations.TempPath));
        services.AddSingleton<DownloadSettingsService>();
        services.AddSingleton<IDownloadOptionsProvider>(sp => sp.GetRequiredService<DownloadSettingsService>());
        services.AddSingleton<IDirectDownloadClientFactory>(sp => new DirectDownloadClientFactory(
            sp.GetRequiredService<IDownloadOptionsProvider>(), storageLocations.DownloadsPath, storageLocations.TempPath));
        services.AddSingleton(sp => new DirectDownloadService(sp.GetRequiredService<IDirectDownloadClientFactory>(),
            sp.GetRequiredService<IDownloadOptionsProvider>(), sp.GetRequiredService<SettingsService>(), storageLocations.TempPath));
        services.AddTransient<DirectDownloadViewModel>();
        services.AddKeyedSingleton<System.Net.Http.HttpClient>("nexus-api", (_, _) => new System.Net.Http.HttpClient());
        services.AddKeyedSingleton<System.Net.Http.HttpClient>("github-api", (_, _) => new System.Net.Http.HttpClient());
        services.AddKeyedSingleton<System.Net.Http.HttpClient>("ayaka-api", (_, _) =>
            new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(30) });
        services.AddSingleton(sp => new HD2Mimnt.Infrastructure.Platforms.AyakaMods.AyakaModsPlatformAdapter(
            sp.GetRequiredKeyedService<System.Net.Http.HttpClient>("ayaka-api"), sp.GetRequiredService<IDownloadOptionsProvider>(),
            storageLocations.DownloadsPath, storageLocations.TempPath,
            logger: sp.GetRequiredService<ILogger<HD2Mimnt.Infrastructure.Platforms.AyakaMods.AyakaModsPlatformAdapter>>()));
        services.AddSingleton<AyakaModsAuthService>();
        services.AddSingleton(new AyakaModsOAuthOptions
        { ClientId = Environment.GetEnvironmentVariable("HD2MIMNT_AYAKA_CLIENT_ID")?.Trim() ?? "" });
        services.AddKeyedSingleton<System.Net.Http.HttpClient>("ayaka-oauth", (_, _) =>
            new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(30) });
        services.AddSingleton<IAyakaModsOAuthClient>(sp => new HD2Mimnt.Infrastructure.Platforms.AyakaMods.AyakaModsOAuthClient(
            sp.GetRequiredKeyedService<System.Net.Http.HttpClient>("ayaka-oauth")));
        services.AddSingleton<AyakaModsOAuthService>();
        services.AddSingleton<AyakaModsAccountViewModel>();
        services.AddSingleton(sp => new NexusModsPlatformAdapter(
            sp.GetRequiredKeyedService<System.Net.Http.HttpClient>("nexus-api"),
            sp.GetRequiredService<IHttpDownloadService>(), typeof(App).Assembly.GetName().Version!.ToString(3),
            sp.GetRequiredService<ILogger<NexusModsPlatformAdapter>>()));
        services.AddSingleton(sp => new GitHubPlatformAdapter(
            sp.GetRequiredKeyedService<System.Net.Http.HttpClient>("github-api"), sp.GetRequiredService<IHttpDownloadService>()));
        services.AddSingleton<IPlatformRegistry>(sp =>
        {
            var registry = new PlatformRegistry();
            registry.RegisterPlatform(sp.GetRequiredService<NexusModsPlatformAdapter>());
            registry.RegisterPlatform(sp.GetRequiredService<GitHubPlatformAdapter>());
            registry.RegisterPlatform(sp.GetRequiredService<HD2Mimnt.Infrastructure.Platforms.AyakaMods.AyakaModsPlatformAdapter>());
            return registry;
        });
        services.AddSingleton<DownloadManagerService>();
        services.AddSingleton(NexusModsOAuthConfiguration.Create());
        services.AddKeyedSingleton<System.Net.Http.HttpClient>("nexus-oauth", (_, _) =>
            new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(30) });
        services.AddSingleton<INexusModsOAuthClient>(sp =>
            new HD2Mimnt.Infrastructure.Platforms.NexusMods.NexusModsOAuthClient(
                sp.GetRequiredKeyedService<System.Net.Http.HttpClient>("nexus-oauth"),
                applicationVersion: typeof(App).Assembly.GetName().Version!.ToString(3)));
        services.AddSingleton<NexusModsTestService>();
        services.AddSingleton<NexusModsAuthService>(sp => sp.GetRequiredService<NexusModsTestService>());
        services.AddTransient<NexusModsAccountViewModel>();
        services.AddSingleton<ModLinkService>();
        services.AddSingleton<ModOnlineService>();
        services.AddSingleton(_ => new BrowserDownloadHandoffService(HD2Mimnt.Infrastructure.BrowserDownloadsDirectory.GetPath()));
        services.AddKeyedSingleton<System.Net.Http.HttpClient>("browse-images", (_, _) =>
        {
            var handler = new System.Net.Http.SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = System.Net.DecompressionMethods.All,
                MaxConnectionsPerServer = 8
            };
            var client = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("HD2Mimnt-ModManager");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Application-Name", "HD2Mimnt");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Application-Version", typeof(App).Assembly.GetName().Version!.ToString(3));
            return client;
        });
        var browseImageCachePath = Path.Combine(imageCachePath, "browse");
        services.AddSingleton(sp => new ModBrowseService(sp.GetRequiredService<IPlatformRegistry>(),
            sp.GetRequiredService<DownloadManagerService>(), sp.GetRequiredKeyedService<System.Net.Http.HttpClient>("browse-images"),
            storageLocations.TempPath, browseImageCachePath));
        services.AddTransient<BrowseModsViewModel>();
        services.AddSingleton<ModCreationService>();
        services.AddTransient<ModCreationViewModel>();
        services.AddSingleton<IWebsiteDownloadLauncher, WebsiteDownloadLauncher>();
        services.AddSingleton<IBrowserLauncher, SystemBrowserLauncher>();
    }
}
