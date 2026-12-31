using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;

namespace HD2Mimnt.Infrastructure.Scheduling;

/// <summary>
/// 非 Windows 平台的 CPU 拓扑提供器：直接返回“平台不支持”，不读取注册表也不调用 Win32。
/// CPU 调度的 P/E 核心分类只对 Windows 的 GetSystemCpuSetInformation 语义有效。
/// </summary>
public sealed class UnsupportedCpuTopologyProvider : ICpuTopologyProvider
{
    /// <summary>平台不支持的原因前缀；设置页据此显示“当前平台不支持 CPU 调度”。</summary>
    public const string PlatformReason = "platform unsupported";

    public CpuTopology GetTopology() => CpuTopology.CreateUnsupported(PlatformReason);
}
