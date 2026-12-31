using System.Security.Cryptography;
using System.Text;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Security;
using Microsoft.Data.Sqlite;

namespace HD2Mimnt.Infrastructure.Repositories;

/// <summary>
/// 平台凭据加密存储：加密实现按平台分派（Windows DPAPI / Linux AES-GCM），
/// 表结构与 Windows 历史密文保持兼容；跨平台恢复导致无法解密时抛含重试指引的 <see cref="CryptographicException"/>。
/// </summary>
public sealed class PlatformCredentialStore : IPlatformCredentialStore
{
    private readonly HD2MimntDbContext _database;
    private readonly ISecretProtector _protector;

    public PlatformCredentialStore(HD2MimntDbContext database)
        : this(database, SecretProtector.CreateDefault())
    {
    }

    public PlatformCredentialStore(HD2MimntDbContext database, ISecretProtector protector)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    private static byte[] Entropy(string platformId) => Encoding.UTF8.GetBytes("HD2Mimnt.PlatformCredentials.v1:" + platformId);

    public async Task SaveApiKeyAsync(string platformId, string apiKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platformId);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        var plaintext = Encoding.UTF8.GetBytes(apiKey);
        byte[] ciphertext;
        try { ciphertext = _protector.Protect(plaintext, Entropy(platformId)); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
        using var connection = await _database.OpenConnectionAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO PlatformCredentials (PlatformId, ProtectedApiKey) VALUES (@Platform, @Key) " +
            "ON CONFLICT(PlatformId) DO UPDATE SET ProtectedApiKey = excluded.ProtectedApiKey";
        command.Parameters.AddWithValue("@Platform", platformId);
        command.Parameters.Add("@Key", SqliteType.Blob).Value = ciphertext;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<string?> ReadApiKeyAsync(string platformId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platformId);
        using var connection = await _database.OpenConnectionAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProtectedApiKey FROM PlatformCredentials WHERE PlatformId = @Platform";
        command.Parameters.AddWithValue("@Platform", platformId);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        if (result == null || result is DBNull) return null;
        var plaintext = _protector.Unprotect((byte[])result, Entropy(platformId));
        try { return Encoding.UTF8.GetString(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public async Task DeleteApiKeyAsync(string platformId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platformId);
        using var connection = await _database.OpenConnectionAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM PlatformCredentials WHERE PlatformId = @Platform";
        command.Parameters.AddWithValue("@Platform", platformId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
