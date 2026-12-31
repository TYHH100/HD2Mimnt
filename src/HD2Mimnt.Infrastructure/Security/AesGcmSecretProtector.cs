using System.Security.Cryptography;

namespace HD2Mimnt.Infrastructure.Security;

/// <summary>
/// Linux 本机凭据保护：AES-256-GCM + 权限受限的本地主密钥文件
/// （默认 <c>~/.local/share/HD2Mimnt/keys/master.key</c>，尊重 <c>XDG_DATA_HOME</c>）。
/// 密文布局：magic <c>HGCM</c>(4) + 版本(1) + nonce(12) + tag(16) + ciphertext；
/// 调用方传入的熵（平台 ID 等）作为 AAD，密文被挪到其它用途或跨平台复制时认证失败。
/// 历史 Windows DPAPI 密文（无 magic）和无 magic 的损坏数据抛出可识别的 <see cref="CryptographicException"/>。
/// </summary>
public sealed class AesGcmSecretProtector : ISecretProtector
{
    private static readonly byte[] Magic = "HGCM"u8.ToArray();
    private const byte CurrentVersion = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = 4 + 1 + NonceSize + TagSize;
    public const int KeySize = 32;

    private readonly object _gate = new();
    private byte[]? _key;

    public AesGcmSecretProtector(string keyFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyFilePath);
        KeyFilePath = keyFilePath;
    }

    /// <summary>主密钥文件完整路径。</summary>
    public string KeyFilePath { get; }

    /// <summary>默认密钥位置：<c>$XDG_DATA_HOME/HD2Mimnt/keys/master.key</c>，未设置时为 <c>~/.local/share/HD2Mimnt/keys/master.key</c>。</summary>
    public static string DefaultKeyFilePath()
    {
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrWhiteSpace(dataHome))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
                throw new InvalidOperationException("无法确定凭据主密钥的默认保存位置：未找到用户主目录。");
            dataHome = Path.Combine(home, ".local", "share");
        }
        return Path.Combine(dataHome, "HD2Mimnt", "keys", "master.key");
    }

    /// <summary>判断密文是否为本实现产出的格式。</summary>
    public static bool HasMagic(ReadOnlySpan<byte> data)
        => data.Length >= Magic.Length && data[..Magic.Length].SequenceEqual(Magic);

    public byte[] Protect(byte[] plaintext, byte[] entropy)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ArgumentNullException.ThrowIfNull(entropy);
        var key = GetOrCreateKey();
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var payload = new byte[plaintext.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plaintext, payload, tag, entropy);
        }

        var output = new byte[HeaderSize + payload.Length];
        var offset = 0;
        Magic.CopyTo(output, offset); offset += Magic.Length;
        output[offset++] = CurrentVersion;
        nonce.CopyTo(output, offset); offset += NonceSize;
        tag.CopyTo(output, offset); offset += TagSize;
        payload.CopyTo(output, offset);
        return output;
    }

    public byte[] Unprotect(byte[] ciphertext, byte[] entropy)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        ArgumentNullException.ThrowIfNull(entropy);
        if (!HasMagic(ciphertext))
            throw new CryptographicException(
                "无法解密已保存的凭据：密文不是当前平台的加密格式（可能由 Windows DPAPI 保存或已损坏），请重新登录或重新输入。");
        if (ciphertext.Length < HeaderSize)
            throw new CryptographicException("已保存的凭据密文不完整，请重新登录或重新输入。");
        if (ciphertext[Magic.Length] != CurrentVersion)
            throw new CryptographicException("已保存的凭据密文版本不受支持，请重新登录或重新输入。");

        var nonce = ciphertext.AsSpan(Magic.Length + 1, NonceSize);
        var tag = ciphertext.AsSpan(Magic.Length + 1 + NonceSize, TagSize);
        var payload = ciphertext.AsSpan(HeaderSize);
        var plaintext = new byte[payload.Length];
        var key = LoadExistingKey();
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, payload, tag, plaintext, entropy);
            return plaintext;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new CryptographicException("已保存的凭据校验失败（主密钥不匹配或数据损坏），请重新登录或重新输入。");
        }
    }

    private byte[] GetOrCreateKey()
    {
        lock (_gate)
        {
            if (_key is not null) return _key;
            var directory = Path.GetDirectoryName(KeyFilePath);
            if (!string.IsNullOrEmpty(directory)) EnsureDirectory(directory);
            _key = TryCreateKeyFile() ?? ReadAndValidateKeyFile();
            return _key;
        }
    }

    private byte[] LoadExistingKey()
    {
        lock (_gate)
        {
            if (_key is not null) return _key;
            if (!File.Exists(KeyFilePath))
                throw new CryptographicException("无法解密已保存的凭据：本机凭据主密钥缺失，请重新登录或重新输入。");
            _key = ReadAndValidateKeyFile();
            return _key;
        }
    }

    private static void EnsureDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        if (OperatingSystem.IsWindows()) return;
        // 密钥目录仅本人可访问；已存在且权限更宽时收紧。
        try { File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private byte[]? TryCreateKeyFile()
    {
        if (File.Exists(KeyFilePath)) return null;
        var key = RandomNumberGenerator.GetBytes(KeySize);
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.WriteThrough,
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(KeyFilePath, options))
            {
                stream.Write(key);
                stream.Flush(flushToDisk: true);
            }
            return key;
        }
        catch (IOException) when (File.Exists(KeyFilePath))
        {
            // 其它进程并发创建了密钥文件：丢弃本次生成值，改用已有密钥。
            CryptographicOperations.ZeroMemory(key);
            return null;
        }
    }

    private byte[] ReadAndValidateKeyFile()
    {
        if (!OperatingSystem.IsWindows())
        {
            // 已存在密钥文件权限过宽时收紧（best-effort）。
            try { File.SetUnixFileMode(KeyFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        byte[] key;
        try
        {
            key = File.ReadAllBytes(KeyFilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CryptographicException("无法读取本机凭据主密钥，请重新登录或重新输入。", ex);
        }

        if (key.Length != KeySize)
            throw new CryptographicException("本机凭据主密钥文件已损坏（长度不正确），请重新登录或重新输入。");
        return key;
    }
}
