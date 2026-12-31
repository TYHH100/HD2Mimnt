using System.Security.Cryptography;
using System.Text;
using HD2Mimnt.Infrastructure.Security;

namespace HD2Mimnt.Infrastructure.Archive;

/// <summary>
/// 归档密码库的本地加密：经 <see cref="ISecretProtector"/> 按平台加密（Windows DPAPI / Linux AES-GCM），
/// 设置库中只保存 Base64 密文；跨平台恢复或密文损坏时抛出可识别的 <see cref="CryptographicException"/>。
/// </summary>
public static class ArchivePasswordProtection
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("HD2Mimnt.ArchivePasswords.v1");
    private static readonly Lazy<ISecretProtector> Default = new(SecretProtector.CreateDefault);

    public static string Protect(string value) => Protect(value, Default.Value);

    public static string Unprotect(string value) => Unprotect(value, Default.Value);

    /// <summary>显式指定保护实现（测试或多进程隔离场景使用）。</summary>
    public static string Protect(string value, ISecretProtector protector)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        try { return Convert.ToBase64String(protector.Protect(bytes, Entropy)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>显式指定保护实现（测试或多进程隔离场景使用）。</summary>
    public static string Unprotect(string value, ISecretProtector protector)
    {
        var bytes = protector.Unprotect(Convert.FromBase64String(value), Entropy);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
