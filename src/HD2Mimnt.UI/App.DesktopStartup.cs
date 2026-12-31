using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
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
using HD2Mimnt.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace HD2Mimnt.UI;

public partial class App
{
    private async Task InitializeDesktopAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        using var cancellation = new CancellationTokenSource();
        var running = true;
        StorageStartupWindow? startup = null;

        void ShowStorageStartupWindow()
        {
            startup = new StorageStartupWindow();
            desktop.MainWindow = startup;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            startup.CancelRequested += (_, _) =>
            {
                if (running) cancellation.Cancel();
                else { startup.Close(); desktop.Shutdown(1); }
            };
            startup.Closing += (_, e) =>
            {
                if (!running) return;
                e.Cancel = true;
                cancellation.Cancel();
            };
            desktop.ShutdownRequested += (_, e) =>
            {
                if (!running) return;
                e.Cancel = true;
                cancellation.Cancel();
            };
            startup.Closed += (_, _) =>
            {
                if (!running && desktop.MainWindow == startup) desktop.Shutdown(1);
            };
            startup.Show();
        }

        try
        {
            // UI 启动早期先让 CLI 的 Agent 守护进程退出，避免与 UI 并发写 SQLite 或产生内存状态分歧。
            await AgentHandoff.RequestAgentExitAsync();

            var storageStore = new StorageLocationStore();
            _startupStorage = new StorageSettingsService(storageStore, new StorageMigration(storageStore));
            if (_startupStorage.HasPendingMigration) ShowStorageStartupWindow();
            await _startupStorage.InitializeAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            // 设置依赖注入
            var hostBuilder = Host.CreateDefaultBuilder();
            hostBuilder.ConfigureServices((context, services) => ConfigureServices(services));
            var host = hostBuilder.Build();
            ServiceProvider = host.Services;
            _runtimeMetricsWriter = RuntimeMetricsWriter.StartFromEnvironment();
            desktop.ShutdownRequested += (_, _) => _runtimeMetricsWriter?.Dispose();

            // 设置 Program.AppHost
            Program.SetAppHost(host);
            CrashGuard.AttachLogging(host.Services);

            // 每次启动写一条会话横幅：日志里能明确切分本次运行与上次运行，
            // 版本/级别/系统走作用域字段，不占用正文。
            var startupLogger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("App");
            using (startupLogger.BeginScope(new Dictionary<string, object?>
                   {
                       ["version"] = HD2Mimnt.Core.AppInfo.Version,
                       ["level"] = host.Services.GetRequiredService<DiagnosticLogSettings>().MinimumLevel,
                       ["os"] = Environment.OSVersion.Version.ToString()
                   }))
            {
                startupLogger.LogInformation("===== 会话开始 =====");
            }

            // 启动期能力探测：Linux 上 bwrap、字体与 7z 的就绪状态直接落日志，便于验收与排障，不影响启动。
            try
            {
                var capabilities = RuntimeCapabilityProbe.Capture(new PluginSandbox(), AppContext.BaseDirectory);
                startupLogger.LogInformation("运行环境能力探测：{Capabilities}",
                    RuntimeCapabilityProbe.Format(capabilities));
            }
            catch (Exception probeError)
            {
                startupLogger.LogWarning(probeError, "运行环境能力探测失败");
            }

            // 版本一致性自检：更新可能只覆盖了部分文件（Worker/Agent 等子进程锁定 exe 被跳过），
            // 留下新旧混杂的安装目录，表现为部署等后台任务报 Method not found。
            // 启动时明确告警并落日志，避免用户面对难懂的运行期异常。
            try
            {
                CheckAssemblyVersionConsistency(startupLogger);
            }
            catch (Exception versionCheckError)
            {
                startupLogger.LogWarning(versionCheckError, "版本一致性自检失败");
            }

            // 完整性自检必须先于任何读库服务（SettingsService、本地化）构造：
            // 损坏时备份现场并尝试重建，否则后续每条读写都会以 SQLite Error 11 失败。
            var dbContext = ServiceProvider.GetRequiredService<HD2MimntDbContext>();
            var health = await DatabaseIntegrityGuard.EnsureHealthyAsync(dbContext.DatabasePath,
                ServiceProvider.GetService<ILogger<HD2MimntDbContext>>(), cancellation.Token);
            if (health is { Repaired: true, BackupDirectory: { } backupDirectory })
                ServiceProvider.GetRequiredService<NotificationService>().ShowWarning(
                    $"检测到数据库文件损坏，已自动修复（{health.Detail}）。原文件备份于：{backupDirectory}",
                    "数据库修复");

            desktop.ShutdownRequested += (_, _) =>
                host.Services.GetService<ILoggerFactory>()?.CreateLogger("App")
                    .LogInformation("===== 会话结束 =====");

            // 保留天数变更后立刻清理，不必等下一次启动或跨天切换。
            host.Services.GetRequiredService<SettingsService>().SettingChanged += (_, e) =>
            {
                if (e.Key != DiagnosticLogSettings.RetentionKey) return;
                host.Services.GetService<IFileLogService>()?.TrimExpired();
            };

            // 在 ViewModel/窗口构造前应用保存的语言，自动模式持续跟随系统。
            var localization = ServiceProvider.GetRequiredService<LocalizationService>();
            ServiceProvider.GetRequiredService<UiLocalization>();
            localization.StartMonitoring();
            desktop.Exit += (_, _) => localization.Dispose();

            // CPU 调度观察器只依赖 Application 服务；启动失败不影响主界面。
            var cpuScheduling = ServiceProvider.GetRequiredService<IGameCpuSchedulingService>();
            cpuScheduling.Start();
            desktop.ShutdownRequested += (_, _) =>
            {
                try { cpuScheduling.StopAsync().Wait(TimeSpan.FromSeconds(2)); }
                catch (Exception ex)
                {
                    ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger("CpuScheduling")
                        .LogWarning(ex, "CPU 调度停止时恢复原始设置失败");
                }
            };

            // 初始化数据库与 Worker；异步启动后不能在 UI 上同步等待数据库续体。
            await dbContext.InitializeDatabaseAsync(cancellation.Token);

            // 旧会话式部署记录先收养为当前安装状态，再做离线快照/UI 读取。
            try
            {
                await ServiceProvider.GetRequiredService<DeploymentStateMigrationService>().EnsureMigratedAsync(
                    ServiceProvider.GetRequiredService<SettingsService>().GetEffectiveGamePath(), cancellation.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ServiceProvider.GetService<ILogger<DeploymentStateMigrationService>>()
                    ?.LogWarning(ex, "部署状态迁移失败，继续使用原记录");
            }

            var taskService = ServiceProvider.GetRequiredService<TaskService>();
            foreach (var worker in ServiceProvider.GetServices<IWorker>())
            {
                taskService.RegisterWorker(worker);
            }

            // 任务历史此前只增不减：启动时清理 90 天前的终态记录，避免 Tasks 表与历史查询随使用无限增长。
            try
            {
                await taskService.CleanupOldTasksAsync(TimeSpan.FromDays(90), cancellation.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ServiceProvider.GetService<ILogger<TaskService>>()
                    ?.LogWarning(ex, "启动清理旧任务记录失败");
            }

            // AI 旧明文密钥无条件迁移：懒迁移依赖打开 AI 设置页，从不打开则备份库仍带明文。
            try
            {
                var migratedKeys = await ServiceProvider.GetRequiredService<IAIProviderConfigRepository>()
                    .MigrateAllPlainKeysAsync(cancellation.Token);
                if (migratedKeys > 0)
                {
                    ServiceProvider.GetService<ILogger<AIProviderConfigRepository>>()
                        ?.LogInformation("已把 {Count} 条 AI 供应商明文密钥迁移到加密存储", migratedKeys);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ServiceProvider.GetService<ILogger<AIProviderConfigRepository>>()
                    ?.LogWarning(ex, "AI 明文密钥迁移失败，将在下次启动重试");
            }

            // 进程被杀残留的导入/转换工作区按前缀清扫（超过一天的残留）
            await Task.Run(
                () => ModImportService.CleanupStaleWorkspaces(
                    ServiceProvider.GetRequiredService<StorageSettingsService>().Current.TempPath),
                cancellation.Token);

            // 上次进程异常退出会留下没有执行句柄的“运行中”记录，启动时先收尾，任务中心才不会出现取消不掉的僵尸任务。
            try
            {
                await taskService.RecoverInterruptedTasksAsync(cancellation.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                startupLogger.LogWarning(ex, "收尾上次中断的后台任务失败");
            }

            // CLI 管道宿主：允许外部 HD2Mimnt.Cli 在本进程内执行管理命令（仅主实例走到这里）。
            Program.CliPipeHost = new CliCommandPipeHost(host.Services);

            // 主题必须在窗口创建前应用：App.axaml 的默认深色会先渲染，等设置异步加载完再切换，
            // 浅色/皮肤主题用户会先看到一帧深色。SettingsService 构造时已同步载入设置，可直接读取。
            try
            {
                AppThemeService.Apply(ServiceProvider.GetRequiredService<SettingsService>()
                    .GetSetting(SettingKeys.Theme, AppThemeService.DefaultTheme));
            }
            catch (Exception ex)
            {
                // 换肤失败不能阻断启动：保留默认深色，用户仍可在设置页重新选择。
                startupLogger.LogWarning(ex, "启动期应用保存的主题失败，使用默认深色");
            }

            // 界面字体与主题一样必须在窗口创建前应用，避免先按默认字体渲染一帧。
            try
            {
                var fontSettings = ServiceProvider.GetRequiredService<SettingsService>();
                AppFontService.Apply(
                    fontSettings.GetSetting(SettingKeys.FontSource, AppFontService.SourceDefault),
                    fontSettings.GetSetting(SettingKeys.FontFamilyName, string.Empty),
                    fontSettings.GetSetting(SettingKeys.FontFilePath, string.Empty));
            }
            catch (Exception ex)
            {
                startupLogger.LogWarning(ex, "启动期应用保存的界面字体失败，使用默认字体");
            }

            // 创建并展示主窗口。
            var mainViewModel = ServiceProvider.GetRequiredService<MainWindowViewModel>();
            Program.MainWindowViewModel = mainViewModel;
            var mainWindow = new MainWindow
            {
                DataContext = mainViewModel,
                Icon = TryGetAppIcon()
            };
            mainViewModel.AttachOwner(mainWindow);
            // 毛玻璃在窗口显示前应用：浅色主题不必先渲染一帧不透明背景再切换。
            var appearanceSettings = ServiceProvider.GetRequiredService<SettingsService>();
            UiMotion.Apply(appearanceSettings.GetSetting(SettingKeys.EnableAnimations, true));
            GlassMaterialService.Apply(
                mainWindow,
                ActualThemeVariant,
                appearanceSettings.GetSetting(SettingKeys.GlassIntensity, GlassMaterialService.DefaultIntensity),
                appearanceSettings.GetSetting(SettingKeys.GlassBlur, LiveBackdropService.DefaultBlur),
                BackgroundImageResolver.Resolve(
                    appearanceSettings.GetSetting(SettingKeys.BackgroundImagePath, string.Empty),
                    appearanceSettings.GetSetting(SettingKeys.BackgroundImageFolder, string.Empty),
                    appearanceSettings.GetSetting(SettingKeys.BackgroundRandomOnStartup, false)) != null,
                appearanceSettings.GetSetting(SettingKeys.CardOpacity, 100d),
                screenshotFriendly: !appearanceSettings.GetSetting(SettingKeys.GlassLiveBackdrop, false));
            desktop.MainWindow = mainWindow;
            running = false;
            startup?.Close();
            desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
            mainWindow.Show();

            // 初始化 ViewModel - 使用异步启动避免死锁
            _ = InitializeMainWindowAsync(mainViewModel, mainWindow);
        }
        catch (OperationCanceledException)
        {
            running = false;
            startup?.Close();
            desktop.Shutdown();
        }
        catch (Exception ex)
        {
            running = false;
            if (startup == null) ShowStorageStartupWindow();
            var detail = ex is UnauthorizedAccessException
                ? UiLocalization.Current.Format("Settings.Storage.AccessDenied", ex.Message)
                : ex.Message;
            startup!.ShowFailure(UiLocalization.Current.Format("Settings.Storage.StartupFailed", detail));
        }
    }

    /// <summary>扫描安装目录与 lib 的 HD2Mimnt 程序集版本，与主 exe 不一致即告警（安装目录新旧混杂的信号）。</summary>
    private static void CheckAssemblyVersionConsistency(ILogger startupLogger)
    {
        var mainVersion = FileVersionInfo.GetVersionInfo(Environment.ProcessPath ?? string.Empty).FileVersion;
        if (string.IsNullOrEmpty(mainVersion))
            return;

        var libDirectory = Path.Combine(AppContext.BaseDirectory, "lib");
        IEnumerable<string> files = Directory.EnumerateFiles(AppContext.BaseDirectory, "HD2Mimnt.*");
        if (Directory.Exists(libDirectory))
            files = files.Concat(Directory.EnumerateFiles(libDirectory, "HD2Mimnt.*.dll"));

        var mismatched = files
            .Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Where(f => !string.Equals(FileVersionInfo.GetVersionInfo(f).FileVersion, mainVersion, StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileName)
            .ToList();
        if (mismatched.Count == 0)
            return;

        var detail = string.Join(", ", mismatched);
        startupLogger.LogError("程序集版本混杂（期望 {Expected}）：{Files}", mainVersion, detail);
        ServiceProvider!.GetRequiredService<NotificationService>().ShowError(
            $"检测到程序文件版本不一致（{detail}），部署等后台任务可能报 Method not found。请重新安装或完整更新应用。",
            "版本混杂");
    }

    private static async Task InitializeMainWindowAsync(MainWindowViewModel main, MainWindow window)
    {
        // 窗口已显示后才执行初始化，任何失败必须可见，不能静默丢失。
        try
        {
            await main.InitializeAsync();
            var interop = ServiceProvider!.GetRequiredService<OfflineInteropService>();
            await interop.StartAsync();
            // 导入/部署/清理在子进程写入数据库，主进程的服务事件不会触发，任务结束后主动刷新离线快照。
            ServiceProvider!.GetRequiredService<TaskService>().TaskCompleted += (_, args) =>
            {
                if (args.Task.Type is "Import" or "Deployment" or "Cleanup") interop.RequestRefresh();
            };
            if (interop.LastError is { } interopError)
                ServiceProvider!.GetRequiredService<NotificationService>().ShowWarning(interopError, UiLocalization.Current["Interop.Title"]);
            if (ServiceProvider?.GetRequiredService<StorageSettingsService>().StartupMessage is { } storageMessage)
                ServiceProvider.GetRequiredService<NotificationService>().ShowWarning(storageMessage, UiLocalization.Current["Settings.Storage.Title"]);
            if (Program.ProtocolRegistrationError is { } error)
                ServiceProvider?.GetRequiredService<NotificationService>().ShowError(error, "N 网链接接收");
            Program.ProtocolHost?.SetReceiver(value => Dispatcher.UIThread.Post(() =>
            {
                if (!window.IsVisible) return;
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                window.Activate();
                main.ReceiveBrowserProtocolLink(value);
            }));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            CrashGuard.Report(ex, "主窗口初始化失败");
        }
    }
}
