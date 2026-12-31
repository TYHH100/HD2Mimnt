namespace HD2Mimnt.Infrastructure.Security;

/// <summary>
/// 本机凭据/密文保护端口：把调用方提供的熵（用途标识，如平台 ID）与明文绑定加密。
/// Windows 由 DPAPI CurrentUser 实现，Linux 由 AES-256-GCM + 本地主密钥文件实现；
/// 解密跨平台密文或损坏密文时抛 <see cref="System.Security.Cryptography.CryptographicException"/>，
/// 消息包含可展示给用户的重试指引（重新登录或重新输入）。
/// </summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] plaintext, byte[] entropy);

    byte[] Unprotect(byte[] ciphertext, byte[] entropy);
}
