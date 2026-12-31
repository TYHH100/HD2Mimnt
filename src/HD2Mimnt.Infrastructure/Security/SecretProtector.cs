namespace HD2Mimnt.Infrastructure.Security;

/// <summary>按当前平台创建默认的本机凭据保护：Windows 用 DPAPI，Linux 用 AES-GCM 主密钥文件。</summary>
public static class SecretProtector
{
    /// <summary>创建当前平台的默认保护实现；其它平台（如 macOS）明确不支持。</summary>
    public static ISecretProtector CreateDefault()
    {
        if (OperatingSystem.IsWindows()) return new WindowsDpapiSecretProtector();
        if (OperatingSystem.IsLinux()) return new AesGcmSecretProtector(AesGcmSecretProtector.DefaultKeyFilePath());
        throw new PlatformNotSupportedException("本机凭据加密目前仅支持 Windows 与 Linux。");
    }
}
