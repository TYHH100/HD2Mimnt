namespace HD2Mimnt.Core.Platforms;

/// <summary>
/// Proton 前缀（steamapps/compatdata/&lt;appId&gt;/pfx）内 Windows 风格路径的纯函数映射：
/// pfx/drive_c/users/steamuser 对应 Windows 的用户目录，其下 AppData/Roaming 与 AppData/Local 分别是 %APPDATA% 与 %LOCALAPPDATA%。
/// 前缀不存在时调用方应提示用户在 Steam 中启用 Steam Play 并至少启动一次游戏。
/// </summary>
public static class ProtonPaths
{
    public const string DefaultWindowsUser = "steamuser";

    /// <summary>Proton 前缀缺失时的统一提示文案。</summary>
    public const string SteamPlayRequiredHint =
        "未找到 Proton 前缀：请在 Steam 中为《绝地潜兵 2》启用 Steam Play（Proton）并至少启动一次游戏，然后重试。";

    /// <summary>Proton 前缀内的 C 盘根目录 pfx/drive_c。</summary>
    public static string GetPrefixDriveC(string prefixPath)
        => Path.Combine(prefixPath, "drive_c");

    /// <summary>Proton 前缀内默认 Wine 用户目录 pfx/drive_c/users/steamuser。</summary>
    public static string GetWindowsUserDirectory(string prefixPath, string userName = DefaultWindowsUser)
        => Path.Combine(GetPrefixDriveC(prefixPath), "users", userName);

    /// <summary>Proton 前缀内 Windows 用户的 %APPDATA%（AppData\Roaming）。</summary>
    public static string GetWindowsUserAppData(string prefixPath, string userName = DefaultWindowsUser)
        => Path.Combine(GetWindowsUserDirectory(prefixPath, userName), "AppData", "Roaming");

    /// <summary>Proton 前缀内 Windows 用户的 %LOCALAPPDATA%（AppData\Local）。</summary>
    public static string GetWindowsUserLocalAppData(string prefixPath, string userName = DefaultWindowsUser)
        => Path.Combine(GetWindowsUserDirectory(prefixPath, userName), "AppData", "Local");

    /// <summary>Proton 前缀内《绝地潜兵 2》用户配置目录（%APPDATA%\Arrowhead\Helldivers2）。</summary>
    public static string GetHelldiversConfigDirectory(string prefixPath, string userName = DefaultWindowsUser)
        => Path.Combine(GetWindowsUserAppData(prefixPath, userName), "Arrowhead", LinuxSteamLocator.GameFolderName);

    /// <summary>按 Steam 库根目录推导该游戏的 Proton 前缀 pfx；目录不存在时返回 null。</summary>
    public static string? ResolvePrefixForLibrary(
        string steamLibraryRoot,
        Func<string, bool>? directoryExists = null,
        string appId = LinuxSteamLocator.GameAppId)
        => LinuxSteamLocator.ResolveProtonPrefix(steamLibraryRoot, directoryExists, appId);
}
