namespace HD2Mimnt.Core.NativeCompanion;

/// <summary>
/// MDL3 原生伴生组件的安装能力。落位目录（%ProgramData%\MDL3 / %LOCALAPPDATA%\MDL3）、
/// 签名校验与文件改写都属基础设施细节，Application 只按门面语义调用。
/// </summary>
public interface IMdl3CompanionInstaller
{
    /// <summary>按当前磁盘状态判断伴生组件是否已安装、被改动或包内没有载荷。</summary>
    CompanionStatus GetStatus(string modDirectory, string? dataRoot = null);

    /// <summary>安装伴生组件；已是目标状态时返回成功且不带消息。</summary>
    CompanionOperationResult Install(string modDirectory, string gamePath, string? dataRoot = null,
        Action<string>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>移除伴生组件；文件被外部修改时返回失败结果而不是抛异常。</summary>
    CompanionOperationResult Remove(string modDirectory, string? dataRoot = null,
        CancellationToken cancellationToken = default);
}

/// <summary>EAC 信任证书（签名链中间 CA）的补装能力。</summary>
public interface IEacCertificateInstaller
{
    /// <summary>确保签名链中间 CA 已安装；已安装时静默返回。</summary>
    CompanionOperationResult EnsureInstalled(string modDirectory, Action<string>? progress = null,
        CancellationToken cancellationToken = default);
}
