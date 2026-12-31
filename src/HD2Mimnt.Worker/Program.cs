using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Analysis;
using HD2Mimnt.Core.Platforms;
using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.Core.AudioPreview;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Infrastructure.Analysis;
using HD2Mimnt.Infrastructure.Ports;
using HD2Mimnt.Infrastructure.AudioPreview;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Deployment;
using HD2Mimnt.Infrastructure.ModelPreview;
using HD2Mimnt.Infrastructure.Repositories;
using HD2Mimnt.Core.Storage;
using HD2Mimnt.Infrastructure.Storage;
using HD2Mimnt.Infrastructure.Workflows;
using HD2Mimnt.Worker;
using HD2Mimnt.Infrastructure.Migration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>
/// Worker 进程入口：在独立进程执行后台任务，崩溃或被强杀不影响主程序 UI。
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Guid taskId = Guid.Empty;
        string pipeName = string.Empty;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--task-id" && i + 1 < args.Length)
            {
                Guid.TryParse(args[i + 1], out taskId);
            }
            else if (args[i] == "--pipe-name" && i + 1 < args.Length)
            {
                pipeName = args[i + 1];
            }
        }

        if (taskId == Guid.Empty || string.IsNullOrEmpty(pipeName))
        {
            Console.Error.WriteLine($"Usage: {ExecutablePathResolver.ExecutableName("HD2Mimnt.Worker")} --task-id <guid> --pipe-name <name>");
            return 1;
        }

        using var host = new WorkerHost(taskId, pipeName);
        try
        {
            await host.ConnectAsync(timeoutMilliseconds: 5000);
            var command = await host.ReceiveCommandAsync();
            if (command == null)
            {
                await host.SendErrorAsync(new InvalidOperationException("Failed to receive execute command"));
                return 1;
            }

            var services = new ServiceCollection();
            ConfigureServices(services);
            await using var serviceProvider = services.BuildServiceProvider();
            var dbContext = serviceProvider.GetRequiredService<HD2MimntDbContext>();
            // 主程序可能正在使用同一个数据库，子进程只检测不替换文件；损坏时让任务失败并由主程序下次启动修复。
            await DatabaseIntegrityGuard.EnsureHealthyAsync(dbContext.DatabasePath,
                serviceProvider.GetService<ILogger<HD2MimntDbContext>>(), allowRepair: false);
            await dbContext.InitializeDatabaseAsync();

            // 库就绪后再读用户的诊断日志级别；此前的启动日志按默认级别落盘。
            var diagnostics = serviceProvider.GetRequiredService<DiagnosticLogSettings>();
            diagnostics.Attach(serviceProvider.GetRequiredService<SettingsService>());
            using var logScope = serviceProvider.GetRequiredService<ILoggerFactory>()
                .CreateLogger("Worker")
                .BeginScope(new Dictionary<string, object?>
                {
                    ["taskId"] = taskId,
                    ["workerType"] = command.WorkerType
                });

            // 预览是长连接会话：由 PreviewWorkerTask 独占读取后续消息，不能再启动取消监听。
            if (command.WorkerType == "Preview")
            {
                await new PreviewWorkerTask(serviceProvider).ExecuteAsync(host, host.CancellationRequested);
                return 0;
            }

            await PrepareStorageStateAsync(command.WorkerType, serviceProvider);

            var watch = host.WatchForCancellationAsync();
            var task = WorkerFactory.Create(command.WorkerType, serviceProvider);
            try
            {
                await task.ExecuteAsync(host, command, host.CancellationRequested);
            }
            catch (OperationCanceledException) when (host.CancellationRequested.IsCancellationRequested)
            {
                await host.SendCancelledAsync();
            }
            await watch;
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Worker process failed: {ex}");
            try
            {
                if (host.CancellationRequested.IsCancellationRequested)
                    await host.SendCancelledAsync();
                else
                    await host.SendErrorAsync(ex);
            }
            catch
            {
                // 管道已断开（主程序退出或强杀），无需回执
            }
            return 1;
        }
    }

    /// <summary>
    /// 部署/清理/导入依赖设置缓存、配置初始化和部署状态迁移，启动顺序与 CLI headless 一致；
    /// 纯校验任务不需要这些写入，避免无谓修改数据库。
    /// </summary>
    private static async Task PrepareStorageStateAsync(string workerType, IServiceProvider services)
    {
        if (workerType is not ("Deployment" or "Cleanup" or "Import" or "HellForgeSync")) return;

        // 只有部署/清理需要把旧会话记录迁移成当前安装状态；导入不读部署表，跳过整库迁移。
        if (workerType is "Deployment" or "Cleanup")
        {
            var settings = services.GetRequiredService<SettingsService>();
            await services.GetRequiredService<DeploymentStateMigrationService>()
                .EnsureMigratedAsync(settings.GetEffectiveGamePath(), CancellationToken.None);
        }
        await services.GetRequiredService<ProfileService>().InitializeAsync(CancellationToken.None);
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        // 与主程序读同一份定位文件（HD2MIMNT_DATA_PATH 由主进程环境继承），
        // 保证隔离测试与存储搬迁后 Worker 打开的是同一个数据库。
        var storageStore = new StorageLocationStore();
        var storage = new StorageSettingsService(storageStore, new StorageMigration(storageStore));
        var locations = storage.Current;
        Directory.CreateDirectory(locations.AppDataPath);
        Directory.CreateDirectory(locations.ModsPath);
        Directory.CreateDirectory(locations.CachePath);
        Directory.CreateDirectory(locations.TempPath);
        Directory.CreateDirectory(locations.ImageCachePath);
        Directory.CreateDirectory(locations.DownloadsPath);
        // 与 UI/CLI 一致：用户覆盖的加载器目录也要在子进程生效，否则导入识别和部署排序会用默认目录。
        LoaderRegistry.Initialize(locations.AppDataPath);

        // 部署/清理/导入都在 Worker 执行：必须写入与 UI 相同的 application 日志文件，
        // 否则 DeploymentService/ModService 的日志在独立进程里没有 Provider 而被直接丢弃。
        var diagnostics = new DiagnosticLogSettings();
        services.AddSingleton(diagnostics);
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(new FileLogProvider(
                Path.Combine(locations.AppDataPath, "Logs"), "application", () => diagnostics.RetentionDays));
            builder.AddFilter((_, level) => diagnostics.IsEnabled(level));
        });

        // Core 端口 → Infrastructure 适配器（与主程序同一套实现）。
        services.AddInfrastructurePorts();
        services.AddSingleton<ArchivePasswordService>();
        services.AddSingleton<IArchiveExtractor>(sp => new PasswordAwareArchiveExtractor(
            sp.GetRequiredService<ArchivePasswordService>(),
            sp.GetRequiredService<IPasswordArchiveExtractor>()));
        services.AddSingleton(storage);
        services.AddSingleton(new HD2MimntDbContext(locations.DatabasePath));
        services.AddSingleton<ISettingsRepository>(_ => new SettingsRepository(locations.DatabasePath));
        services.AddSingleton<IModRepository, ModRepository>();
        services.AddSingleton<IProfileRepository, ProfileRepository>();
        services.AddSingleton<IDeploymentRepository, DeploymentRepository>();

        services.AddSingleton(sp => new SettingsService(
            sp.GetRequiredService<ISettingsRepository>(), locations.AppDataPath, sp.GetService<ILogger<SettingsService>>()));
        services.AddSingleton(sp => new ProfileService(
            sp.GetRequiredService<IProfileRepository>(),
            sp.GetRequiredService<IModRepository>(),
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<IDeploymentRepository>()));
        services.AddSingleton(sp => new HellForgeService(
            sp.GetRequiredService<SettingsService>(),
            sp.GetService<ILogger<HellForgeService>>()));
        services.AddSingleton(sp => new HellForgeModSyncService(
            sp.GetRequiredService<HellForgeService>(),
            sp.GetRequiredService<IProfileRepository>(),
            sp.GetRequiredService<IModRepository>(),
            sp.GetRequiredService<SettingsService>(),
            sp.GetServices<IDeploymentMethod>(),
            Path.Combine(locations.AppDataPath, "hellforge-sync.json"),
            sp.GetService<ILogger<HellForgeModSyncService>>(),
            Path.Combine(locations.CachePath, "HellForgeSync")));
        services.AddSingleton(sp => new DeploymentStateMigrationService(
            sp.GetRequiredService<HD2MimntDbContext>(), sp.GetService<ILogger<DeploymentStateMigrationService>>()));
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
            sp.GetRequiredService<DeploymentStateMigrationService>()));

        services.AddSingleton(sp => new ModService(
            sp.GetRequiredService<IModRepository>(),
            locations.ModsPath,
            sp.GetRequiredService<IArchiveExtractor>(),
            sp.GetService<ILogger<ModService>>(),
            sp.GetRequiredService<DeploymentService>(),
            locations.TempPath,
            sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<ProfileService>()));

        services.AddSingleton<IWorkflowRegistry>(_ =>
        {
            var registry = new WorkflowRegistry();
            registry.RegisterWorkflow(new V1Workflow());
            registry.RegisterWorkflow(new LegacyWorkflow());
            registry.RegisterWorkflow(new IntegratedArmorWorkflow());
            return registry;
        });

        // 预览会话所需的读取器/播放引擎只在 Worker 进程里实例化；UI 通过 IPC 使用它们，
        // 关闭预览时整个进程被终止，解析缓冲、解码像素和音频缓存随之释放。
        services.AddSingleton<IGameUnitReferenceReader>(_ => new GameUnitReferenceReader(locations.CachePath));
        services.AddSingleton<IGameSoundBankReader>(sp =>
            (GameUnitReferenceReader)sp.GetRequiredService<IGameUnitReferenceReader>());
        // 护甲套装索引与名称表均在运行时联网获取并缓存到本地，不内嵌进程序集。
        services.AddKeyedSingleton<System.Net.Http.HttpClient>("preview-metadata", (_, _) =>
            new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) });
        services.AddSingleton<ICompatibilityResourceNames>(sp => new CompatibilityResourceNameProvider(
            sp.GetRequiredKeyedService<System.Net.Http.HttpClient>("preview-metadata"), locations.CachePath));
        services.AddSingleton<IArmorSetIndexProvider>(sp => new ArmorSetIndexProvider(
            sp.GetRequiredKeyedService<System.Net.Http.HttpClient>("preview-metadata"), locations.CachePath));
        // 模型预览读取器注入游戏参考读取器，纯贴图/材质模组据此在预览时补入官方 Unit。
        services.AddSingleton<IModelPreviewReader>(sp =>
            new PatchResourceInspectionService(sp.GetRequiredService<IGameUnitReferenceReader>()));
        services.AddSingleton<GameAudioBaselineProvider>();
        services.AddSingleton<IGameAudioBaselineProvider>(sp => sp.GetRequiredService<GameAudioBaselineProvider>());
        services.AddSingleton<IAudioPreviewReader, AudioBankInspectionService>();
        services.AddSingleton<IAudioPlaybackEngine, AudioPlaybackEngine>();
    }
}
