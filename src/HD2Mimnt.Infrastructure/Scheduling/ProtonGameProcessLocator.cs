using System.Diagnostics;
using System.Globalization;
using System.Text;
using HD2Mimnt.Core.Interfaces;

namespace HD2Mimnt.Infrastructure.Scheduling;

/// <summary>
/// Linux 下通过 /proc 识别质子/Wine 运行的《绝地潜兵 2》主进程：
/// Wine 进程的 /proc/&lt;pid&gt;/exe 指向 wine 预加载器，根进程身份靠 /proc/&lt;pid&gt;/cmdline 中的
/// Windows 风格路径（如 Z:\home\...\Helldivers 2\bin\helldivers2.exe）校验；
/// 游戏目录仍以 Linux 文件系统的 gameDirectory/bin/helldivers2.exe 为准。
/// 只在能精确校验到该路径时才认定，wineserver/services.exe 等辅助进程不会被误判。
/// </summary>
public sealed class ProtonGameProcessLocator : IGameProcessLocator
{
    public const string GameExecutableName = "helldivers2.exe";

    private readonly string _procRoot;

    /// <param name="procRoot">procfs 根目录；默认 /proc，测试可注入伪造的样本目录。</param>
    public ProtonGameProcessLocator(string? procRoot = null) => _procRoot = procRoot ?? "/proc";

    public GameProcessInfo? FindGameProcess(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory)) return null;

        string expected;
        try
        {
            expected = Path.GetFullPath(Path.Combine(gameDirectory, "bin", GameExecutableName));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (!Directory.Exists(_procRoot)) return null;

        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateDirectories(_procRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        GameProcessInfo? fallback = null;
        foreach (var directory in entries)
        {
            var name = Path.GetFileName(directory);
            if (!int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 1) continue;
            if (!TryReadCmdLine(directory, out var arguments)) continue;
            if (!arguments.Any(argument => MatchesGameExecutable(argument, expected))) continue;
            var info = new GameProcessInfo(pid, expected, TryGetStartTimeUtcTicks(pid));
            if (string.Equals(TryReadComm(directory), GameExecutableName, StringComparison.OrdinalIgnoreCase))
                return info;
            fallback ??= info;
        }
        return fallback;
    }

    /// <summary>
    /// 把 cmdline 中的游戏路径（Windows 风格 Z:\...、带引号或 Unix 路径）归一为用于比较的 Unix 风格路径；
    /// 非绝对路径或空值返回 null。
    /// </summary>
    internal static string? NormalizeGamePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var value = path.Trim().Trim('"').Replace('\\', '/');
        // Wine/Proton 的 Z: 映射文件系统根；其它盘符同样去掉后按根路径比较（仅用于匹配校验，不做真实访问）。
        if (value.Length >= 3 && char.IsLetter(value[0]) && value[1] == ':' && value[2] == '/')
            value = value[2..];
        if (value.Length == 0 || value[0] != '/') return null;
        return value.TrimEnd('/');
    }

    /// <summary>cmdline 参数解析出的绝对路径是否等于期望的游戏可执行文件路径（Windows 路径语义不区分大小写）。</summary>
    internal static bool MatchesGameExecutable(string argument, string expectedPath)
    {
        var normalizedArgument = NormalizeGamePath(argument);
        var normalizedExpected = NormalizeGamePath(expectedPath);
        return normalizedArgument is not null && !string.IsNullOrEmpty(normalizedExpected)
            && string.Equals(normalizedArgument, normalizedExpected, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadCmdLine(string processDirectory, out string[] arguments)
    {
        arguments = [];
        try
        {
            var bytes = File.ReadAllBytes(Path.Combine(processDirectory, "cmdline"));
            if (bytes.Length == 0) return false;
            arguments = Encoding.UTF8.GetString(bytes).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            return arguments.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string TryReadComm(string processDirectory)
    {
        try
        {
            return File.ReadAllText(Path.Combine(processDirectory, "comm")).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static long TryGetStartTimeUtcTicks(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            return 0;
        }
    }
}
