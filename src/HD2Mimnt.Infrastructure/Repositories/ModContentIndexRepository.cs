using System.Globalization;
using HD2Mimnt.Core.Analysis;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Infrastructure.Data;
using Microsoft.Data.Sqlite;

namespace HD2Mimnt.Infrastructure.Repositories;

/// <summary>
/// ModContentEntries / ModContentIndexStates / ModContentPatchFiles 表仓储：短连接读写，
/// 按模组与补丁文件增量维护统一内容索引；读取状态时清理已删除模组的孤儿行。
/// </summary>
public sealed class ModContentIndexRepository(HD2MimntDbContext dbContext) : IModContentIndexRepository
{
    private const string SelectEntriesSql =
        "SELECT ModId, Kind, TypeId, ResourceId, RelativePath, DataSize, StreamSize, GpuSize, UnitVersion, DataOffset FROM ModContentEntries";

    private const string InsertEntrySql = """
        INSERT INTO ModContentEntries (ModId, Kind, TypeId, ResourceId, RelativePath, DataSize, StreamSize, GpuSize, UnitVersion, DataOffset)
        VALUES ($ModId, $Kind, $TypeId, $ResourceId, $RelativePath, $DataSize, $StreamSize, $GpuSize, $UnitVersion, $DataOffset)
        """;

    public async Task<IReadOnlyDictionary<Guid, ModContentIndexState>> GetAllStatesAsync(
        CancellationToken cancellationToken = default)
    {
        using var connection = await dbContext.OpenConnectionAsync(cancellationToken);
        using var transaction = connection.BeginTransaction(deferred: true);
        // 先清理模组已删除的孤儿行再读取，返回结果不能包含即将被删除的行。
        foreach (var table in new[] { "ModContentEntries", "ModContentIndexStates", "ModContentPatchFiles" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var prune = connection.CreateCommand();
            prune.Transaction = transaction;
            prune.CommandText = $"DELETE FROM {table} WHERE ModId NOT IN (SELECT Id FROM Mods)";
            await prune.ExecuteNonQueryAsync(cancellationToken);
        }
        var states = new Dictionary<Guid, ModContentIndexState>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                "SELECT ModId, Stamp, IndexedAtUtc, Warning FROM ModContentIndexStates";
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var state = new ModContentIndexState
                {
                    ModId = Guid.Parse(reader.GetString(0)),
                    Stamp = reader.GetString(1),
                    IndexedAtUtc = DateTime.Parse(reader.GetString(2), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind).ToUniversalTime(),
                    Warning = reader.IsDBNull(3) ? null : reader.GetString(3)
                };
                states[state.ModId] = state;
            }
        }
        transaction.Commit();
        return states;
    }

    public async Task<IReadOnlyDictionary<(Guid ModId, string RelativePath), ModContentPatchFileState>>
        GetPatchFileStatesAsync(CancellationToken cancellationToken = default)
    {
        using var connection = await dbContext.OpenConnectionAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT ModId, RelativePath, Length, ModifiedUtc, CreatedUtc FROM ModContentPatchFiles";
        var states = new Dictionary<(Guid, string), ModContentPatchFileState>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var state = new ModContentPatchFileState(
                Guid.Parse(reader.GetString(0)),
                reader.GetString(1),
                reader.GetInt64(2),
                ParseUtc(reader.GetString(3)),
                ParseUtc(reader.GetString(4)));
            states[(state.ModId, state.RelativePath)] = state;
        }
        return states;
    }

    public async Task<IReadOnlyList<PatchResourceEntry>?> GetPatchResourcesAsync(Guid modId, string relativePath,
        CancellationToken cancellationToken = default)
    {
        using var connection = await dbContext.OpenConnectionAsync(cancellationToken);
        using (var exists = connection.CreateCommand())
        {
            exists.CommandText =
                "SELECT 1 FROM ModContentPatchFiles WHERE ModId = $ModId AND RelativePath = $RelativePath";
            exists.Parameters.AddWithValue("$ModId", modId.ToString());
            exists.Parameters.AddWithValue("$RelativePath", relativePath);
            if (await exists.ExecuteScalarAsync(cancellationToken) is null) return null;
        }
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT ResourceId, TypeId, DataSize, StreamSize, GpuSize, UnitVersion, DataOffset FROM ModContentEntries
            WHERE ModId = $ModId AND RelativePath = $RelativePath AND Kind = 0
            ORDER BY RelativePath, TypeId, ResourceId
            """;
        command.Parameters.AddWithValue("$ModId", modId.ToString());
        command.Parameters.AddWithValue("$RelativePath", relativePath);
        var results = new List<PatchResourceEntry>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new(
                UInt64Parse(reader.GetString(0)),
                UInt64Parse(reader.GetString(1)),
                ToUInt32(reader, 2),
                ToUInt32(reader, 3),
                ToUInt32(reader, 4),
                reader.IsDBNull(5) ? null : ToUInt32(reader, 5))
            {
                DataOffset = ToUInt64(reader, 6)
            });
        }
        return results;
    }

    public Task ReplaceModAsync(Guid modId, IReadOnlyList<ModContentEntry> entries, ModContentIndexState state,
        CancellationToken cancellationToken = default)
        => ReplaceAllInternalAsync(modId, entries, state, cancellationToken);

    public async Task ReplaceFilesAndStateAsync(Guid modId, IReadOnlyList<ModContentEntry> fileEntries,
        ModContentIndexState state, CancellationToken cancellationToken = default)
    {
        using var connection = await dbContext.OpenConnectionAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await DeleteEntriesAsync(connection, transaction, modId, relativePath: null, kind: 1, cancellationToken);
        await InsertEntriesAsync(connection, transaction, modId, fileEntries, cancellationToken);
        await UpsertStateAsync(connection, transaction, state, cancellationToken);
        transaction.Commit();
    }

    public async Task UpsertPatchAsync(Guid modId, string relativePath, ModContentPatchFileState fileState,
        IReadOnlyList<PatchResourceEntry> resources, CancellationToken cancellationToken = default)
    {
        using var connection = await dbContext.OpenConnectionAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await DeleteEntriesAsync(connection, transaction, modId, relativePath, kind: 0, cancellationToken);
        var entries = resources.Select(resource => ModContentScanner.ToPatchEntry(relativePath, resource)).ToArray();
        await InsertEntriesAsync(connection, transaction, modId, entries, cancellationToken);
        using (var upsert = connection.CreateCommand())
        {
            upsert.Transaction = transaction;
            upsert.CommandText = """
                INSERT INTO ModContentPatchFiles (ModId, RelativePath, Length, ModifiedUtc, CreatedUtc)
                VALUES ($ModId, $RelativePath, $Length, $ModifiedUtc, $CreatedUtc)
                ON CONFLICT(ModId, RelativePath) DO UPDATE SET
                    Length=excluded.Length, ModifiedUtc=excluded.ModifiedUtc, CreatedUtc=excluded.CreatedUtc
                """;
            upsert.Parameters.AddWithValue("$ModId", modId.ToString());
            upsert.Parameters.AddWithValue("$RelativePath", relativePath);
            upsert.Parameters.AddWithValue("$Length", fileState.Length);
            upsert.Parameters.AddWithValue("$ModifiedUtc", fileState.ModifiedUtc.ToString("O"));
            upsert.Parameters.AddWithValue("$CreatedUtc", fileState.CreatedUtc.ToString("O"));
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }
        transaction.Commit();
    }

    public async Task DeletePatchAsync(Guid modId, string relativePath, CancellationToken cancellationToken = default)
    {
        using var connection = await dbContext.OpenConnectionAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await DeleteEntriesAsync(connection, transaction, modId, relativePath, kind: 0, cancellationToken);
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM ModContentPatchFiles WHERE ModId = $ModId AND RelativePath = $RelativePath";
            delete.Parameters.AddWithValue("$ModId", modId.ToString());
            delete.Parameters.AddWithValue("$RelativePath", relativePath);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        transaction.Commit();
    }

    private async Task ReplaceAllInternalAsync(Guid modId, IReadOnlyList<ModContentEntry> entries,
        ModContentIndexState state, CancellationToken cancellationToken)
    {
        using var connection = await dbContext.OpenConnectionAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await DeleteEntriesAsync(connection, transaction, modId, relativePath: null, kind: null, cancellationToken);
        await InsertEntriesAsync(connection, transaction, modId, entries, cancellationToken);
        using (var deletePatches = connection.CreateCommand())
        {
            deletePatches.Transaction = transaction;
            deletePatches.CommandText = "DELETE FROM ModContentPatchFiles WHERE ModId = $ModId";
            deletePatches.Parameters.AddWithValue("$ModId", modId.ToString());
            await deletePatches.ExecuteNonQueryAsync(cancellationToken);
        }
        await UpsertStateAsync(connection, transaction, state, cancellationToken);
        transaction.Commit();
    }

    private static async Task DeleteEntriesAsync(SqliteConnection connection, SqliteTransaction transaction,
        Guid modId, string? relativePath, int? kind, CancellationToken cancellationToken)
    {
        using var delete = connection.CreateCommand();
        delete.Transaction = transaction;
        var sql = "DELETE FROM ModContentEntries WHERE ModId = $ModId";
        delete.Parameters.AddWithValue("$ModId", modId.ToString());
        if (relativePath != null)
        {
            sql += " AND RelativePath = $RelativePath";
            delete.Parameters.AddWithValue("$RelativePath", relativePath);
        }
        if (kind is { } kindValue)
        {
            sql += " AND Kind = $Kind";
            delete.Parameters.AddWithValue("$Kind", kindValue);
        }
        delete.CommandText = sql;
        await delete.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertEntriesAsync(SqliteConnection connection, SqliteTransaction transaction,
        Guid modId, IReadOnlyList<ModContentEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0) return;
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = InsertEntrySql;
        var pModId = insert.Parameters.Add("$ModId", SqliteType.Text);
        var pKind = insert.Parameters.Add("$Kind", SqliteType.Integer);
        var pTypeId = insert.Parameters.Add("$TypeId", SqliteType.Text);
        var pResourceId = insert.Parameters.Add("$ResourceId", SqliteType.Text);
        var pRelativePath = insert.Parameters.Add("$RelativePath", SqliteType.Text);
        var pDataSize = insert.Parameters.Add("$DataSize", SqliteType.Integer);
        var pStreamSize = insert.Parameters.Add("$StreamSize", SqliteType.Integer);
        var pGpuSize = insert.Parameters.Add("$GpuSize", SqliteType.Integer);
        var pUnitVersion = insert.Parameters.Add("$UnitVersion", SqliteType.Integer);
        var pDataOffset = insert.Parameters.Add("$DataOffset", SqliteType.Integer);
        var modIdText = modId.ToString();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pModId.Value = modIdText;
            pKind.Value = (int)entry.Kind;
            pTypeId.Value = (object?)entry.TypeId ?? DBNull.Value;
            pResourceId.Value = (object?)entry.ResourceId ?? DBNull.Value;
            pRelativePath.Value = entry.RelativePath;
            pDataSize.Value = entry.DataSize;
            pStreamSize.Value = entry.StreamSize;
            pGpuSize.Value = entry.GpuSize;
            pUnitVersion.Value = (object?)entry.UnitVersion ?? DBNull.Value;
            pDataOffset.Value = (long)entry.DataOffset;
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task UpsertStateAsync(SqliteConnection connection, SqliteTransaction transaction,
        ModContentIndexState state, CancellationToken cancellationToken)
    {
        using var upsert = connection.CreateCommand();
        upsert.Transaction = transaction;
        upsert.CommandText = """
            INSERT INTO ModContentIndexStates (ModId, Stamp, IndexedAtUtc, Warning)
            VALUES ($ModId, $Stamp, $IndexedAtUtc, $Warning)
            ON CONFLICT(ModId) DO UPDATE SET
                Stamp=excluded.Stamp, IndexedAtUtc=excluded.IndexedAtUtc, Warning=excluded.Warning
            """;
        upsert.Parameters.AddWithValue("$ModId", state.ModId.ToString());
        upsert.Parameters.AddWithValue("$Stamp", state.Stamp);
        upsert.Parameters.AddWithValue("$IndexedAtUtc", state.IndexedAtUtc.ToString("O"));
        upsert.Parameters.AddWithValue("$Warning", (object?)state.Warning ?? DBNull.Value);
        await upsert.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task<IReadOnlyList<ModContentEntry>> FindByResourceIdPrefixAsync(string prefix,
        CancellationToken cancellationToken = default)
        => QueryAsync("""
            SELECT ModId, Kind, TypeId, ResourceId, RelativePath, DataSize, StreamSize, GpuSize, UnitVersion, DataOffset
            FROM ModContentEntries
            WHERE Kind = 0 AND ResourceId IS NOT NULL AND ResourceId LIKE $Pattern
            """, command => command.Parameters.AddWithValue("$Pattern", prefix + "%"), cancellationToken);

    public Task<IReadOnlyList<ModContentEntry>> FindByTypeIdsAsync(IReadOnlyCollection<string> typeIds,
        CancellationToken cancellationToken = default)
    {
        if (typeIds.Count == 0) return Task.FromResult<IReadOnlyList<ModContentEntry>>([]);
        return QueryByIdsAsync("TypeId", typeIds, 0, cancellationToken);
    }

    public Task<IReadOnlyList<ModContentEntry>> GetByModAsync(Guid modId,
        CancellationToken cancellationToken = default)
        => QueryAsync($"""
            {SelectEntriesSql}
            WHERE ModId = $ModId
            ORDER BY RelativePath, Kind, TypeId, ResourceId
            """, command => command.Parameters.AddWithValue("$ModId", modId.ToString()), cancellationToken);

    public Task<IReadOnlyList<ModContentEntry>> FindByPathFragmentAsync(string fragment,
        CancellationToken cancellationToken = default)
        => QueryAsync($"""
            {SelectEntriesSql}
            WHERE instr(RelativePath, $Fragment) > 0
            """, command => command.Parameters.AddWithValue("$Fragment", fragment), cancellationToken);

    private async Task<IReadOnlyList<ModContentEntry>> QueryByIdsAsync(string column,
        IReadOnlyCollection<string> values, int kind, CancellationToken cancellationToken)
    {
        var results = new List<ModContentEntry>();
        const int batchSize = 400;
        using var connection = await dbContext.OpenConnectionAsync(cancellationToken);
        foreach (var batch in values.Distinct(StringComparer.Ordinal).Chunk(batchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var command = connection.CreateCommand();
            var names = new string[batch.Length];
            for (var index = 0; index < batch.Length; index++)
            {
                names[index] = "$V" + index.ToString();
                command.Parameters.AddWithValue(names[index], batch[index]);
            }
            command.CommandText = $"""
                {SelectEntriesSql}
                WHERE Kind = $Kind AND {column} IN ({string.Join(", ", names)})
                """;
            command.Parameters.AddWithValue("$Kind", kind);
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await ReadEntriesAsync(reader, results, cancellationToken);
        }
        return results;
    }

    private async Task<IReadOnlyList<ModContentEntry>> QueryAsync(string sql,
        Action<SqliteCommand> bind, CancellationToken cancellationToken)
    {
        using var connection = await dbContext.OpenConnectionAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        bind(command);
        var results = new List<ModContentEntry>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await ReadEntriesAsync(reader, results, cancellationToken);
        return results;
    }

    private static async Task ReadEntriesAsync(SqliteDataReader reader, List<ModContentEntry> results,
        CancellationToken cancellationToken)
    {
        while (await reader.ReadAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(new ModContentEntry
            {
                ModId = Guid.Parse(reader.GetString(0)),
                Kind = (ModContentKind)reader.GetInt64(1),
                TypeId = reader.IsDBNull(2) ? null : reader.GetString(2),
                ResourceId = reader.IsDBNull(3) ? null : reader.GetString(3),
                RelativePath = reader.GetString(4),
                DataSize = ToUInt32(reader, 5),
                StreamSize = ToUInt32(reader, 6),
                GpuSize = ToUInt32(reader, 7),
                UnitVersion = reader.IsDBNull(8) ? null : ToUInt32(reader, 8),
                DataOffset = ToUInt64(reader, 9)
            });
        }
    }

    private static DateTime ParseUtc(string value)
        => DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

    private static ulong UInt64Parse(string hex)
        => ulong.Parse(hex, System.Globalization.NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private static uint ToUInt32(SqliteDataReader reader, int ordinal)
        => checked((uint)reader.GetInt64(ordinal));

    private static ulong ToUInt64(SqliteDataReader reader, int ordinal)
        => checked((ulong)reader.GetInt64(ordinal));
}
