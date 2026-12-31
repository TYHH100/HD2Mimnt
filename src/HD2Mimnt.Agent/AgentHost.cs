using System.Net.Http;
using System.Text.Json;
using HD2Mimnt.Application.Cli;
using HD2Mimnt.Application.Localization;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Application.Services.AI;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.IPC;
using HD2Mimnt.Core.Interop;
using HD2Mimnt.Infrastructure.Analysis;
using HD2Mimnt.Infrastructure.Ports;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Deployment;
using HD2Mimnt.Infrastructure.Downloads;
using HD2Mimnt.Infrastructure.Interop;
using HD2Mimnt.Infrastructure.Localization;
using HD2Mimnt.Infrastructure.Migration;
using HD2Mimnt.Infrastructure.Platforms;
using HD2Mimnt.Infrastructure.Repositories;
using HD2Mimnt.Infrastructure.Scheduling;
using HD2Mimnt.Infrastructure.SoundFix;
using HD2Mimnt.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using HD2Mimnt.Core.Analysis;
using HD2Mimnt.Core.Storage;

namespace HD2Mimnt.Agent;

/// <summary>
/// Agent 服务宿主：按与 UI 相同的存储路径构建完整业务服务图（无 Avalonia/ViewModel）。
/// serve 模式常驻持有容器；run-once 模式构建后执行单条命令即退出。
/// 启动序列与 App.axaml.cs 对齐：存储迁移 → 完整性守卫 → 建库 → 部署状态收养 → 配置兜底 → 任务恢复。
/// </summary>
internal static class AgentHost
{
    private static readonly JsonSerializerOptions PacketOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>构建完整容器并完成启动序列；serve 与 run-once 共用。</summary>
    public static async Task<ServiceProvider> BuildAsync(CancellationToken cancellationToken)
    {
        var storageStore = new StorageLocationStore();
        var storageSettings = new StorageSettingsService(storageStore, new StorageMigration(storageStore));
        AgentLog.Initialize(storageSettings.Current.AppDataPath);
        // 与 UI 启动顺序一致：先完成上次提交的存储迁移，再按最终目录创建服务。
        await storageSettings.InitializeAsync(cancellationToken);
        AgentLog.Initialize(storageSettings.Current.AppDataPath);

        var services = new ServiceCollection();
        ConfigureServices(services, storageSettings);
        var provider = services.BuildServiceProvider();

        var dbContext = provider.GetRequiredService<HD2MimntDbContext>();
        // 允许完整修复；损坏时先备份再重建，避免服务期每条命令都失败。
        var health = await DatabaseIntegrityGuard.EnsureHealthyAsync(dbContext.DatabasePath,
            provider.GetService<ILogger<HD2MimntDbContext>>(), cancellationToken);
        if (health is { Repaired: true, BackupDirectory: { } backupDirectory })
            AgentLog.Write($"检测到数据库文件损坏，已自动修复（{health.Detail}）。原文件备份于：{backupDirectory}");
        await dbContext.InitializeDatabaseAsync(cancellationToken);

        var settings = provider.GetRequiredService<SettingsService>();
        // Agent 进程内执行的模组更新/自动增量部署与 Worker 一样写入 application 日志，供统一排查。
        provider.GetRequiredService<DiagnosticLogSettings>().Attach(settings);
        try
        {
            await provider.GetRequiredService<DeploymentStateMigrationService>()
                .EnsureMigratedAsync(settings.GetEffectiveGamePath(), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AgentLog.Write("部署状态迁移失败，继续使用原记录", ex);
        }

        await provider.GetRequiredService<ProfileService>().InitializeAsync(cancellationToken);

        var taskService = provider.GetRequiredService<TaskService>();
        try
        {
            await taskService.CleanupOldTasksAsync(TimeSpan.FromDays(90), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AgentLog.Write("启动清理旧任务记录失败", ex);
        }

        try
        {
            var repository = provider.GetService<IAIProviderConfigRepository>();
            if (repository is not null)
            {
                var migratedKeys = await repository.MigrateAllPlainKeysAsync(cancellationToken);
                if (migratedKeys > 0) AgentLog.Write($"已迁移 {migratedKeys} 条 AI 供应商明文密钥");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AgentLog.Write("AI 明文密钥迁移失败，将在下次启动重试", ex);
        }

        await Task.Run(() => ModImportService.CleanupStaleWorkspaces(storageSettings.Current.TempPath), cancellationToken);

        try
        {
            await taskService.RecoverInterruptedTasksAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AgentLog.Write("收尾上次中断的后台任务失败", ex);
        }

        // 与 GUI 主进程对齐：Worker 子进程写库不触发主进程事件，任务终态后刷新离线互操作快照。
        var offlineInterop = provider.GetRequiredService<OfflineInteropService>();
        taskService.TaskCompleted += (_, _) => offlineInterop.RequestRefresh();

        return provider;
    }

    private static void ConfigureServices(IServiceCollection services, StorageSettingsService storageSettings)
    {
        var locations = storageSettings.Current;
        var appDataPath = locations.AppDataPath;
        Directory.CreateDirectory(appDataPath);
        // 加载器识别配置：应用目录 Config/LoaderCatalog.json 默认 + <AppData>/loaders.json 覆盖。
        LoaderRegistry.Initialize(appDataPath);
        Directory.CreateDirectory(locations.ModsPath);
        Directory.CreateDirectory(locations.ImageCachePath);
        Directory.CreateDirectory(locations.DownloadsPath);
        Directory.CreateDirectory(locations.TempPath);
        Directory.CreateDirectory(locations.InstalledPluginsPath);

        // Core 端口 → Infrastructure 适配器（与主程序同一套实现）。
        services.AddInfrastructurePorts();
        services.AddSingleton<ArchivePasswordService>();
        services.AddSingleton<IArchiveExtractor>(sp => new PasswordAwareArchiveExtractor(
            sp.GetRequiredService<ArchivePasswordService>(),
            sp.GetRequiredService<IPasswordArchiveExtractor>()));
        services.AddSingleton(storageSettings);
        // 无控制台日志提供程序：命令结果统一走 stdout/管道，诊断走 AgentLog；
        // 业务服务日志与 UI/Worker 共用 application 日志文件，CLI 触发的更新与自动增量部署才有记录可查。
        var diagnostics = new DiagnosticLogSettings();
        services.AddSingleton(diagnostics);
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(new FileLogProvider(
                Path.Combine(appDataPath, "Logs"), "application", () => diagnostics.RetentionDays));
            builder.AddFilter((_, level) => diagnostics.IsEnabled(level));
        });

        // 基础设施层
        services.AddSingleton(sp => new HD2MimntDbContext(locations.DatabasePath));
        services.AddSingleton<ISettingsRepository>(_ => new SettingsRepository(locations.DatabasePath));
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

        // 插件安全边界：密钥守卫、AI 中介、只读数据代理、事件分发、会话授权、权限判定、违规上报、宿主管理
        services.AddSingleton<IPluginSecretGuard, PluginSecretGuard>();
        services.AddSingleton<IPluginAiBroker, PluginAiBroker>();
        services.AddSingleton<IPluginDataBroker>(sp => new PluginDataBroker(
            sp.GetRequiredService<IPluginPermissionChecker>(),
            sp.GetRequiredService<IModRepository>(),
            sp.GetRequiredService<IProfileRepository>(),
            sp.GetRequiredService<IDeploymentRepository>(),
            compatibilityStore: sp.GetService<ICompatibilityResultStore>(),
            settingsService: sp.GetService<SettingsService>(),
            logger: sp.GetService<ILogger<PluginDataBroker>>()));
        services.AddSingleton<IPluginEventDispatcher, PluginEventDispatcher>();
        services.AddSingleton<IPluginGrantSession, PluginGrantSession>();
        services.AddSingleton<IPluginPermissionChecker, PluginPermissionChecker>();
        services.AddSingleton<IPluginSecurityReporter, PluginSecurityReporter>();
        services.AddSingleton<PluginAuditContext>();
        services.AddSingleton<IPluginAuditService>(sp => new PluginAuditService(
            sp.GetRequiredService<IPluginAuditRepository>(),
            sp.GetRequiredService<IPluginSecretGuard>(),
            sp.GetService<ILogger<PluginAuditService>>()));
        services.AddSingleton<IPluginHostManager>(sp => new PluginHostManager(
            storage: storageSettings,
            logger: sp.GetService<ILogger<PluginHostManager>>(),
            aiBroker: sp.GetRequiredService<IPluginAiBroker>(),
            securityReporter: sp.GetRequiredService<IPluginSecurityReporter>(),
            secretGuard: sp.GetRequiredService<IPluginSecretGuard>(),
            loggerFactory: sp.GetService<ILoggerFactory>(),
            permissionChecker: sp.GetRequiredService<IPluginPermissionChecker>(),
            dataBroker: sp.GetRequiredService<IPluginDataBroker>(),
            auditService: sp.GetRequiredService<IPluginAuditService>(),
            auditContext: sp.GetRequiredService<PluginAuditContext>(),
            pluginRepository: sp.GetRequiredService<IPluginRepository>()));

        // 下载基础设施：专用下载客户端不共享平台 API 认证头
        services.AddKeyedSingleton<HttpClient>("downloads", (_, _) =>
        {
            // 总时长无限：慢速网络的自更新分段请求不能被 HttpClient.Timeout 掐断，
            // 超时由 HttpDownloadService 内部的响应头死线与读取空闲看门狗负责。
            var client = new HttpClient(new System.Net.Http.SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30) })
            {
                Timeout = System.Threading.Timeout.InfiniteTimeSpan
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("HD2Mimnt-ModManager");
            return client;
        });
        services.AddSingleton<DownloadSettingsService>();
        services.AddSingleton<IDownloadOptionsProvider>(sp => sp.GetRequiredService<DownloadSettingsService>());
        services.AddSingleton<IHttpDownloadService>(sp => new HttpDownloadService(
            sp.GetRequiredKeyedService<HttpClient>("downloads"),
            sp.GetRequiredService<IDownloadOptionsProvider>(), locations.DownloadsPath, locations.TempPath));
        services.AddSingleton<IDirectDownloadClientFactory>(sp => new DirectDownloadClientFactory(
            sp.GetRequiredService<IDownloadOptionsProvider>(), locations.DownloadsPath, locations.TempPath));
        services.AddSingleton(sp => new DirectDownloadService(sp.GetRequiredService<IDirectDownloadClientFactory>(),
            sp.GetRequiredService<IDownloadOptionsProvider>(), sp.GetRequiredService<SettingsService>(), locations.TempPath));

        // 外部平台：Nexus / GitHub / Ayaka
        services.AddKeyedSingleton<HttpClient>("nexus-api", (_, _) => new HttpClient());
        services.AddKeyedSingleton<HttpClient>("github-api", (_, _) => new HttpClient());
        services.AddKeyedSingleton<HttpClient>("ayaka-api", (_, _) =>
            new HttpClient(new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(30) });
        services.AddSingleton(sp => new HD2Mimnt.Infrastructure.Platforms.AyakaMods.AyakaModsPlatformAdapter(
            sp.GetRequiredKeyedService<HttpClient>("ayaka-api"), sp.GetRequiredService<IDownloadOptionsProvider>(),
            locations.DownloadsPath, locations.TempPath,
            logger: sp.GetRequiredService<ILogger<HD2Mimnt.Infrastructure.Platforms.AyakaMods.AyakaModsPlatformAdapter>>()));
        services.AddSingleton<AyakaModsAuthService>();
        services.AddSingleton(new AyakaModsOAuthOptions
        { ClientId = Environment.GetEnvironmentVariable("HD2MIMNT_AYAKA_CLIENT_ID")?.Trim() ?? "" });
        services.AddKeyedSingleton<HttpClient>("ayaka-oauth", (_, _) =>
            new HttpClient(new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(30) });
        services.AddSingleton<IAyakaModsOAuthClient>(sp => new HD2Mimnt.Infrastructure.Platforms.AyakaMods.AyakaModsOAuthClient(
            sp.GetRequiredKeyedService<HttpClient>("ayaka-oauth")));
        services.AddSingleton<AyakaModsOAuthService>();
        services.AddSingleton(sp => new NexusModsPlatformAdapter(
            sp.GetRequiredKeyedService<HttpClient>("nexus-api"),
            sp.GetRequiredService<IHttpDownloadService>(), typeof(AgentHost).Assembly.GetName().Version!.ToString(3),
            sp.GetRequiredService<ILogger<NexusModsPlatformAdapter>>()));
        services.AddSingleton(sp => new GitHubPlatformAdapter(
            sp.GetRequiredKeyedService<HttpClient>("github-api"), sp.GetRequiredService<IHttpDownloadService>()));
        services.AddSingleton<IPlatformRegistry>(sp =>
        {
            var registry = new PlatformRegistry();
            registry.RegisterPlatform(sp.GetRequiredService<NexusModsPlatformAdapter>());
            registry.RegisterPlatform(sp.GetRequiredService<GitHubPlatformAdapter>());
            registry.RegisterPlatform(sp.GetRequiredService<HD2Mimnt.Infrastructure.Platforms.AyakaMods.AyakaModsPlatformAdapter>());
            return registry;
        });
        services.AddSingleton<DownloadManagerService>();
        // 与 UI 共用同一公开配置来源：发行构建固定使用代码常量与登记回调地址。
        services.AddSingleton(NexusModsOAuthOptions.CreateApplicationDefault());
        services.AddKeyedSingleton<HttpClient>("nexus-oauth", (_, _) =>
            new HttpClient(new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(30) });
        services.AddSingleton<INexusModsOAuthClient>(sp =>
            new HD2Mimnt.Infrastructure.Platforms.NexusMods.NexusModsOAuthClient(
                sp.GetRequiredKeyedService<HttpClient>("nexus-oauth"),
                applicationVersion: typeof(AgentHost).Assembly.GetName().Version!.ToString(3)));
        services.AddSingleton<NexusModsTestService>();
        services.AddSingleton<NexusModsAuthService>(sp => sp.GetRequiredService<NexusModsTestService>());
        services.AddSingleton<ModLinkService>();
        services.AddSingleton<ModOnlineService>();
        services.AddSingleton(_ => new BrowserDownloadHandoffService(HD2Mimnt.Infrastructure.BrowserDownloadsDirectory.GetPath()));
        services.AddKeyedSingleton<HttpClient>("browse-images", (_, _) =>
        {
            var handler = new System.Net.Http.SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = System.Net.DecompressionMethods.All,
                MaxConnectionsPerServer = 8
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("HD2Mimnt-ModManager");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Application-Name", "HD2Mimnt");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Application-Version", typeof(AgentHost).Assembly.GetName().Version!.ToString(3));
            return client;
        });
        var browseImageCachePath = Path.Combine(locations.ImageCachePath, "browse");
        services.AddSingleton(sp => new ModBrowseService(sp.GetRequiredService<IPlatformRegistry>(),
            sp.GetRequiredService<DownloadManagerService>(), sp.GetRequiredKeyedService<HttpClient>("browse-images"),
            locations.TempPath, browseImageCachePath));
        services.AddSingleton<ModCreationService>();

        // 应用层业务服务
        services.AddSingleton(sp => new ModService(
            sp.GetRequiredService<IModRepository>(),
            locations.ModsPath,
            sp.GetRequiredService<IArchiveExtractor>(),
            sp.GetService<ILogger<ModService>>(),
            sp.GetRequiredService<DeploymentService>(), locations.TempPath,
            sp.GetRequiredService<SettingsService>(), sp.GetRequiredService<ProfileService>(),
            sp.GetRequiredService<IPluginEventDispatcher>()));
        services.AddSingleton(sp => new ProfileService(
            sp.GetRequiredService<IProfileRepository>(),
            sp.GetRequiredService<IModRepository>(),
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<IDeploymentRepository>()));

        services.AddSingleton(sp => new SettingsService(
            sp.GetRequiredService<ISettingsRepository>(),
            appDataPath,
            sp.GetService<ILogger<SettingsService>>()));

        // 外部管理器迁移：读取器只读源数据，实际复制和落库由 Application 服务完成。
        services.AddSingleton<IExternalManagerReader, Helldivers2ModManagerReader>();
        services.AddSingleton<IExternalManagerReader, EchelonReader>();
        services.AddSingleton<IExternalManagerReader, Hd2ArsenalReader>();
        services.AddSingleton<IExternalManagerWriter, Helldivers2ModManagerWriter>();
        services.AddSingleton<IExternalManagerWriter, EchelonWriter>();
        services.AddSingleton<IExternalManagerWriter, Hd2ArsenalWriter>();
        services.AddSingleton<ExternalManagerExportService>();
        services.AddSingleton(sp => new ExternalManagerMigrationService(
            sp.GetServices<IExternalManagerReader>(),
            sp.GetRequiredService<ModService>(),
            sp.GetRequiredService<ProfileService>(),
            sp.GetRequiredService<SettingsService>(),
            sp.GetService<ILogger<ExternalManagerMigrationService>>()));

        services.AddSingleton<ConflictDetectionService>();
        services.AddSingleton<ModGpuUsageService>();
        services.AddSingleton<IModCompatibilityAnalyzer, ModCompatibilityAnalyzer>();
        services.AddSingleton<ICompatibilityResultStore, CompatibilityResultRepository>();
        services.AddKeyedSingleton<HttpClient>("compatibility-names", (_, _) => new HttpClient
        { Timeout = TimeSpan.FromSeconds(15) });
        services.AddSingleton<ICompatibilityResourceNames>(sp => new CompatibilityResourceNameProvider(
            sp.GetRequiredKeyedService<HttpClient>("compatibility-names"), locations.TempPath));
        services.AddSingleton<IGameUnitReferenceReader>(_ => new GameUnitReferenceReader(locations.CachePath));
        services.AddSingleton<IGameSoundBankReader>(sp => (GameUnitReferenceReader)sp.GetRequiredService<IGameUnitReferenceReader>());
        services.AddSingleton<SoundFixInspector>();
        services.AddSingleton<ISoundFixInspector>(sp => sp.GetRequiredService<SoundFixInspector>());
        services.AddSingleton(sp => new SoundFixService(sp.GetRequiredService<IModRepository>(), sp.GetRequiredService<ModService>(),
            sp.GetRequiredService<ISoundFixInspector>(), sp.GetRequiredService<ISoundFixBackupStore>(),
            sp.GetRequiredService<SettingsService>(), Path.Combine(appDataPath, "SoundFixBackups")));
        services.AddSingleton<ModCompatibilityService>();
        services.AddSingleton<ILuaExtractionStore, LuaExtractionRepository>();
        services.AddSingleton<LuaExtractionService>();

        services.AddSingleton<IExternalToolService>(sp => new ExternalToolService(
            sp.GetRequiredService<IExternalToolRepository>(),
            sp.GetRequiredService<ILogger<ExternalToolService>>()));
        services.AddSingleton<IPluginService>(sp => new PluginService(
            sp.GetRequiredService<IPluginRepository>(),
            sp.GetRequiredService<IPluginPermissionRepository>(),
            sp.GetRequiredService<IPluginExecutionRepository>(),
            sp.GetRequiredService<IPluginHostManager>(),
            permissionChecker: sp.GetRequiredService<IPluginPermissionChecker>(),
            installedPluginsPath: locations.InstalledPluginsPath,
            auditService: sp.GetRequiredService<IPluginAuditService>(),
            auditContext: sp.GetRequiredService<PluginAuditContext>(),
            archiveExtractor: sp.GetRequiredService<IArchiveExtractor>(),
            tempDirectory: locations.TempPath));

        services.AddSingleton(sp => new SearchService(
            sp.GetRequiredService<IModRepository>(),
            sp.GetService<ILogger<SearchService>>()));

        // 任务中心与 Worker 进程宿主：重 IO 任务与 GUI 同链路（HD2Mimnt.Worker 独立进程）。
        services.AddSingleton<IWorkerHostManager>(sp => new WorkerHostManager(
            sp.GetService<ILogger<WorkerHostManager>>()));
        services.AddSingleton(sp =>
        {
            var taskService = new TaskService(
                sp.GetRequiredService<ITaskRepository>(),
                sp,
                sp.GetRequiredService<IWorkerHostManager>(),
                sp.GetService<ILogger<TaskService>>());
            taskService.RegisterProcessWorker("Validation");
            taskService.RegisterProcessWorker("Deployment");
            taskService.RegisterProcessWorker("Cleanup");
            taskService.RegisterProcessWorker("HellForgeSync");
            taskService.RegisterProcessWorker("Import");
            return taskService;
        });

        services.AddSingleton<IDeploymentRepository, DeploymentRepository>();
        services.AddSingleton<DeploymentStateMigrationService>();
        services.AddSingleton<IDeploymentStateMigration>(sp => sp.GetRequiredService<DeploymentStateMigrationService>());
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

        services.AddSingleton(sp => new BackupService(
            appDataPath,
            sp.GetRequiredService<HD2MimntDbContext>(),
            sp.GetRequiredService<SettingsService>()));
        services.AddSingleton<IOfflineInteropSource>(_ => new OfflineInteropSnapshotReader(locations.DatabasePath));
        services.AddSingleton(_ => new OfflineInteropPublisher(storageSettings.BootstrapPath));
        services.AddSingleton<IOfflineInteropPublisher>(sp => sp.GetRequiredService<OfflineInteropPublisher>());
        services.AddSingleton<OfflineInteropService>();

        services.AddSingleton(sp => new GameDetectionService(
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<HellForgeSessionService>(),
            sp.GetService<ILogger<GameDetectionService>>()));
        services.AddSingleton(sp => new HellForgeService(
            sp.GetRequiredService<SettingsService>(),
            sp.GetService<ILogger<HellForgeService>>()));
        services.AddSingleton(sp => new HellForgeSessionService(
            sp.GetRequiredService<HellForgeService>(),
            sp.GetService<ILogger<HellForgeSessionService>>()));

        // CPU 调度：CLI 与 GUI 共用同一套服务图，命令与界面读取同一份状态。
        // 非 Windows 平台使用“不支持”拓扑提供器，避免调用 Win32 原生接口。
        services.AddSingleton<ICpuTopologyProvider>(_ => OperatingSystem.IsWindows()
            ? new Win32CpuTopologyProvider()
            : new UnsupportedCpuTopologyProvider());
        services.AddSingleton<IProcessSchedulingNativeApi, Win32ProcessSchedulingNativeApi>();
        services.AddSingleton<IProcessSchedulingController>(sp => new Win32ProcessSchedulingController(
            sp.GetRequiredService<IProcessSchedulingNativeApi>()));
        services.AddSingleton<IGameProcessLocator>(_ => OperatingSystem.IsWindows()
            ? new GameProcessLocator()
            : new HD2Mimnt.Infrastructure.Scheduling.ProtonGameProcessLocator());
        services.AddSingleton<IGameCpuSchedulingService>(sp => new GameCpuSchedulingService(
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<ICpuTopologyProvider>(),
            sp.GetRequiredService<IProcessSchedulingController>(),
            sp.GetRequiredService<IGameProcessLocator>(),
            sp.GetService<ILogger<GameCpuSchedulingService>>()));
        services.AddSingleton(sp => new HellForgeModSyncService(
            sp.GetRequiredService<HellForgeService>(),
            sp.GetRequiredService<IProfileRepository>(),
            sp.GetRequiredService<IModRepository>(),
            sp.GetRequiredService<SettingsService>(),
            sp.GetServices<IDeploymentMethod>(),
            Path.Combine(appDataPath, "hellforge-sync.json"),
            sp.GetService<ILogger<HellForgeModSyncService>>(),
            Path.Combine(locations.CachePath, "HellForgeSync")));

        // NotificationService 无 UI 依赖（纯事件）；Agent 无订阅者，等价静音。
        services.AddSingleton<NotificationService>();

        services.AddSingleton<ISystemLanguageProvider, SystemLanguageProvider>();
        services.AddSingleton<TranslationCatalog>();
        services.AddSingleton<LocalizationService>();
        services.AddSingleton<ILocalizationService>(sp => sp.GetRequiredService<LocalizationService>());
        services.AddSingleton<OptionTranslationService>();

        // 应用自更新。
        services.AddKeyedSingleton<HttpClient>("app-update", (_, _) => new HttpClient());
        services.AddSingleton<IAppUpdateService>(sp =>
            new AppUpdateService(
                new HD2Mimnt.Infrastructure.Updates.GitHubAppUpdateClient(
                    sp.GetRequiredKeyedService<HttpClient>("app-update")),
                sp.GetRequiredService<IHttpDownloadService>(),
                sp.GetRequiredService<StorageSettingsService>(),
                logger: sp.GetRequiredService<ILogger<AppUpdateService>>(),
                fallbackReleaseClient: new HD2Mimnt.Infrastructure.Updates.CodebergAppUpdateClient(
                    sp.GetRequiredKeyedService<HttpClient>("app-update")),
                settings: sp.GetRequiredService<SettingsService>(),
                downloadOptionsProvider: sp.GetRequiredService<IDownloadOptionsProvider>()));
    }

    /// <summary>run-once：在容器内执行单条命令并返回退出码；进度直接写入控制台输出。</summary>
    public static async Task<int> RunOnceAsync(IReadOnlyList<string> tokens, bool json, bool yes, bool stream, bool async, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        await using var provider = await BuildAsync(cancellationToken);
        var session = new CliCommandSession { Progress = new ConsoleProgressReporter(json, stream) };
        var response = await CliCommandCatalog.Build()
            .DispatchAsync(tokens, provider, json, yes, cancellationToken, session, async).ConfigureAwait(false);
        return Print(json, response);
    }

    private static int Print(bool json, CliCommandResponse response)
    {
        if (json)
        {
            var payload = JsonSerializer.Serialize(new CliPipeResult(response.ExitCode, response.Message, response.Data, response.RequiresYes), PacketOptions);
            Console.WriteLine(payload);
        }
        else
        {
            if (response.ExitCode == 2) Console.Error.WriteLine(response.Message);
            else Console.WriteLine(response.Message);
        }
        return response.ExitCode;
    }

    /// <summary>run-once 的进度直接写控制台：JSON+stream 走 stdout（NDJSON），其余写 stderr 不污染管道消费。</summary>
    private sealed class ConsoleProgressReporter(bool json, bool stream) : IProgress<CliProgressEvent>
    {
        public void Report(CliProgressEvent value)
        {
            if (!stream) return;
            if (json)
            {
                Console.WriteLine(JsonSerializer.Serialize(new CliPipeProgress(value.Stage, value.Percent, value.Current, value.Message ?? ""), PacketOptions));
            }
            else
            {
                Console.Error.WriteLine($"[{value.Stage}]{(value.Percent is { } p ? $" {p:P0}" : "")} {value.Current ?? value.Message}");
            }
        }
    }
}
