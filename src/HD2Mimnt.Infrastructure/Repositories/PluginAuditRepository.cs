using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Infrastructure.Data;
using Microsoft.Data.Sqlite;

namespace HD2Mimnt.Infrastructure.Repositories;

/// <summary>
/// 插件审计日志仓库：仅追加写入并维护按插件的哈希链。
/// 写入在实例级信号量内串行执行，避免并发请求拿到同一个链头哈希。
/// </summary>
public class PluginAuditRepository : IPluginAuditRepository
{
    private readonly HD2MimntDbContext _dbContext;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public PluginAuditRepository(HD2MimntDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task AddAsync(PluginAuditEntry entry, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entry.Id))
        {
            entry.Id = Guid.NewGuid().ToString("N");
        }

        if (string.IsNullOrWhiteSpace(entry.TraceId))
        {
            entry.TraceId = entry.Id;
        }

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);
            using var transaction = connection.BeginTransaction();

            var (prevHash, entryCount, headMissing) = await ReadChainHeadAsync(connection, transaction, entry.PluginId, cancellationToken);

            // 链头记录丢失但已有审计记录：多半是外部删除了链头（常伴随尾部截断）。
            // 续接前先落一条不可忽略的安全记录，避免下一次写入把异常“自愈”成校验通过
            if (headMissing && entryCount > 0)
            {
                var anomaly = new PluginAuditEntry
                {
                    PluginId = entry.PluginId,
                    TraceId = entry.TraceId,
                    Kind = PluginAuditKinds.Security,
                    Action = "audit.chain",
                    Summary = "审计链头记录缺失，可能存在删改；已从现存最后一条记录续接",
                    Status = PluginAuditStatuses.Blocked,
                    IsSensitive = true,
                    StartedAt = entry.StartedAt,
                    PrevHash = prevHash
                };
                anomaly.Hash = anomaly.ComputeHash();
                await InsertAsync(connection, transaction, anomaly, cancellationToken);
                prevHash = anomaly.Hash;
                entryCount++;
            }

            entry.PrevHash = prevHash;
            entry.Hash = entry.ComputeHash();

            await InsertAsync(connection, transaction, entry, cancellationToken);

            using (var head = connection.CreateCommand())
            {
                head.Transaction = transaction;
                head.CommandText = @"
                    INSERT INTO PluginAuditChainHeads (PluginId, EntryCount, HeadHash)
                    VALUES (@PluginId, @EntryCount, @HeadHash)
                    ON CONFLICT(PluginId) DO UPDATE SET
                        EntryCount = excluded.EntryCount,
                        HeadHash = excluded.HeadHash";
                head.Parameters.AddWithValue("@PluginId", entry.PluginId);
                head.Parameters.AddWithValue("@EntryCount", entryCount + 1);
                head.Parameters.AddWithValue("@HeadHash", entry.Hash);
                await head.ExecuteNonQueryAsync(cancellationToken);
            }

            transaction.Commit();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<List<PluginAuditEntry>> GetByPluginIdAsync(string pluginId, int limit = 0, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);
        using var command = connection.CreateCommand();
        var limitClause = limit > 0 ? " LIMIT @Limit" : string.Empty;
        command.CommandText = $@"
            SELECT Id, PluginId, TraceId, ParentId, Kind, Action, Summary, DetailJson, Status,
                   IsSensitive, IsRedacted, StartedAt, DurationMs, PrevHash, Hash
            FROM PluginAuditLog
            WHERE PluginId = @PluginId
            ORDER BY StartedAt DESC, rowid DESC{limitClause}";
        command.Parameters.AddWithValue("@PluginId", pluginId);
        if (limit > 0)
        {
            command.Parameters.AddWithValue("@Limit", limit);
        }

        var entries = new List<PluginAuditEntry>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(Map(reader));
        }

        return entries;
    }

    public async Task<List<PluginAuditEntry>> GetChainAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT Id, PluginId, TraceId, ParentId, Kind, Action, Summary, DetailJson, Status,
                   IsSensitive, IsRedacted, StartedAt, DurationMs, PrevHash, Hash
            FROM PluginAuditLog
            WHERE PluginId = @PluginId
            ORDER BY rowid ASC";
        command.Parameters.AddWithValue("@PluginId", pluginId);

        var entries = new List<PluginAuditEntry>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(Map(reader));
        }

        return entries;
    }

    public async Task<PluginAuditIntegrity> VerifyChainAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        var chain = await GetChainAsync(pluginId, cancellationToken);
        if (chain.Count == 0)
        {
            return PluginAuditIntegrity.Ok(0);
        }

        var expectedPrev = PluginAuditEntry.GenesisHash;
        for (var i = 0; i < chain.Count; i++)
        {
            var entry = chain[i];
            if (!string.Equals(entry.PrevHash, expectedPrev, StringComparison.Ordinal))
            {
                return PluginAuditIntegrity.Broken(chain.Count, i + 1, "审计记录链断裂：前序哈希不匹配");
            }

            var recomputed = entry.ComputeHash();
            if (!string.Equals(entry.Hash, recomputed, StringComparison.Ordinal))
            {
                return PluginAuditIntegrity.Broken(chain.Count, i + 1, "审计记录内容与哈希不一致");
            }

            expectedPrev = entry.Hash;
        }

        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);
        using var head = connection.CreateCommand();
        head.CommandText = "SELECT EntryCount, HeadHash FROM PluginAuditChainHeads WHERE PluginId = @PluginId";
        head.Parameters.AddWithValue("@PluginId", pluginId);
        using var reader = await head.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return PluginAuditIntegrity.Broken(chain.Count, null, "缺少审计链头记录，可能存在尾部删除");
        }

        var recordedCount = reader.GetInt64(0);
        var recordedHead = reader.GetString(1);
        if (recordedCount != chain.Count || !string.Equals(recordedHead, expectedPrev, StringComparison.Ordinal))
        {
            return PluginAuditIntegrity.Broken(chain.Count, null, "审计记录数量或链头与登记不一致，可能存在删改");
        }

        return PluginAuditIntegrity.Ok(chain.Count);
    }

    private static async Task InsertAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        PluginAuditEntry entry,
        CancellationToken cancellationToken)
    {
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = @"
            INSERT INTO PluginAuditLog
                (Id, PluginId, TraceId, ParentId, Kind, Action, Summary, DetailJson, Status,
                 IsSensitive, IsRedacted, StartedAt, DurationMs, PrevHash, Hash)
            VALUES
                (@Id, @PluginId, @TraceId, @ParentId, @Kind, @Action, @Summary, @DetailJson, @Status,
                 @IsSensitive, @IsRedacted, @StartedAt, @DurationMs, @PrevHash, @Hash)";
        insert.Parameters.AddWithValue("@Id", entry.Id);
        insert.Parameters.AddWithValue("@PluginId", entry.PluginId);
        insert.Parameters.AddWithValue("@TraceId", entry.TraceId);
        insert.Parameters.AddWithValue("@ParentId", (object?)entry.ParentId ?? DBNull.Value);
        insert.Parameters.AddWithValue("@Kind", entry.Kind);
        insert.Parameters.AddWithValue("@Action", entry.Action);
        insert.Parameters.AddWithValue("@Summary", entry.Summary);
        insert.Parameters.AddWithValue("@DetailJson", (object?)entry.DetailJson ?? DBNull.Value);
        insert.Parameters.AddWithValue("@Status", entry.Status);
        insert.Parameters.AddWithValue("@IsSensitive", entry.IsSensitive ? 1 : 0);
        insert.Parameters.AddWithValue("@IsRedacted", entry.IsRedacted ? 1 : 0);
        insert.Parameters.AddWithValue("@StartedAt", entry.StartedAt.ToUniversalTime().ToString("O"));
        insert.Parameters.AddWithValue("@DurationMs", entry.DurationMs);
        insert.Parameters.AddWithValue("@PrevHash", entry.PrevHash);
        insert.Parameters.AddWithValue("@Hash", entry.Hash);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// 读取链头。返回的第三项表示链头记录缺失但审计记录已存在（疑似外部删改）；
    /// 此时以最后一条记录的哈希与现存条数作为续接起点，由调用方落异常记录。
    /// </summary>
    private static async Task<(string PrevHash, long EntryCount, bool HeadMissing)> ReadChainHeadAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string pluginId,
        CancellationToken cancellationToken)
    {
        using var head = connection.CreateCommand();
        head.Transaction = transaction;
        head.CommandText = "SELECT EntryCount, HeadHash FROM PluginAuditChainHeads WHERE PluginId = @PluginId";
        head.Parameters.AddWithValue("@PluginId", pluginId);
        using (var reader = await head.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                return (reader.GetString(1), reader.GetInt64(0), false);
            }
        }

        // 链头缺失但已有记录（例如外部工具导入或外部删除）：从最后一条记录恢复链头，避免覆盖已有链
        using var tail = connection.CreateCommand();
        tail.Transaction = transaction;
        tail.CommandText = @"
            SELECT Hash FROM PluginAuditLog
            WHERE PluginId = @PluginId
            ORDER BY rowid DESC LIMIT 1";
        tail.Parameters.AddWithValue("@PluginId", pluginId);
        var tailHash = await tail.ExecuteScalarAsync(cancellationToken) as string;
        if (!string.IsNullOrEmpty(tailHash))
        {
            using var count = connection.CreateCommand();
            count.Transaction = transaction;
            count.CommandText = "SELECT COUNT(*) FROM PluginAuditLog WHERE PluginId = @PluginId";
            count.Parameters.AddWithValue("@PluginId", pluginId);
            var existing = Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken));
            return (tailHash, existing, true);
        }

        return (PluginAuditEntry.GenesisHash, 0, false);
    }

    private static PluginAuditEntry Map(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        PluginId = reader.GetString(1),
        TraceId = reader.GetString(2),
        ParentId = reader.IsDBNull(3) ? null : reader.GetString(3),
        Kind = reader.GetString(4),
        Action = reader.GetString(5),
        Summary = reader.GetString(6),
        DetailJson = reader.IsDBNull(7) ? null : reader.GetString(7),
        Status = reader.GetString(8),
        IsSensitive = reader.GetInt64(9) != 0,
        IsRedacted = reader.GetInt64(10) != 0,
        StartedAt = DateTime.Parse(reader.GetString(11)),
        DurationMs = reader.GetInt64(12),
        PrevHash = reader.GetString(13),
        Hash = reader.GetString(14)
    };
}
