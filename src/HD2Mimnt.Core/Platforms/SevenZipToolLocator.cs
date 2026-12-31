namespace HD2Mimnt.Core.Platforms;

/// <summary>
/// 随程序分发的 7-Zip 命令行工具定位：Windows 为 <c>Tools/7zip/7za.exe</c>，Linux 为 <c>Tools/7zip/7zz</c>。
/// 写入器与启动期能力探测共用这一处，避免各自硬编码文件名。
/// </summary>
public static class SevenZipToolLocator
{
    /// <summary>当前平台使用的 7-Zip 可执行文件名。</summary>
    public static string ExecutableName() => ExecutableName(OperatingSystem.IsWindows());

    /// <summary>显式指定目标平台的 7-Zip 可执行文件名，供跨平台映射验证使用。</summary>
    public static string ExecutableName(bool isWindows) => isWindows ? "7za.exe" : "7zz";

    /// <summary>当前平台下随包 7-Zip 工具的期望完整路径（不检查存在性）。</summary>
    public static string Resolve(string baseDirectory) => Resolve(baseDirectory, OperatingSystem.IsWindows());

    /// <summary>显式指定目标平台解析工具路径（不检查存在性）。</summary>
    public static string Resolve(string baseDirectory, bool isWindows)
        => Path.Combine(baseDirectory, "Tools", "7zip", ExecutableName(isWindows));

    /// <summary>
    /// 解析实际可执行的 7-Zip 工具：优先随包二进制；缺失时 Linux 回退到 PATH 中的 7zz/7z
    /// （Windows 维持随包约定，不查 PATH）。找不到返回 null。
    /// </summary>
    public static string? Find(string baseDirectory, bool isWindows, string? pathVariable = null)
    {
        var bundled = Resolve(baseDirectory, isWindows);
        if (File.Exists(bundled)) return bundled;
        if (isWindows) return null;
        return FindOnPath(pathVariable ?? Environment.GetEnvironmentVariable("PATH"), isWindows);
    }

    /// <summary>在显式 PATH 字符串中查找 7-Zip 命令行工具，供跨平台映射验证使用。</summary>
    public static string? FindOnPath(string? pathVariable, bool isWindows)
    {
        if (string.IsNullOrEmpty(pathVariable)) return null;
        string[] names = isWindows ? ["7za.exe", "7z.exe"] : ["7zz", "7z"];
        foreach (var directory in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(directory, name);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    /// <summary>
    /// Linux 上确保工具具备执行位（跨平台解压/复制可能丢失权限位）；其他平台或文件不存在时不做任何事。
    /// 修改失败不在此抛出，交由后续进程启动失败时的错误反馈。
    /// </summary>
    public static void EnsureExecutable(string path)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(path)) return;
        try
        {
            var mode = File.GetUnixFileMode(path);
            const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            if ((mode & execute) == execute) return;
            File.SetUnixFileMode(path, mode | execute);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
