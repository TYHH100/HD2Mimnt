using System.Diagnostics;

namespace HD2Mimnt.Core.Platforms;

/// <summary>
/// 按平台构造“在系统文件管理器中打开目录 / 定位文件”的启动信息：
/// Windows 使用 explorer.exe（定位文件用 /select,）；Linux 使用 xdg-open 打开目录（xdg-open 不支持选中文件）。
/// </summary>
public static class PlatformFolderLauncher
{
    public static ProcessStartInfo CreateOpenDirectory(string directory, bool? isWindows = null)
    {
        var windows = isWindows ?? OperatingSystem.IsWindows();
        var start = new ProcessStartInfo
        {
            FileName = windows ? "explorer.exe" : "xdg-open",
            UseShellExecute = true
        };
        start.ArgumentList.Add(directory);
        return start;
    }

    public static ProcessStartInfo CreateRevealFile(string filePath, bool? isWindows = null)
    {
        var windows = isWindows ?? OperatingSystem.IsWindows();
        if (!windows)
        {
            var directory = Path.GetDirectoryName(filePath);
            return CreateOpenDirectory(string.IsNullOrEmpty(directory) ? filePath : directory, isWindows: false);
        }
        var start = new ProcessStartInfo
        {
            FileName = "explorer.exe",
            UseShellExecute = true
        };
        start.ArgumentList.Add("/select,");
        start.ArgumentList.Add(filePath);
        return start;
    }
}
