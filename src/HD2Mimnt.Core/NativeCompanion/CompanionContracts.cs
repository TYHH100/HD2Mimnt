namespace HD2Mimnt.Core.NativeCompanion;

/// <summary>模组包根目录 BUILD.json 声明的原生伴生组件构建元数据（哈希钉扎与签名指纹）。</summary>
public sealed record CompanionBuild(
    string Version,
    string NativePath,
    string NativeSha256,
    string NativeThumbprint,
    string NativeVersion,
    string? PatchSha256,
    bool RequiresSignature);

public enum CompanionInstallState
{
    /// <summary>包内没有伴生载荷（无 BUILD.json 或源 DLL 缺失）。</summary>
    NoPayload,

    /// <summary>目标 DLL 与 config.json 尚未安装。</summary>
    NotInstalled,

    /// <summary>目标 DLL 哈希与 BUILD.json 一致，视为已安装。</summary>
    Installed,

    /// <summary>目标存在但哈希不符（被外部修改或版本不同）。</summary>
    Modified,
}

public sealed record CompanionStatus(CompanionInstallState State, CompanionBuild? Build);

public sealed record CompanionOperationResult(bool Success, string? Message = null);
