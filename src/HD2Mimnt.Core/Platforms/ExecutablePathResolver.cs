namespace HD2Mimnt.Core.Platforms;

/// <summary>
/// 跨平台解析随程序分发的子进程入口文件名与路径：Windows 为 <c>name.exe</c>，其余平台无后缀。
/// 所有进程入口定位都走这里，避免在调用点散落 <c>.exe</c> 硬编码。
/// </summary>
public static class ExecutablePathResolver
{
    /// <summary>入口基础名（不含扩展名）对应当前平台的可执行文件名。</summary>
    public static string ExecutableName(string baseName) => ExecutableName(baseName, OperatingSystem.IsWindows());

    /// <summary>显式指定目标平台的可执行文件名，供跨平台映射验证使用。</summary>
    public static string ExecutableName(string baseName, bool isWindows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseName);
        return isWindows ? baseName + ".exe" : baseName;
    }

    /// <summary>解析应用目录下某个子进程入口的完整路径。</summary>
    public static string Resolve(string baseDirectory, string baseName)
        => Path.Combine(baseDirectory, ExecutableName(baseName));

    /// <summary>显式指定目标平台解析入口路径，供跨平台映射验证使用。</summary>
    public static string Resolve(string baseDirectory, string baseName, bool isWindows)
        => Path.Combine(baseDirectory, ExecutableName(baseName, isWindows));
}
