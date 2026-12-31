namespace HD2Mimnt.Core.Interfaces;

/// <summary>插件宿主实际采用的 OS 级隔离方式。</summary>
public enum PluginSandboxKind
{
    /// <summary>未隔离（普通进程，仅依赖 SDK 权限与进程边界）。</summary>
    None = 0,

    /// <summary>Windows AppContainer（LowBox）+ Job Object。</summary>
    AppContainer = 1,

    /// <summary>Linux bubblewrap 命名空间隔离（只读系统与插件目录、私有 /tmp、默认无网络）。</summary>
    Bubblewrap = 2,
}

/// <summary>一次宿主启动的沙箱状态：隔离方式、是否真正隔离以及降级原因。</summary>
public sealed record PluginSandboxStatus(PluginSandboxKind Kind, bool IsIsolated, string? Reason)
{
    public static PluginSandboxStatus None(string? reason = null) => new(PluginSandboxKind.None, false, reason);

    public static PluginSandboxStatus AppContainer() => new(PluginSandboxKind.AppContainer, true, null);

    public static PluginSandboxStatus Bubblewrap() => new(PluginSandboxKind.Bubblewrap, true, null);

    public string DisplayName => Kind switch
    {
        PluginSandboxKind.AppContainer => "AppContainer",
        PluginSandboxKind.Bubblewrap => "bubblewrap",
        _ => "none",
    };
}

/// <summary>
/// 平台无关的插件沙箱策略：描述宿主进程允许访问的目录与能力，
/// 由 Windows / Linux 两套启动器分别翻译为 AppContainer ACL 或 bubblewrap 挂载。
/// </summary>
public sealed class PluginSandboxPolicy
{
    public string PluginId { get; init; } = string.Empty;

    /// <summary>宿主可执行文件路径。</summary>
    public string HostExecutablePath { get; init; } = string.Empty;

    public string WorkingDirectory { get; init; } = string.Empty;

    /// <summary>只读目录：应用目录（宿主与运行时）与插件安装目录。</summary>
    public IReadOnlyList<string> ReadOnlyDirectories { get; init; } = Array.Empty<string>();

    /// <summary>可写目录：仅插件私有数据目录及其临时目录。</summary>
    public IReadOnlyList<string> ReadWriteDirectories { get; init; } = Array.Empty<string>();

    public string? RuntimeDataPath { get; init; }

    /// <summary>是否允许访问网络（对应 network 权限或 FullAccess）。</summary>
    public bool AllowNetwork { get; init; }

    /// <summary>允许创建的额外子进程数（不含宿主自身，默认 0 = 禁止）。</summary>
    public int MaxChildProcesses { get; init; }

    /// <summary>是否授予 Valve 注册表键只读访问（对应 steam.access 权限或 FullAccess）。</summary>
    public bool AllowSteamAccess { get; init; }

    /// <summary>Steam 客户端安装目录，仅追加到沙箱 PATH，不授予目录 ACL。</summary>
    public string? SteamDirectory { get; init; }

    /// <summary>额外只读文件白名单（Steam 必需文件与用户手动添加的文件）。</summary>
    public IReadOnlyList<string> ExtraReadOnlyFiles { get; init; } = Array.Empty<string>();

    /// <summary>额外只读目录白名单（游戏用户配置与用户手动添加的目录）。</summary>
    public IReadOnlyList<string> ExtraReadOnlyDirectories { get; init; } = Array.Empty<string>();

    /// <summary>进程内存上限（字节，0 表示不限制）。</summary>
    public long MaxMemoryBytes { get; init; }

    /// <summary>false 时直接按普通进程启动（FullAccess 或显式关闭沙箱）。</summary>
    public bool SandboxEnabled { get; init; } = true;
}
