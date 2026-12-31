using System.Security.Cryptography;

namespace HD2Mimnt.Infrastructure.Security;

/// <summary>Windows DPAPI（CurrentUser + 附加熵）保护，密文格式与历史版本完全一致。</summary>
public sealed class WindowsDpapiSecretProtector : ISecretProtector
{
    private const string UnsupportedMessage = "Windows DPAPI 凭据保护仅在 Windows 上可用。";

    public byte[] Protect(byte[] plaintext, byte[] entropy)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ArgumentNullException.ThrowIfNull(entropy);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(UnsupportedMessage);
        return ProtectedData.Protect(plaintext, entropy, DataProtectionScope.CurrentUser);
    }

    public byte[] Unprotect(byte[] ciphertext, byte[] entropy)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        ArgumentNullException.ThrowIfNull(entropy);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(UnsupportedMessage);
        if (AesGcmSecretProtector.HasMagic(ciphertext))
            throw new CryptographicException(
                "无法解密已保存的凭据：密文由 Linux 平台加密，当前 Windows 环境无法解密，请重新登录或重新输入。");
        return ProtectedData.Unprotect(ciphertext, entropy, DataProtectionScope.CurrentUser);
    }
}
