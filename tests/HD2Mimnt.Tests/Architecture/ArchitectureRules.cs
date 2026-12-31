namespace HD2Mimnt.Tests.Architecture;

/// <summary>
/// 分层规则与允许清单。规则来自根目录 AGENTS.md（UI 通过 Application 访问业务和数据）与项目结构约定。
/// 基线清单是“棘轮”：只允许缩减，新增条目前先确认无法通过补 Core 接口解决。
/// </summary>
internal static class ArchitectureRules
{
    public const string Core = "HD2Mimnt.Core";
    public const string Infrastructure = "HD2Mimnt.Infrastructure";
    public const string Application = "HD2Mimnt.Application";
    public const string Ui = "HD2Mimnt.UI";
    public const string PluginSdk = "HD2Mimnt.PluginSDK";
    public const string PluginHost = "HD2Mimnt.PluginHost";
    public const string PluginLua = "HD2Mimnt.PluginLua";
    public const string Worker = "HD2Mimnt.Worker";
    public const string Agent = "HD2Mimnt.Agent";
    public const string Cli = "HD2Mimnt.Cli";

    /// <summary>组合根主类型：App 自身与其嵌套类型。</summary>
    public const string UiCompositionRoot = Ui + ".App";

    /// <summary>
    /// 组合根的注册扩展命名空间。注册扩展的职责就是把各层实现接到 Core 接口上，
    /// 与 App 同类，因此一并豁免；除此之外的 UI 类型不得引用 Infrastructure。
    /// 新代码若把实现装配放到该命名空间以外，架构测试会失败。
    /// </summary>
    public const string UiCompositionNamespace = Ui + ".Startup.Composition";

    public static bool IsCompositionRoot(string typeName)
    {
        return typeName.Equals(UiCompositionRoot, StringComparison.Ordinal)
               || typeName.StartsWith(UiCompositionRoot + ".", StringComparison.Ordinal)
               || typeName.StartsWith(UiCompositionNamespace + ".", StringComparison.Ordinal);
    }

    public static bool IsIn(string typeName, string module)
    {
        return typeName.Equals(module, StringComparison.Ordinal)
               || typeName.StartsWith(module + ".", StringComparison.Ordinal);
    }

    public static bool IsInAny(string typeName, params string[] modules)
    {
        return modules.Any(module => IsIn(typeName, module));
    }

    public static bool IsDataAccess(string typeName)
    {
        return IsInAny(typeName, Infrastructure + ".Data")
               || typeName.StartsWith("Microsoft.Data.Sqlite", StringComparison.Ordinal)
               || typeName.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal);
    }

    // ---- 基线：只允许缩减 ----

    /// <summary>
    /// Application 中仍直接引用 Infrastructure 具体实现的类型。
    /// 已收敛到空集：Application 只依赖 Core 端口。新增越界类型必须补 Core 接口，
    /// 不允许再把条目加回本清单。注意扫描只覆盖签名级依赖，方法体里的 <c>new</c> 不会被捕获
    /// （现存一例：<c>SettingsService(string appDataPath)</c> 内部的 <c>new SettingsRepository</c>，
    /// 因此 Application 仍保留对 Infrastructure 的项目引用）。
    /// </summary>
    public static readonly string[] ApplicationTypesReferencingInfrastructure = [];

    /// <summary>
    /// UI 中引用 Infrastructure 的非组合根类型（组合根不计入，另行豁免）。
    /// </summary>
    public static readonly string[] UiTypesReferencingInfrastructure =
    [
        "HD2Mimnt.UI.ViewModels.SettingsViewModel",
    ];

    /// <summary>
    /// 允许出现 Windows 原生 API（<c>DllImport</c>/<c>LibraryImport</c>、<c>Microsoft.Win32.Registry</c>）的类型。
    /// 新增条目必须保证调用路径先做 <c>OperatingSystem.IsWindows()</c> 判定（或仅由带判定的调用方触达），
    /// 不能仅把类型加进白名单了事。平台实现统一放 Infrastructure/Ports 或 Core/Platforms。
    /// </summary>
    public static readonly string[] WindowsNativeApiTypes =
    [
        "HD2Mimnt.Application.Services.GameDetectionService",
        "HD2Mimnt.Application.Services.PluginSandbox",
        "HD2Mimnt.Application.Services.Plugins.Sandbox.SteamAccessResolver",
        "HD2Mimnt.Application.Services.WindowsAppContainerSandbox",
        "HD2Mimnt.Cli.DetachedProcess",
        "HD2Mimnt.Core.IO.FileIdentity",
        "HD2Mimnt.Core.IPC.PipeProbe",
        "HD2Mimnt.Infrastructure.BrowserDownloadsDirectory",
        "HD2Mimnt.Infrastructure.Deployment.HardLinkDeploymentMethod",
        "HD2Mimnt.Infrastructure.Interop.CpuSetNativeApi",
        "HD2Mimnt.Infrastructure.Interop.ProcessNativeApi",
        "HD2Mimnt.Infrastructure.Localization.SystemLanguageProvider",
        "HD2Mimnt.Infrastructure.Scheduling.Win32CpuTopologyProvider",
        "HD2Mimnt.UI.Controls.PluginWebView2Control",
        "HD2Mimnt.UI.Services.GlassMaterialService",
        "HD2Mimnt.UI.Services.LiveBackdropService",
        "HD2Mimnt.UI.Services.PreviewMemoryReclaimer",
        "HD2Mimnt.UI.Services.WebsiteDownloadLauncher",
        "HD2Mimnt.Worker.PreviewWorkerTask",
    ];
}
