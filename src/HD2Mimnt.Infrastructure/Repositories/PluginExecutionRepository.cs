using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Infrastructure.Data;
using Microsoft.Data.Sqlite;

namespace HD2Mimnt.Infrastructure.Repositories;

/// <summary>
/// SQLite implementation of IPluginExecutionRepository
/// </summary>
public class PluginExecutionRepository : IPluginExecutionRepository
{
    /// <summary>单条历史文本字段上限，防止插件返回超长结果撑爆数据库与记录窗口。</summary>
    public const int MaxTextLength = 4000;

    /// <summary>自动清理时每个插件保留的最新执行记录条数。</summary>
    public const int AutoRetentionCount = 5000;

    /// <summary>超过保留上限后再累积多少条触发一次自动清理。</summary>
    private const int AutoTrimInterval = 500;

    private readonly HD2MimntDbContext _dbContext;

    public PluginExecutionRepository(HD2MimntDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<List<PluginExecutionHistory>> GetByPluginIdAsync(string pluginId, int limit = 100, int offset = 0, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        // SQLite 的 OFFSET 必须搭配 LIMIT；limit <= 0 时用 LIMIT -1 表示不限制条数。
        var limitClause = limit > 0 || offset > 0
            ? $" LIMIT {(limit > 0 ? "@Limit" : "-1")}{(offset > 0 ? " OFFSET @Offset" : string.Empty)}"
            : string.Empty;
        command.CommandText = $@"
            SELECT Id, PluginId, Command, StartTime, EndTime, Status, Result, Error
            FROM PluginExecutionHistory
            WHERE PluginId = @PluginId
            ORDER BY StartTime DESC, rowid DESC{limitClause}";
        command.Parameters.AddWithValue("@PluginId", pluginId);
        if (limit > 0)
        {
            command.Parameters.AddWithValue("@Limit", limit);
        }

        if (offset > 0)
        {
            command.Parameters.AddWithValue("@Offset", offset);
        }

        var executions = new List<PluginExecutionHistory>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            executions.Add(MapExecution(reader));
        }

        return executions;
    }

    public async Task AddAsync(PluginExecutionHistory execution, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT INTO PluginExecutionHistory (Id, PluginId, Command, StartTime, EndTime, Status, Result, Error)
            VALUES (@Id, @PluginId, @Command, @StartTime, @EndTime, @Status, @Result, @Error)";

        command.Parameters.AddWithValue("@Id", execution.Id);
        command.Parameters.AddWithValue("@PluginId", execution.PluginId);
        command.Parameters.AddWithValue("@Command", Clamp(execution.Command));
        command.Parameters.AddWithValue("@StartTime", execution.StartTime.ToString("O"));
        command.Parameters.AddWithValue("@EndTime", execution.EndTime?.ToString("O") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@Status", execution.Status);
        command.Parameters.AddWithValue("@Result", execution.Result is null ? (object)DBNull.Value : Clamp(execution.Result));
        command.Parameters.AddWithValue("@Error", execution.Error is null ? (object)DBNull.Value : Clamp(execution.Error));

        await command.ExecuteNonQueryAsync(cancellationToken);

        if (await ShouldTrimAsync(connection, execution.PluginId, cancellationToken))
        {
            await TrimInternalAsync(connection, execution.PluginId, AutoRetentionCount, cancellationToken);
        }
    }

    public async Task<int> TrimAsync(string pluginId, int keepLatest, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);
        return await TrimInternalAsync(connection, pluginId, keepLatest, cancellationToken);
    }

    private static async Task<bool> ShouldTrimAsync(SqliteConnection connection, string pluginId, CancellationToken cancellationToken)
    {
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM PluginExecutionHistory WHERE PluginId = @PluginId";
        count.Parameters.AddWithValue("@PluginId", pluginId);
        var total = Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken));
        return total >= AutoRetentionCount + AutoTrimInterval;
    }

    private static async Task<int> TrimInternalAsync(SqliteConnection connection, string pluginId, int keepLatest, CancellationToken cancellationToken)
    {
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM PluginExecutionHistory WHERE PluginId = @PluginId";
        count.Parameters.AddWithValue("@PluginId", pluginId);
        var total = Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken));
        if (total == 0 || (keepLatest > 0 && total <= keepLatest))
        {
            return 0;
        }

        using var remove = connection.CreateCommand();
        if (keepLatest <= 0)
        {
            remove.CommandText = "DELETE FROM PluginExecutionHistory WHERE PluginId = @PluginId";
            remove.Parameters.AddWithValue("@PluginId", pluginId);
        }
        else
        {
            remove.CommandText = @"
                DELETE FROM PluginExecutionHistory
                WHERE rowid IN (
                    SELECT rowid FROM PluginExecutionHistory
                    WHERE PluginId = @PluginId
                    ORDER BY StartTime DESC, rowid DESC LIMIT -1 OFFSET @Skip)";
            remove.Parameters.AddWithValue("@PluginId", pluginId);
            remove.Parameters.AddWithValue("@Skip", keepLatest);
        }

        return await remove.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateAsync(PluginExecutionHistory execution, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE PluginExecutionHistory
            SET Command = @Command, StartTime = @StartTime, EndTime = @EndTime,
                Status = @Status, Result = @Result, Error = @Error
            WHERE Id = @Id";

        command.Parameters.AddWithValue("@Id", execution.Id);
        command.Parameters.AddWithValue("@Command", Clamp(execution.Command));
        command.Parameters.AddWithValue("@StartTime", execution.StartTime.ToString("O"));
        command.Parameters.AddWithValue("@EndTime", execution.EndTime?.ToString("O") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@Status", execution.Status);
        command.Parameters.AddWithValue("@Result", execution.Result is null ? (object)DBNull.Value : Clamp(execution.Result));
        command.Parameters.AddWithValue("@Error", execution.Error is null ? (object)DBNull.Value : Clamp(execution.Error));

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string Clamp(string value)
        => value.Length <= MaxTextLength ? value : value[..MaxTextLength] + "…[已截断]";

    private static PluginExecutionHistory MapExecution(SqliteDataReader reader)
    {
        return new PluginExecutionHistory
        {
            Id = reader.GetString(0),
            PluginId = reader.GetString(1),
            Command = reader.GetString(2),
            StartTime = DateTime.Parse(reader.GetString(3)),
            EndTime = reader.IsDBNull(4) ? null : DateTime.Parse(reader.GetString(4)),
            Status = reader.GetString(5),
            Result = reader.IsDBNull(6) ? null : reader.GetString(6),
            Error = reader.IsDBNull(7) ? null : reader.GetString(7)
        };
    }
}
