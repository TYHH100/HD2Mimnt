// 共享源文件：放在 TestSupport 目录下，通过 Compile Include 链接到各测试工程编译。
// 不加入 TestSupport 工程本身，避免 TestSupport 依赖测试框架；Tests 使用 xunit v2，
// UITests 使用 xunit v3，两者的 FactAttribute 同名但程序集不同，只能按工程分别编译。
using Xunit;

namespace HD2Mimnt.TestSupport;

/// <summary>
/// 平台限定测试：当前运行平台不匹配时自动 Skip。需要按平台过滤 CI 用例时，
/// 同时标注 <c>[Trait("Platform", "Windows")]</c>（特性本身不依赖特定 xunit 版本的 trait 发现器）。
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class PlatformFactAttribute : FactAttribute
{
    public PlatformFactAttribute(string platform)
    {
        Platform = platform;
        if (!IsCurrent(platform)) Skip = $"仅支持 {platform} 平台（当前运行平台：{CurrentPlatform()}）。";
    }

    public string Platform { get; }

    private static bool IsCurrent(string platform)
    {
        if (platform.Equals("Windows", StringComparison.OrdinalIgnoreCase)) return OperatingSystem.IsWindows();
        if (platform.Equals("Linux", StringComparison.OrdinalIgnoreCase)) return OperatingSystem.IsLinux();
        return false;
    }

    private static string CurrentPlatform()
    {
        if (OperatingSystem.IsWindows()) return "Windows";
        if (OperatingSystem.IsLinux()) return "Linux";
        if (OperatingSystem.IsMacOS()) return "macOS";
        return "Unknown";
    }
}
