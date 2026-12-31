using System.Diagnostics;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Infrastructure.Interop;

namespace HD2Mimnt.Infrastructure.Scheduling;

/// <summary>Win32 进程调度绑定；非 Windows 平台所有入口安全返回失败/空操作，不触发 DllNotFoundException。</summary>
public sealed class Win32ProcessSchedulingNativeApi : IProcessSchedulingNativeApi
{
    private const string UnsupportedMessage = "CPU 调度仅在 Windows 上受支持。";

    public bool TryOpenProcess(int processId, out IntPtr handle, out int error)
    {
        if (!OperatingSystem.IsWindows())
        {
            handle = IntPtr.Zero;
            error = 0;
            return false;
        }
        return ProcessNativeApi.TryOpenProcess(processId, out handle, out error);
    }

    public void CloseHandle(IntPtr handle)
    {
        if (OperatingSystem.IsWindows())
            ProcessNativeApi.CloseHandleSafe(handle);
    }

    public uint[] GetProcessDefaultCpuSets(IntPtr handle)
        => OperatingSystem.IsWindows()
            ? CpuSetNativeApi.GetProcessDefaultCpuSets(handle)
            : throw new PlatformNotSupportedException(UnsupportedMessage);

    public void SetProcessDefaultCpuSets(IntPtr handle, IReadOnlyCollection<uint> cpuSetIds)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(UnsupportedMessage);
        CpuSetNativeApi.SetProcessDefaultCpuSets(handle, cpuSetIds);
    }

    public bool TryGetProcessDefaultCpuSetMasks(IntPtr handle, out ProcessorGroupMask[] masks, out int error)
    {
        if (!OperatingSystem.IsWindows())
        {
            masks = Array.Empty<ProcessorGroupMask>();
            error = 0;
            return false;
        }
        return CpuSetNativeApi.TryGetProcessDefaultCpuSetMasks(handle, out masks, out error);
    }

    public bool TrySetProcessDefaultCpuSetMasks(IntPtr handle, ProcessorGroupMask[] masks, out int error)
    {
        if (!OperatingSystem.IsWindows())
        {
            error = 0;
            return false;
        }
        return CpuSetNativeApi.TrySetProcessDefaultCpuSetMasks(handle, masks, out error);
    }

    public (ulong ProcessMask, ulong SystemMask) GetProcessAffinityMask(IntPtr handle)
        => OperatingSystem.IsWindows()
            ? ProcessNativeApi.GetAffinity(handle)
            : throw new PlatformNotSupportedException(UnsupportedMessage);

    public void SetProcessAffinityMask(IntPtr handle, ulong mask)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(UnsupportedMessage);
        ProcessNativeApi.SetAffinity(handle, mask);
    }

    public long TryGetStartTimeUtcTicks(int processId)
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