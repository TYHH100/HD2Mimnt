using System.Runtime.InteropServices;

namespace HD2Mimnt.Core.IPC;

/// <summary>
/// 命名管道存在性快速探测。.NET 的 NamedPipeClientStream.ConnectAsync 连接不存在的管道会等满超时
/// 才抛 OperationCanceledException（.NET 10 实测行为），快速探测则立即返回，
/// 把"服务端未运行"的判定从秒级压到亚毫秒级；真实连接仍用 ConnectAsync 并保留短超时。
/// Windows 探测 \\.\pipe\{name}；Unix 上运行时把命名管道实现为
/// {Path.GetTempPath()}/CoreFxPipe_{name} 的 Unix 域套接字文件，同样用文件存在性判定。
/// </summary>
public static class PipeProbe
{
    private const uint InvalidFileAttributes = 0xFFFFFFFF;

    /// <summary>判断管道当前是否有监听实例（Windows 为管道文件，Unix 为运行时约定的套接字文件）。</summary>
    public static bool Exists(string pipeName)
    {
        if (!OperatingSystem.IsWindows())
            return File.Exists(GetUnixPipePath(pipeName));

        return GetFileAttributesW(@"\\.\pipe\" + pipeName) != InvalidFileAttributes;
    }

    private static string GetUnixPipePath(string pipeName)
        => Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + pipeName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFileAttributesW(string lpFileName);
}
