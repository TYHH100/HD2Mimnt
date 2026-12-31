using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace HD2Mimnt.Application.Services.Plugins.Sandbox;

/// <summary>
/// 主进程探测到的 Steam 最小只读白名单。
/// 只列出采集器实际需要的文件与目录，绝不把整个 Steam 安装目录递归授予 AppContainer。
/// </summary>
internal sealed record SteamAccessInfo(
    string? SteamDirectory,
    string? GameDirectory,
    string? SteamApiDllPath,
    IReadOnlyList<string> ReadOnlyFiles,
    IReadOnlyList<string> ReadOnlyDirectories,
    bool IsSupported = true,
    string? UnsupportedReason = null);

/// <summary>
/// 在拥有完整权限的主进程中定位 Steam 客户端与《绝地潜兵 2》的最小只读文件集合。
/// 与大厅浏览器采集器的 SteamLocator 候选顺序对齐；用户还可在权限页追加自定义只读位置。
/// </summary>
internal static class SteamAccessResolver
{
    public const string GameFolderName = "Helldivers 2";
    public const string SteamApiDllName = "steam_api64.dll";

    /// <summary>Linux 插件宿主是原生 .NET 进程，无法加载 Windows PE 的 steam_api64.dll；Proton 不改变宿主进程这一点。</summary>
    public const string UnsupportedPlatformReason =
        "当前平台不支持 Steam 采集权限：Linux 插件宿主无法加载 Windows 的 steam_api64.dll（游戏通过 Steam Play/Proton 运行也不改变宿主进程类型）";

    /// <summary>Steam 客户端最小文件白名单：steam_api64.dll 加载与 SteamAPI_Init 定位所需。
    /// tier0_s64.dll / vstdlib_s64.dll 是 steamclient64.dll 的静态导入依赖，缺一会导致
    /// AppContainer 下 SteamAPI_Init 报 Failed to load module '...\steamclient64.dll'。</summary>
    public static readonly string[] SteamClientFiles =
    {
        "steam.exe", "steamclient64.dll", "steamclient.dll",
        "tier0_s64.dll", "vstdlib_s64.dll"
    };

    private static readonly string[] FallbackRoots =
    {
        @"C:\Program Files (x86)\Steam",
        @"D:\Steam",
        @"D:\SteamLibrary",
        @"G:\SteamLibrary",
        @"G:\AppData\SteamLibrary"
    };

    /// <param name="getEnvironmentVariable">可选的环境变量读取器；传入时跳过注册表，便于测试隔离。</param>
    /// <param name="additionalRoots">额外的 Steam 库根目录（测试注入）。</param>
    /// <param name="configDirectory">游戏用户配置目录（默认 %APPDATA%\Arrowhead\Helldivers2）。</param>
    /// <param name="isWindows">可选平台覆盖，便于在非 Windows 主机测试不支持分支。</param>
    public static SteamAccessInfo Resolve(
        Func<string, string?>? getEnvironmentVariable = null,
        IEnumerable<string>? additionalRoots = null,
        string? configDirectory = null,
        bool? isWindows = null)
    {
        var windows = isWindows ?? OperatingSystem.IsWindows();
        if (!windows)
        {
            return new SteamAccessInfo(null, null, null, Array.Empty<string>(), Array.Empty<string>(),
                IsSupported: false, UnsupportedReason: UnsupportedPlatformReason);
        }
        var env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
            var normalized = path.Replace('/', '\\').TrimEnd('\\');
            if (seen.Add(normalized)) roots.Add(normalized);
        }

        string? steamDirectory = null;
        if (getEnvironmentVariable is null && OperatingSystem.IsWindows())
        {
            steamDirectory = GetExistingDirectory(ReadRegistryValue(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"));
            Add(steamDirectory);
            foreach (var subKey in new[] { @"Software\Valve\Steam", @"Software\Wow6432Node\Valve\Steam" })
            {
                var candidate = GetExistingDirectory(ReadRegistryValue(Registry.LocalMachine, subKey, "InstallPath"));
                steamDirectory ??= candidate;
                Add(candidate);
            }
        }

        steamDirectory ??= GetExistingDirectory(env("SteamPath"));
        Add(env("SteamPath"));
        if (additionalRoots is not null)
        {
            foreach (var root in additionalRoots) Add(root);
        }
        foreach (var root in FallbackRoots) Add(root);

        // libraryfolders.vdf 中登记的库目录优先于硬编码兜底路径
        foreach (var root in roots.ToList())
        {
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            try
            {
                foreach (var path in ParseLibraryFolders(File.ReadAllText(vdf))) Add(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // VDF 读取失败时继续检查其余候选库
            }
        }

        steamDirectory ??= FindSteamDirectory(roots);
        var files = new List<string>();
        if (steamDirectory is not null)
        {
            foreach (var fileName in SteamClientFiles)
            {
                AddExistingFile(files, Path.Combine(steamDirectory, fileName));
            }
        }

        string? gameDirectory = null;
        string? apiDll = GetExistingFile(env("HD2_STEAM_API_DLL"));
        if (apiDll is not null)
        {
            gameDirectory = GetExistingDirectory(Path.GetDirectoryName(Path.GetDirectoryName(apiDll)));
        }
        else
        {
            foreach (var root in roots)
            {
                var candidate = Path.Combine(root, "steamapps", "common", GameFolderName);
                var dll = Path.Combine(candidate, "bin", SteamApiDllName);
                if (!File.Exists(dll)) continue;
                gameDirectory = Path.GetFullPath(candidate);
                apiDll = Path.GetFullPath(dll);
                break;
            }
        }

        if (apiDll is not null) AddExistingFile(files, apiDll);

        var directories = new List<string>();
        var arrowheadConfig = configDirectory
            ?? (windows
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Arrowhead", GameFolderName)
                : null);
        var existingConfig = GetExistingDirectory(arrowheadConfig);
        if (existingConfig is not null) directories.Add(existingConfig);

        return new SteamAccessInfo(steamDirectory, gameDirectory, apiDll, files, directories);
    }

    /// <summary>解析 libraryfolders.vdf 中登记的库路径（纯计算，供测试）。</summary>
    internal static IReadOnlyList<string> ParseLibraryFolders(string content)
    {
        var result = new List<string>();
        foreach (Match match in Regex.Matches(content, @"""path""\s*""([^""]+)"""))
        {
            result.Add(match.Groups[1].Value.Replace(@"\\", @"\"));
        }
        return result;
    }

    private static string? FindSteamDirectory(IEnumerable<string> roots)
    {
        foreach (var root in roots)
        {
            if (File.Exists(Path.Combine(root, "steam.exe")) || File.Exists(Path.Combine(root, "steamclient64.dll")))
            {
                return Path.GetFullPath(root);
            }
        }
        return null;
    }

    private static void AddExistingFile(List<string> files, string? path)
    {
        var full = GetExistingFile(path);
        if (full is not null && !files.Contains(full, StringComparer.OrdinalIgnoreCase)) files.Add(full);
    }

    private static string? ReadRegistryValue(RegistryKey baseKey, string subKey, string valueName)
    {
        try
        {
            using var key = baseKey.OpenSubKey(subKey);
            return key?.GetValue(valueName) as string;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static string? GetExistingDirectory(string? path)
        => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path) ? Path.GetFullPath(path) : null;

    private static string? GetExistingFile(string? path)
        => !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? Path.GetFullPath(path) : null;
}
