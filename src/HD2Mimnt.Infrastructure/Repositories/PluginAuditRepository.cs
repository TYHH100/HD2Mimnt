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
    /// <summary>自动清理时每个插件保留的最新审计条数。</summary>
    public const int AutoRetentionCount = 2000;

    /// <summary>超过保留上限后再累积多少条触发一次自动清理。</summary>
    private const int AutoTrimInterval = 200;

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

            // 达到保留上限后按批次裁剪，避免审计表无限增长拖垮管理器
            if (entryCount + 1 >= AutoRetentionCount + AutoTrimInterval)
            {
                await TrimInternalAsync(connection, transaction, entry.PluginId, AutoRetentionCount, cancellationToken);
            }

            transaction.Commit();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<List<PluginAuditEntry>> GetByPluginIdAsync(string pluginId, int limit = 0, int offset = 0, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);
        using var command = connection.CreateCommand();
        // SQLite 的 OFFSET 必须搭配 LIMIT；limit <= 0 时用 LIMIT -1 表示不限制条数
        var limitClause = limit > 0 || offset > 0
            ? $" LIMIT {(limit > 0 ? "@Limit" : "-1")}{(offset > 0 ? " OFFSET @Offset" : string.Empty)}"
            : string.Empty;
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

        if (offset > 0)
        {
            command.Parameters.AddWithValue("@Offset", offset);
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

    public async Task<int> TrimAsync(string pluginId, int keepLatest, CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);
            using var transaction = connection.BeginTransaction();
            var removed = await TrimInternalAsync(connection, transaction, pluginId, keepLatest, cancellationToken);
            transaction.Commit();
            return removed;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// 在给定事务内裁剪旧记录并同步链头：保留段的第一条 PrevHash 成为新的链起点 BaseHash，
    /// 因此裁剪后剩余记录仍具备完整哈希链，后续外部删改依然能被完整性校验发现。
    /// </summary>
    private static async Task<int> TrimInternalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string pluginId,
        int keepLatest,
        CancellationToken cancellationToken)
    {
        using var count = connection.CreateCommand();
        count.Transaction = transaction;
        count.CommandText = "SELECT COUNT(*) FROM PluginAuditLog WHERE PluginId = @PluginId";
        count.Parameters.AddWithValue("@PluginId", pluginId);
        var total = Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken));
        if (total == 0 || (keepLatest > 0 && total <= keepLatest))
        {
            return 0;
        }

        if (keepLatest <= 0)
        {
            using var clear = connection.CreateCommand();
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM PluginAuditLog WHERE PluginId = @PluginId";
            clear.Parameters.AddWithValue("@PluginId", pluginId);
            await clear.ExecuteNonQueryAsync(cancellationToken);

            using var clearHead = connection.CreateCommand();
            clearHead.Transaction = transaction;
            clearHead.CommandText = "DELETE FROM PluginAuditChainHeads WHERE PluginId = @PluginId";
            clearHead.Parameters.AddWithValue("@PluginId", pluginId);
            await clearHead.ExecuteNonQueryAsync(cancellationToken);
            return (int)total;
        }

        var deleteCount = total - keepLatest;
        string? baseHash;
        using (var boundary = connection.CreateCommand())
        {
            boundary.Transaction = transaction;
            boundary.CommandText = @"
                SELECT PrevHash FROM PluginAuditLog
                WHERE PluginId = @PluginId
                ORDER BY rowid ASC LIMIT 1 OFFSET @Skip";
            boundary.Parameters.AddWithValue("@PluginId", pluginId);
            boundary.Parameters.AddWithValue("@Skip", deleteCount);
            baseHash = await boundary.ExecuteScalarAsync(cancellationToken) as string;
        }

        string? headHash;
        using (var tail = connection.CreateCommand())
        {
            tail.Transaction = transaction;
            tail.CommandText = @"
                SELECT Hash FROM PluginAuditLog
                WHERE PluginId = @PluginId
                ORDER BY rowid DESC LIMIT 1";
            tail.Parameters.AddWithValue("@PluginId", pluginId);
            headHash = await tail.ExecuteScalarAsync(cancellationToken) as string;
        }

        if (baseHash is null || headHash is null)
        {
            return 0;
        }

        using var remove = connection.CreateCommand();
        remove.Transaction = transaction;
        remove.CommandText = @"
            DELETE FROM PluginAuditLog
            WHERE rowid IN (
                SELECT rowid FROM PluginAuditLog
                WHERE PluginId = @PluginId
                ORDER BY rowid ASC LIMIT @DeleteCount)";
        remove.Parameters.AddWithValue("@PluginId", pluginId);
        remove.Parameters.AddWithValue("@DeleteCount", deleteCount);
        await remove.ExecuteNonQueryAsync(cancellationToken);

        using var head = connection.CreateCommand();
        head.Transaction = transaction;
        head.CommandText = @"
            INSERT INTO PluginAuditChainHeads (PluginId, EntryCount, HeadHash, BaseHash)
            VALUES (@PluginId, @EntryCount, @HeadHash, @BaseHash)
            ON CONFLICT(PluginId) DO UPDATE SET
                EntryCount = excluded.EntryCount,
                HeadHash = excluded.HeadHash,
                BaseHash = excluded.BaseHash";
        head.Parameters.AddWithValue("@PluginId", pluginId);
        head.Parameters.AddWithValue("@EntryCount", keepLatest);
        head.Parameters.AddWithValue("@HeadHash", headHash);
        head.Parameters.AddWithValue("@BaseHash", baseHash);
        await head.ExecuteNonQueryAsync(cancellationToken);

        return (int)deleteCount;
    }

    public async Task<PluginAuditIntegrity> VerifyChainAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        // 流式逐行校验：不把整条链（含详情文本）一次性装入内存，避免海量审计记录拖垮管理器
        var expectedPrev = PluginAuditEntry.GenesisHash;
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);
        using (var baseHead = connection.CreateCommand())
        {
            baseHead.CommandText = "SELECT BaseHash FROM PluginAuditChainHeads WHERE PluginId = @PluginId";
            baseHead.Parameters.AddWithValue("@PluginId", pluginId);
            using var baseReader = await baseHead.ExecuteReaderAsync(cancellationToken);
            if (await baseReader.ReadAsync(cancellationToken))
            {
                expectedPrev = baseReader.GetString(0);
            }
        }

        var count = 0;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = @"
                SELECT Id, PluginId, TraceId, ParentId, Kind, Action, Summary, DetailJson, Status,
                       IsSensitive, IsRedacted, StartedAt, DurationMs, PrevHash, Hash
                FROM PluginAuditLog
                WHERE PluginId = @PluginId
                ORDER BY rowid ASC";
            command.Parameters.AddWithValue("@PluginId", pluginId);
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var entry = Map(reader);
                count++;
                if (!string.Equals(entry.PrevHash, expectedPrev, StringComparison.Ordinal))
                {
                    return PluginAuditIntegrity.Broken(count, count, "审计记录链断裂：前序哈希不匹配");
                }

                var recomputed = entry.ComputeHash();
                if (!string.Equals(entry.Hash, recomputed, StringComparison.Ordinal))
                {
                    return PluginAuditIntegrity.Broken(count, count, "审计记录内容与哈希不一致");
                }

                expectedPrev = entry.Hash;
            }
        }

        if (count == 0)
        {
            return PluginAuditIntegrity.Ok(0);
        }

        using var head = connection.CreateCommand();
        head.CommandText = "SELECT EntryCount, HeadHash FROM PluginAuditChainHeads WHERE PluginId = @PluginId";
        head.Parameters.AddWithValue("@PluginId", pluginId);
        using var headReader = await head.ExecuteReaderAsync(cancellationToken);
        if (!await headReader.ReadAsync(cancellationToken))
        {
            return PluginAuditIntegrity.Broken(count, null, "缺少审计链头记录，可能存在尾部删除");
        }

        var recordedCount = headReader.GetInt64(0);
        var recordedHead = headReader.GetString(1);
        if (recordedCount != count || !string.Equals(recordedHead, expectedPrev, StringComparison.Ordinal))
        {
            return PluginAuditIntegrity.Broken(count, null, "审计记录数量或链头与登记不一致，可能存在删改");
        }

        return PluginAuditIntegrity.Ok(count);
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
