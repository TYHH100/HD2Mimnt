using System.Runtime.InteropServices;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.Platforms;

namespace HD2Mimnt.UI.Services;

/// <summary>启动期运行环境能力探测条目（仅用于日志与验收，不参与启动决策）。</summary>
public sealed record RuntimeCapabilityEntry(string Name, string Value);

/// <summary>
/// 启动期能力探测：记录 OS、插件沙箱、bwrap、系统字体数与 7z 工具就绪情况，
/// 便于 Linux 验收与排障时直接从日志确认各能力状态。所有探测只读、不抛异常、不阻断启动。
/// </summary>
public static class RuntimeCapabilityProbe
{
    /// <summary>采集当前环境的能力条目，顺序固定。</summary>
    /// <param name="sandbox">用于探测插件沙箱状态的实现。</param>
    /// <param name="baseDirectory">应用目录，用于定位随包 7z 工具。</param>
    /// <param name="countInstalledFonts">字体枚举委托；缺省走 <see cref="AppFontService.GetInstalledFontFamilies"/>。</param>
    /// <param name="isWindows">显式指定目标平台，缺省取当前平台；供跨平台映射验证使用。</param>
    public static IReadOnlyList<RuntimeCapabilityEntry> Capture(
        IPluginSandbox sandbox,
        string baseDirectory,
        Func<int>? countInstalledFonts = null,
        bool? isWindows = null)
    {
        var windows = isWindows ?? OperatingSystem.IsWindows();
        return
        [
            new("os", RuntimeInformation.OSDescription),
            new("sandbox", DescribeSandbox(sandbox.Probe(new PluginSandboxPolicy { SandboxEnabled = true }))),
            new("bwrap", DescribeBubblewrap(windows)),
            new("fonts", CountFonts(countInstalledFonts ?? (() => AppFontService.GetInstalledFontFamilies().Count))),
            new("7zip", DescribeSevenZip(baseDirectory, windows)),
        ];
    }

    /// <summary>把探测结果格式化为单行 k=v 文本。</summary>
    public static string Format(IReadOnlyList<RuntimeCapabilityEntry> entries)
        => string.Join("；", entries.Select(entry => $"{entry.Name}={entry.Value}"));

    /// <summary>描述 Linux bubblewrap 是否可用（Windows 上标注不适用，不读取 Linux 路径）。</summary>
    public static string DescribeBubblewrap(bool isWindows)
    {
        if (isWindows) return "不适用（Windows）";
        var path = PluginSandbox.FindBubblewrap();
        return path ?? "未找到（需要安装 bubblewrap 才能启用插件沙箱）";
    }

    /// <summary>描述随包 7z 工具是否存在；缺失时给出期望的相对路径。</summary>
    public static string DescribeSevenZip(string baseDirectory, bool isWindows)
    {
        var executable = SevenZipToolLocator.Find(baseDirectory, isWindows);
        if (executable is not null) return executable;
        var relative = Path.Combine("Tools", "7zip", SevenZipToolLocator.ExecutableName(isWindows));
        return $"缺失（{relative}）";
    }

    private static string DescribeSandbox(PluginSandboxStatus status)
        => status.IsIsolated ? status.DisplayName : $"未隔离（{status.Reason ?? "未说明原因"}）";

    private static string CountFonts(Func<int> countInstalledFonts)
    {
        try
        {
            var count = countInstalledFonts();
            return count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception ex)
        {
            return $"枚举失败（{ex.GetType().Name}）";
        }
    }
}
