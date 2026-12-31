using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Infrastructure.Data;
using Microsoft.Data.Sqlite;

namespace HD2Mimnt.Infrastructure.Repositories;

/// <summary>
/// Repository implementation for AI provider configuration management.
/// ApiKey 经 IPlatformCredentialStore 本机加密（Windows DPAPI / Linux AES-GCM）保存，数据库 ApiKey 列恒为 NULL；
/// 读取时若发现旧版本遗留的明文密钥，自动迁移到加密存储并清除列值。
/// </summary>
public class AIProviderConfigRepository : IAIProviderConfigRepository
{
    private const string CredentialPrefix = "ai-provider:";

    private readonly HD2MimntDbContext _dbContext;
    private readonly IPlatformCredentialStore _credentialStore;

    public AIProviderConfigRepository(HD2MimntDbContext dbContext, IPlatformCredentialStore credentialStore)
    {
        _dbContext = dbContext;
        _credentialStore = credentialStore;
    }

    private static string CredentialId(string providerId) => CredentialPrefix + providerId;

    /// <summary>
    /// 启动时无条件迁移所有旧明文密钥。懒迁移只在读取对应 provider 时触发，
    /// 升级后从不打开 AI 设置页的话，数据库备份里仍会携带明文密钥。
    /// </summary>
    public async Task<int> MigrateAllPlainKeysAsync(CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        var pending = new List<(string Id, string PlainKey)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Id, ApiKey FROM AIProviderConfigs WHERE ApiKey IS NOT NULL AND ApiKey <> ''";
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                pending.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach (var (id, plainKey) in pending)
        {
            await _credentialStore.SaveApiKeyAsync(CredentialId(id), plainKey, cancellationToken);
            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE AIProviderConfigs SET ApiKey = NULL WHERE Id = @Id";
            update.Parameters.AddWithValue("@Id", id);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        return pending.Count;
    }

    public async Task<AIProviderConfig?> GetActiveProviderAsync(CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM AIProviderConfigs WHERE IsEnabled = 1 LIMIT 1";

        AIProviderConfig? config = null;
        using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                config = MapToAIProviderConfig(reader);
            }
        }

        return config is null ? null : await LoadApiKeyAsync(connection, config, cancellationToken);
    }

    public async Task<List<AIProviderConfig>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM AIProviderConfigs ORDER BY Name";

        var configs = new List<AIProviderConfig>();
        using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                configs.Add(MapToAIProviderConfig(reader));
            }
        }

        foreach (var config in configs)
        {
            await LoadApiKeyAsync(connection, config, cancellationToken);
        }

        return configs;
    }

    public async Task<AIProviderConfig?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM AIProviderConfigs WHERE Id = @Id";
        command.Parameters.AddWithValue("@Id", id);

        AIProviderConfig? config = null;
        using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                config = MapToAIProviderConfig(reader);
            }
        }

        return config is null ? null : await LoadApiKeyAsync(connection, config, cancellationToken);
    }

    public async Task<bool> ExistsAsync(string id, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM AIProviderConfigs WHERE Id = @Id";
        command.Parameters.AddWithValue("@Id", id);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(result) > 0;
    }

    public async Task AddAsync(AIProviderConfig config, CancellationToken cancellationToken = default)
    {
        await SaveCredentialAsync(config.Id, config.ApiKey, cancellationToken);

        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT INTO AIProviderConfigs
            (Id, Name, Type, ApiEndpoint, ApiKey, Model, IsEnabled, MaxTokens, Temperature, EnableThinking, ThinkingEffort, CreatedAt, ModifiedAt)
            VALUES
            (@Id, @Name, @Type, @ApiEndpoint, @ApiKey, @Model, @IsEnabled, @MaxTokens, @Temperature, @EnableThinking, @ThinkingEffort, @CreatedAt, @ModifiedAt)";

        AddParameters(command, config);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateAsync(AIProviderConfig config, CancellationToken cancellationToken = default)
    {
        config.ModifiedAt = DateTime.UtcNow;

        // 编辑时未重新填写密钥（空值）则保留既有凭据
        await SaveCredentialAsync(config.Id, config.ApiKey, cancellationToken);

        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE AIProviderConfigs SET
                Name = @Name,
                Type = @Type,
                ApiEndpoint = @ApiEndpoint,
                ApiKey = @ApiKey,
                Model = @Model,
                IsEnabled = @IsEnabled,
                MaxTokens = @MaxTokens,
                Temperature = @Temperature,
                EnableThinking = @EnableThinking,
                ThinkingEffort = @ThinkingEffort,
                ModifiedAt = @ModifiedAt
            WHERE Id = @Id";

        AddParameters(command, config);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        await _credentialStore.DeleteApiKeyAsync(CredentialId(id), cancellationToken);

        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM AIProviderConfigs WHERE Id = @Id";
        command.Parameters.AddWithValue("@Id", id);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetActiveProviderAsync(string id, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        // 单条语句切换，避免取消或异常停在“全部禁用”的中间状态。
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE AIProviderConfigs SET IsEnabled = CASE WHEN Id = @Id THEN 1 ELSE 0 END";
        command.Parameters.AddWithValue("@Id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task SaveCredentialAsync(string providerId, string? apiKey, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) return;
        await _credentialStore.SaveApiKeyAsync(CredentialId(providerId), apiKey, cancellationToken);
    }

    /// <summary>读取密钥；发现旧版本明文列值时迁移到加密存储并清除列值（幂等）。</summary>
    private async Task<AIProviderConfig> LoadApiKeyAsync(SqliteConnection connection, AIProviderConfig config, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(config.ApiKey))
        {
            await _credentialStore.SaveApiKeyAsync(CredentialId(config.Id), config.ApiKey, cancellationToken);
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE AIProviderConfigs SET ApiKey = NULL WHERE Id = @Id";
                command.Parameters.AddWithValue("@Id", config.Id);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        config.ApiKey = await _credentialStore.ReadApiKeyAsync(CredentialId(config.Id), cancellationToken);
        return config;
    }

    private static AIProviderConfig MapToAIProviderConfig(SqliteDataReader reader)
    {
        return new AIProviderConfig
        {
            Id = reader.GetString(reader.GetOrdinal("Id")),
            Name = reader.GetString(reader.GetOrdinal("Name")),
            Type = (AIProviderType)reader.GetInt32(reader.GetOrdinal("Type")),
            ApiEndpoint = reader.GetString(reader.GetOrdinal("ApiEndpoint")),
            // ApiKey 列仅作旧明文迁移来源；正常路径恒为 NULL
            ApiKey = reader.IsDBNull(reader.GetOrdinal("ApiKey")) ? null : reader.GetString(reader.GetOrdinal("ApiKey")),
            Model = reader.IsDBNull(reader.GetOrdinal("Model")) ? null : reader.GetString(reader.GetOrdinal("Model")),
            IsEnabled = reader.GetInt32(reader.GetOrdinal("IsEnabled")) == 1,
            MaxTokens = reader.GetInt32(reader.GetOrdinal("MaxTokens")),
            Temperature = reader.GetDouble(reader.GetOrdinal("Temperature")),
            EnableThinking = reader.GetInt32(reader.GetOrdinal("EnableThinking")) == 1,
            ThinkingEffort = reader.GetString(reader.GetOrdinal("ThinkingEffort")),
            CreatedAt = DateTime.Parse(reader.GetString(reader.GetOrdinal("CreatedAt"))),
            ModifiedAt = reader.IsDBNull(reader.GetOrdinal("ModifiedAt")) ? null : DateTime.Parse(reader.GetString(reader.GetOrdinal("ModifiedAt")))
        };
    }

    private static void AddParameters(SqliteCommand command, AIProviderConfig config)
    {
        command.Parameters.AddWithValue("@Id", config.Id);
        command.Parameters.AddWithValue("@Name", config.Name);
        command.Parameters.AddWithValue("@Type", (int)config.Type);
        command.Parameters.AddWithValue("@ApiEndpoint", config.ApiEndpoint);
        // 密钥只进 DPAPI 凭据存储，数据库列恒为 NULL
        command.Parameters.AddWithValue("@ApiKey", DBNull.Value);
        command.Parameters.AddWithValue("@Model", (object?)config.Model ?? DBNull.Value);
        command.Parameters.AddWithValue("@IsEnabled", config.IsEnabled ? 1 : 0);
        command.Parameters.AddWithValue("@MaxTokens", config.MaxTokens);
        command.Parameters.AddWithValue("@Temperature", config.Temperature);
        command.Parameters.AddWithValue("@EnableThinking", config.EnableThinking ? 1 : 0);
        command.Parameters.AddWithValue("@ThinkingEffort", string.IsNullOrWhiteSpace(config.ThinkingEffort) ? "medium" : config.ThinkingEffort);
        command.Parameters.AddWithValue("@CreatedAt", config.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("@ModifiedAt", config.ModifiedAt?.ToString("O") ?? (object)DBNull.Value);
    }
}
