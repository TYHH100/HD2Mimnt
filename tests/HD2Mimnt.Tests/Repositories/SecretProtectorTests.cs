using System.Security.Cryptography;
using System.Text;
using HD2Mimnt.Infrastructure.Archive;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Repositories;
using HD2Mimnt.Infrastructure.Security;

namespace HD2Mimnt.Tests.Repositories;

public sealed class SecretProtectorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "HD2Mimnt-SecretTests-" + Guid.NewGuid().ToString("N"));
    private readonly string _keyPath;

    public SecretProtectorTests()
    {
        Directory.CreateDirectory(_root);
        _keyPath = Path.Combine(_root, "keys", "master.key");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private AesGcmSecretProtector Aes() => new(_keyPath);

    [Fact]
    public void AesGcm_RoundTrip_ReturnsOriginalPlaintext()
    {
        var protector = Aes();
        var entropy = Encoding.UTF8.GetBytes("HD2Mimnt.PlatformCredentials.v1:nexusmods");
        var plaintext = Encoding.UTF8.GetBytes("oauth-secret-中文");

        var ciphertext = protector.Protect(plaintext, entropy);

        Assert.True(AesGcmSecretProtector.HasMagic(ciphertext));
        Assert.DoesNotContain("oauth-secret", Encoding.UTF8.GetString(ciphertext));
        Assert.Equal(plaintext, protector.Unprotect(ciphertext, entropy));
    }

    [Fact]
    public void AesGcm_CreatesKeyFileWithRestrictedPermissions()
    {
        Aes().Protect(new byte[] { 1, 2, 3 }, Encoding.UTF8.GetBytes("purpose"));

        var key = File.ReadAllBytes(_keyPath);
        Assert.Equal(AesGcmSecretProtector.KeySize, key.Length);
        if (OperatingSystem.IsWindows()) return;
        var mode = File.GetUnixFileMode(_keyPath);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode & (
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute));
    }

    [Fact]
    public void AesGcm_SecondInstanceWithSameKeyFile_DecryptsCiphertext()
    {
        var entropy = Encoding.UTF8.GetBytes("purpose");
        var ciphertext = Aes().Protect(Encoding.UTF8.GetBytes("value"), entropy);

        Assert.Equal("value", Encoding.UTF8.GetString(Aes().Unprotect(ciphertext, entropy)));
    }

    [Fact]
    public void AesGcm_DifferentEntropy_FailsAuthentication()
    {
        var ciphertext = Aes().Protect(Encoding.UTF8.GetBytes("value"), Encoding.UTF8.GetBytes("platform-a"));

        var error = Assert.Throws<CryptographicException>(() =>
            Aes().Unprotect(ciphertext, Encoding.UTF8.GetBytes("platform-b")));
        Assert.Contains("重新登录", error.Message);
    }

    [Fact]
    public void AesGcm_TamperedCiphertext_FailsAuthentication()
    {
        var entropy = Encoding.UTF8.GetBytes("purpose");
        var ciphertext = Aes().Protect(Encoding.UTF8.GetBytes("value"), entropy);
        ciphertext[^1] ^= 0x5A;

        var error = Assert.Throws<CryptographicException>(() => Aes().Unprotect(ciphertext, entropy));
        Assert.Contains("校验失败", error.Message);
    }

    [Fact]
    public void AesGcm_DpapiBlob_FailsWithRecognizableMessage()
    {
        // DPAPI CurrentUser 密文以 01 00 00 00 + 固定 GUID 开头；Linux AES 实现必须识别为跨平台密文而非崩溃。
        var dpapiLike = Convert.FromHexString("01000000D08C9DDF0115D1118C7A00C04FC297EB00000000");

        var error = Assert.Throws<CryptographicException>(() =>
            Aes().Unprotect(dpapiLike, Encoding.UTF8.GetBytes("purpose")));
        Assert.Contains("Windows", error.Message);
        Assert.Contains("重新登录", error.Message);
    }

    [Fact]
    public void AesGcm_MissingKeyFile_UnprotectReportsMissingKey()
    {
        var entropy = Encoding.UTF8.GetBytes("purpose");
        var ciphertext = Aes().Protect(Encoding.UTF8.GetBytes("value"), entropy);
        File.Delete(_keyPath);

        var error = Assert.Throws<CryptographicException>(() =>
            Aes().Unprotect(ciphertext, entropy));
        Assert.Contains("主密钥缺失", error.Message);
    }

    [Fact]
    public void AesGcm_CorruptedKeyFileLength_FailsWithRecognizableMessage()
    {
        var entropy = Encoding.UTF8.GetBytes("purpose");
        var ciphertext = Aes().Protect(Encoding.UTF8.GetBytes("value"), entropy);
        File.WriteAllBytes(_keyPath, new byte[] { 1, 2, 3 });

        var error = Assert.Throws<CryptographicException>(() => Aes().Unprotect(ciphertext, entropy));
        Assert.Contains("损坏", error.Message);
    }

    [Fact]
    public void AesGcm_RejectsOtherPlatformCiphertextAsUnrecognized()
    {
        var protector = new WindowsDpapiSecretProtector();
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => protector.Protect(Encoding.UTF8.GetBytes("v"), Encoding.UTF8.GetBytes("e")));
            return;
        }

        var aesCiphertext = Aes().Protect(Encoding.UTF8.GetBytes("v"), Encoding.UTF8.GetBytes("e"));
        var error = Assert.Throws<CryptographicException>(() => protector.Unprotect(aesCiphertext, Encoding.UTF8.GetBytes("e")));
        Assert.Contains("Linux", error.Message);
    }

    [Fact]
    public async Task PlatformCredentialStore_WithAesGcm_SavesReadsAndDeletes()
    {
        var databasePath = Path.Combine(_root, "credentials.db");
        var protector = Aes();
        using (var database = new HD2MimntDbContext(databasePath))
        {
            await database.InitializeDatabaseAsync();
            var store = new PlatformCredentialStore(database, protector);
            await store.SaveApiKeyAsync("ayakamods", "tool-key-123");
            Assert.Equal("tool-key-123", await store.ReadApiKeyAsync("ayakamods"));
            Assert.Null(await store.ReadApiKeyAsync("nexusmods"));
            await store.DeleteApiKeyAsync("ayakamods");
            Assert.Null(await store.ReadApiKeyAsync("ayakamods"));
        }

        var bytes = await File.ReadAllBytesAsync(databasePath);
        Assert.DoesNotContain("tool-key-123", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public async Task PlatformCredentialStore_DifferentKeyFile_FailsWithReloginGuidance()
    {
        var databasePath = Path.Combine(_root, "credentials.db");
        using (var database = new HD2MimntDbContext(databasePath))
        {
            await database.InitializeDatabaseAsync();
            var store = new PlatformCredentialStore(database, new AesGcmSecretProtector(_keyPath));
            await store.SaveApiKeyAsync("nexusmods", "oauth-blob");
        }

        using (var reopened = new HD2MimntDbContext(databasePath))
        {
            await reopened.InitializeDatabaseAsync();
            var otherKey = Path.Combine(_root, "keys", "other.key");
            var store = new PlatformCredentialStore(reopened, new AesGcmSecretProtector(otherKey));
            var error = await Assert.ThrowsAsync<CryptographicException>(() => store.ReadApiKeyAsync("nexusmods"));
            Assert.Contains("重新登录", error.Message);
        }
    }

    [Fact]
    public void ArchivePasswordProtection_WithAesGcm_RoundTripsAndRejectsGarbage()
    {
        var protector = Aes();
        var encrypted = ArchivePasswordProtection.Protect("压缩包密码-中文", protector);

        Assert.DoesNotContain("压缩包密码", encrypted);
        Assert.Equal("压缩包密码-中文", ArchivePasswordProtection.Unprotect(encrypted, protector));

        var garbage = Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5 });
        Assert.Throws<CryptographicException>(() => ArchivePasswordProtection.Unprotect(garbage, protector));
    }
}
