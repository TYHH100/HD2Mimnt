using System.Buffers;
using System.Runtime.InteropServices;

namespace HD2Mimnt.Core.IO;

/// <summary>
/// 增量部署的文件一致性判定。
/// 硬链接部署用文件系统身份判断目标与库源是否同一文件；
/// 复制部署用长度加流式内容比对判断目标是否已是源的最新副本。
/// </summary>
public static class FileIdentity
{
    private const int CompareBufferSize = 1024 * 1024; // 1MiB，与大文件复制缓冲一致

    /// <summary>
    /// 判断两个路径是否指向同一物理文件（同一卷上的同一文件索引）。
    /// 仅硬链接（或同一文件本身）会判定为真；要求目标链接数至少为 2，
    /// 防止库源被移动成目标后误判为可保留。Windows 用 GetFileInformationByHandle，
    /// Linux 用 statx 的设备号/索引/链接数；其他平台返回 false。
    /// </summary>
    public static bool IsSameFile(string sourcePath, string targetPath)
    {
        if (OperatingSystem.IsLinux())
        {
            return TryGetLinuxIdentity(sourcePath, out var sourceIdentity)
                && TryGetLinuxIdentity(targetPath, out var targetIdentity)
                && sourceIdentity.Device == targetIdentity.Device
                && sourceIdentity.Inode == targetIdentity.Inode
                && targetIdentity.LinkCount >= 2;
        }

        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            using var source = File.OpenHandle(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var target = File.OpenHandle(targetPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (!TryGetInformation(source, out var sourceInfo) || !TryGetInformation(target, out var targetInfo))
                return false;
            return sourceInfo.VolumeSerialNumber == targetInfo.VolumeSerialNumber
                && ToFileIndex(sourceInfo) == ToFileIndex(targetInfo)
                && targetInfo.NumberOfLinks >= 2;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// 流式比较两个文件内容是否一致：长度不同立即返回；相同则逐块比对，
    /// 首个差异处短路返回。用于复制部署判断目标文件是否需要重写。
    /// </summary>
    public static async Task<bool> ContentEqualsAsync(string sourcePath, string targetPath,
        CancellationToken cancellationToken = default)
    {
        var sourceLength = new FileInfo(sourcePath).Length;
        if (new FileInfo(targetPath).Length != sourceLength)
            return false;
        if (sourceLength == 0)
            return true;

        await using var source = new FileStream(sourcePath, new FileStreamOptions
        {
            Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read,
            BufferSize = 1, Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });
        await using var target = new FileStream(targetPath, new FileStreamOptions
        {
            Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read,
            BufferSize = 1, Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });

        var sourceBuffer = ArrayPool<byte>.Shared.Rent(CompareBufferSize);
        var targetBuffer = ArrayPool<byte>.Shared.Rent(CompareBufferSize);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourceRead = await source.ReadAtLeastAsync(sourceBuffer.AsMemory(0, CompareBufferSize), CompareBufferSize, throwOnEndOfStream: false, cancellationToken);
                var targetRead = await target.ReadAtLeastAsync(targetBuffer.AsMemory(0, CompareBufferSize), CompareBufferSize, throwOnEndOfStream: false, cancellationToken);
                if (sourceRead != targetRead || !sourceBuffer.AsSpan(0, sourceRead).SequenceEqual(targetBuffer.AsSpan(0, targetRead)))
                    return false;
                if (sourceRead == 0)
                    return true;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(sourceBuffer);
            ArrayPool<byte>.Shared.Return(targetBuffer);
        }
    }

    /// <summary>
    /// 判断两个路径是否位于同一卷/文件系统。Windows 按盘符根比较（既有行为）；
    /// Linux 按 <c>statx</c> 设备号比较（目标尚不存在时取其最近的已存在父目录）。
    /// </summary>
    public static bool IsSameVolume(string firstPath, string secondPath)
    {
        if (OperatingSystem.IsWindows())
        {
            var firstRoot = Path.GetPathRoot(Path.GetFullPath(firstPath));
            var secondRoot = Path.GetPathRoot(Path.GetFullPath(secondPath));
            return string.Equals(firstRoot, secondRoot, StringComparison.OrdinalIgnoreCase);
        }

        if (OperatingSystem.IsLinux())
        {
            return TryGetLinuxDevice(Path.GetFullPath(firstPath), out var firstDevice)
                && TryGetLinuxDevice(Path.GetFullPath(secondPath), out var secondDevice)
                && firstDevice == secondDevice;
        }

        return false;
    }

    private static bool TryGetLinuxDevice(string path, out ulong device)
    {
        // 兼容性检查阶段目标目录可能尚未创建，沿祖先找到第一个存在的节点。
        var current = path;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                if (TryGetLinuxIdentity(current, out var identity))
                {
                    device = identity.Device;
                    return true;
                }
                device = 0;
                return false;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                break;
            current = parent;
        }

        device = 0;
        return false;
    }

    private static bool TryGetLinuxIdentity(string path, out LinuxFileIdentity identity)
    {
        identity = default;
        if (statx(AtFdcwd, path, 0, StatxBasicStats, out var info) != 0)
            return false;
        identity = new LinuxFileIdentity(((ulong)info.DeviceMajor << 32) | info.DeviceMinor, info.Inode, info.LinkCount);
        return true;
    }

    private static ulong ToFileIndex(in BY_HANDLE_FILE_INFORMATION info)
        => ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;

    private static bool TryGetInformation(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out BY_HANDLE_FILE_INFORMATION information)
    {
        information = default;
        return GetFileInformationByHandle(handle, out information);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    private const int AtFdcwd = -100;
    private const uint StatxBasicStats = 0x000007ff;
    private const int StatxStructSize = 256;

    /// <summary>Linux statx 结果（UAPI 固定布局，x86_64 与 arm64 相同）；只声明必要字段。</summary>
    [StructLayout(LayoutKind.Explicit, Size = StatxStructSize)]
    private struct StatxResult
    {
        [FieldOffset(16)] public uint LinkCount;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
    }

    private readonly record struct LinuxFileIdentity(ulong Device, ulong Inode, uint LinkCount);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, int flags,
        uint mask, out StatxResult statxbuf);
}
