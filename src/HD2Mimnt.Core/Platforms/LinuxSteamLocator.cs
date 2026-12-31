using System.Text.RegularExpressions;

namespace HD2Mimnt.Core.Platforms;

/// <summary>
/// Linux 上 Steam 安装与《绝地潜兵 2》位置的候选路径解析（纯函数：只计算路径与解析 VDF，不检查存在性）。
/// 发行方式不同路径不同：非 Snap 版（deb/tarball）通常在 <c>~/.local/share/Steam</c>；Snap 版在
/// <c>~/snap/steam/common/.local/share/Steam</c>（Ubuntu 26.04.1 LTS 实测）；Flatpak 版在
/// <c>~/.var/app/com.valvesoftware.Steam/.local/share/Steam</c>；<c>~/.steam/steam</c> 多为兼容链接。
/// </summary>
public static class LinuxSteamLocator
{
    public const string GameFolderName = "Helldivers 2";
    public const string GameAppId = "553850";

    /// <summary>临时挂载点：额外 Steam 库（<c>SteamLibrary</c>）可能位于这些目录下。</summary>
    public static readonly IReadOnlyList<string> MountRoots = ["/mnt", "/media", "/run/media"];

    /// <summary>挂载点下常见的 Steam 库目录名。</summary>
    public static readonly IReadOnlyList<string> MountLibraryNames = ["SteamLibrary", "Steam"];

    /// <summary>Linux 常见 Steam 根目录候选，按优先级去重返回；homeDirectory 为空时返回空集合。</summary>
    public static IReadOnlyList<string> CandidateSteamRoots(string? homeDirectory, string? xdgDataHome = null)
    {
        var roots = new List<string>();
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var normalized = path.TrimEnd('/');
            if (normalized.Length == 0 || roots.Contains(normalized, StringComparer.Ordinal)) return;
            roots.Add(normalized);
        }

        if (!string.IsNullOrWhiteSpace(homeDirectory))
        {
            var home = homeDirectory.TrimEnd('/');
            // Ubuntu 26.04.1 LTS 实测：非 Snap 版 Steam 根，游戏位于 steamapps/common/Helldivers 2
            Add(Path.Combine(home, ".local", "share", "Steam"));
            Add(Path.Combine(home, ".steam", "steam"));
            Add(Path.Combine(home, ".steam", "root"));
            // Ubuntu 26.04.1 LTS 实测：Snap 版 Steam 根
            Add(Path.Combine(home, "snap", "steam", "common", ".local", "share", "Steam"));
            // Flatpak 版 Steam 根
            Add(Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"));
        }

        if (!string.IsNullOrWhiteSpace(xdgDataHome))
            Add(Path.Combine(xdgDataHome.TrimEnd('/'), "Steam"));

        return roots;
    }

    /// <summary>解析 libraryfolders.vdf 中登记的库路径（处理 VDF 的反斜杠转义）。</summary>
    public static IReadOnlyList<string> ParseLibraryFolders(string content)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(content)) return result;
        foreach (Match match in Regex.Matches(content, @"""path""\s*""([^""]+)"""))
        {
            var path = match.Groups[1].Value.Replace(@"\\", @"\");
            if (!string.IsNullOrWhiteSpace(path) && !result.Contains(path, StringComparer.Ordinal))
                result.Add(path);
        }
        return result;
    }

    /// <summary>Steam 库内《绝地潜兵 2》的安装目录。</summary>
    public static string GetLibraryGameDirectory(string steamLibraryRoot)
        => Path.Combine(steamLibraryRoot, "steamapps", "common", GameFolderName);

    /// <summary>该 Steam 库对应的 Proton 兼容数据目录 <c>steamapps/compatdata/&lt;appId&gt;</c>（Steam 客户端实际布局）。</summary>
    public static string GetCompatDataDirectory(string steamLibraryRoot, string appId = GameAppId)
        => Path.Combine(steamLibraryRoot, "steamapps", "compatdata", appId);

    /// <summary>该 Steam 库对应的 Proton 前缀目录 <c>steamapps/compatdata/&lt;appId&gt;/pfx</c>。</summary>
    public static string GetProtonPrefixDirectory(string steamLibraryRoot, string appId = GameAppId)
        => Path.Combine(GetCompatDataDirectory(steamLibraryRoot, appId), "pfx");

    /// <summary>
    /// 返回存在的 Proton 前缀目录；不存在时返回 null（表示该库尚未启用 Steam Play 或从未启动过游戏）。
    /// directoryExists 可注入以便测试。
    /// </summary>
    public static string? ResolveProtonPrefix(
        string steamLibraryRoot, Func<string, bool>? directoryExists = null, string appId = GameAppId)
    {
        if (string.IsNullOrWhiteSpace(steamLibraryRoot)) return null;
        var exists = directoryExists ?? Directory.Exists;
        var prefix = GetProtonPrefixDirectory(steamLibraryRoot, appId);
        return exists(prefix) ? prefix : null;
    }
}
