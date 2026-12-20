using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Infrastructure.Data;
using Microsoft.Data.Sqlite;

namespace HD2Mimnt.Infrastructure.Repositories;

/// <summary>ModContentEntries / ModContentIndexStates 表仓储：短连接读写，读取时清理已删除模组的孤儿行。</summary>
public sealed class ModContentIndexRepository(HD2MimntDbContext dbContext) : IModContentIndexRepository
{
    public async Task<IReadOnlyDictionary<Guid, ModContentIndexState>> GetAllStatesAsync(
        CancellationToken cancellationToken = default)
    {
        using var connection = await dbContext.OpenConnectionAsync(cancellationToken);
        using var transaction = connection.BeginTransaction(deferred: true);
        // 先清理模组已删除的孤儿行再读取，返回结果不能包含即将被删除的行。
        foreach (var table in new[] { "ModContentEntries", "ModContentIndexStates" })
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
                    IndexedAtUtc = DateTime.Parse(reader.GetString(2), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime(),
                    Warning = reader.IsDBNull(3) ? null : reader.GetString(3)
                };
                states[state.ModId] = state;
            }
        }
        transaction.Commit();
        return states;
    }

    public async Task ReplaceModAsync(Guid modId, IReadOnlyList<ModContentEntry> entries,
        ModContentIndexState state, CancellationToken cancellationToken = default)
    {
        using var connection = await dbContext.OpenConnectionAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM ModContentEntries WHERE ModId = $ModId";
            delete.Parameters.AddWithValue("$ModId", modId.ToString());
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        if (entries.Count > 0)
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO ModContentEntries (ModId, Kind, TypeId, ResourceId, RelativePath)
                VALUES ($ModId, $Kind, $TypeId, $ResourceId, $RelativePath)
                """;
            var pModId = insert.Parameters.Add("$ModId", SqliteType.Text);
            var pKind = insert.Parameters.Add("$Kind", SqliteType.Integer);
            var pTypeId = insert.Parameters.Add("$TypeId", SqliteType.Text);
            var pResourceId = insert.Parameters.Add("$ResourceId", SqliteType.Text);
            var pRelativePath = insert.Parameters.Add("$RelativePath", SqliteType.Text);
            var modIdText = modId.ToString();
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                pModId.Value = modIdText;
                pKind.Value = (int)entry.Kind;
                pTypeId.Value = (object?)entry.TypeId ?? DBNull.Value;
                pResourceId.Value = (object?)entry.ResourceId ?? DBNull.Value;
                pRelativePath.Value = entry.RelativePath;
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        using (var upsert = connection.CreateCommand())
        {
            upsert.Transaction = transaction;
            upsert.CommandText = """
                INSERT INTO ModContentIndexStates (ModId, Stamp, IndexedAtUtc, Warning)
                VALUES ($ModId, $Stamp, $IndexedAtUtc, $Warning)
                ON CONFLICT(ModId) DO UPDATE SET
                    Stamp=excluded.Stamp, IndexedAtUtc=excluded.IndexedAtUtc, Warning=excluded.Warning
                """;
            upsert.Parameters.AddWithValue("$ModId", modId.ToString());
            upsert.Parameters.AddWithValue("$Stamp", state.Stamp);
            upsert.Parameters.AddWithValue("$IndexedAtUtc", state.IndexedAtUtc.ToString("O"));
            upsert.Parameters.AddWithValue("$Warning", (object?)state.Warning ?? DBNull.Value);
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }
        transaction.Commit();
    }

    public Task<IReadOnlyList<ModContentEntry>> FindByResourceIdPrefixAsync(string prefix,
        CancellationToken cancellationToken = default)
        => QueryAsync("""
            SELECT ModId, Kind, TypeId, ResourceId, RelativePath FROM ModContentEntries
            WHERE Kind = 0 AND ResourceId IS NOT NULL AND ResourceId LIKE $Pattern
            """, command => command.Parameters.AddWithValue("$Pattern", prefix + "%"), cancellationToken);

    public Task<IReadOnlyList<ModContentEntry>> FindByTypeIdsAsync(IReadOnlyCollection<string> typeIds,
        CancellationToken cancellationToken = default)
    {
        if (typeIds.Count == 0) return Task.FromResult<IReadOnlyList<ModContentEntry>>([]);
        return QueryByIdsAsync("TypeId", typeIds, 0, cancellationToken);
    }

    public Task<IReadOnlyList<ModContentEntry>> FindByPathFragmentAsync(string fragment,
        CancellationToken cancellationToken = default)
        => QueryAsync("""
            SELECT ModId, Kind, TypeId, ResourceId, RelativePath FROM ModContentEntries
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
                SELECT ModId, Kind, TypeId, ResourceId, RelativePath FROM ModContentEntries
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
                RelativePath = reader.GetString(4)
            });
        }
    }
}
