using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Infrastructure.Data;
using Microsoft.Data.Sqlite;

namespace HD2Mimnt.Infrastructure.Repositories;

/// <summary>
/// SQLite implementation of IPluginRepository
/// </summary>
public class PluginRepository : IPluginRepository
{
    private readonly HD2MimntDbContext _dbContext;

    public PluginRepository(HD2MimntDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<Plugin?> GetByIdAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT Id, Name, Version, Author, Description, ManifestPath, AssemblyPath,
                   AssemblySha256, ManifestSha256, HybridAssemblySha256, InstalledAt, Enabled, PermissionMode,
                   MaxChildProcesses
            FROM Plugins
            WHERE Id = @Id";
        command.Parameters.AddWithValue("@Id", pluginId);

        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            return MapPlugin(reader);
        }

        return null;
    }

    public async Task<List<Plugin>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT Id, Name, Version, Author, Description, ManifestPath, AssemblyPath,
                   AssemblySha256, ManifestSha256, HybridAssemblySha256, InstalledAt, Enabled, PermissionMode,
                   MaxChildProcesses
            FROM Plugins
            ORDER BY Name";

        var plugins = new List<Plugin>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            plugins.Add(MapPlugin(reader));
        }

        return plugins;
    }

    public async Task<List<Plugin>> GetEnabledAsync(CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT Id, Name, Version, Author, Description, ManifestPath, AssemblyPath,
                   AssemblySha256, ManifestSha256, HybridAssemblySha256, InstalledAt, Enabled, PermissionMode,
                   MaxChildProcesses
            FROM Plugins
            WHERE Enabled = 1
            ORDER BY Name";

        var plugins = new List<Plugin>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            plugins.Add(MapPlugin(reader));
        }

        return plugins;
    }

    public async Task AddAsync(Plugin plugin, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT INTO Plugins (Id, Name, Version, Author, Description, ManifestPath,
                                AssemblyPath, AssemblySha256, ManifestSha256, HybridAssemblySha256,
                                InstalledAt, Enabled, PermissionMode, MaxChildProcesses)
            VALUES (@Id, @Name, @Version, @Author, @Description, @ManifestPath,
                    @AssemblyPath, @AssemblySha256, @ManifestSha256, @HybridAssemblySha256,
                    @InstalledAt, @Enabled, @PermissionMode, @MaxChildProcesses)";

        command.Parameters.AddWithValue("@Id", plugin.Id);
        command.Parameters.AddWithValue("@Name", plugin.Name);
        command.Parameters.AddWithValue("@Version", plugin.Version);
        command.Parameters.AddWithValue("@Author", plugin.Author ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@Description", plugin.Description ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@ManifestPath", plugin.ManifestPath);
        command.Parameters.AddWithValue("@AssemblyPath", plugin.AssemblyPath);
        command.Parameters.AddWithValue("@AssemblySha256", (object?)plugin.AssemblySha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("@ManifestSha256", (object?)plugin.ManifestSha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("@HybridAssemblySha256", (object?)plugin.HybridAssemblySha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("@InstalledAt", plugin.InstalledAt.ToString("O"));
        command.Parameters.AddWithValue("@Enabled", plugin.Enabled ? 1 : 0);
        command.Parameters.AddWithValue("@PermissionMode", plugin.PermissionMode);
        command.Parameters.AddWithValue("@MaxChildProcesses", plugin.MaxChildProcesses);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpdateAsync(Plugin plugin, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Plugins
            SET Name = @Name, Version = @Version, Author = @Author, Description = @Description,
                ManifestPath = @ManifestPath, AssemblyPath = @AssemblyPath, AssemblySha256 = @AssemblySha256,
                ManifestSha256 = @ManifestSha256, HybridAssemblySha256 = @HybridAssemblySha256,
                Enabled = @Enabled, PermissionMode = @PermissionMode, MaxChildProcesses = @MaxChildProcesses
            WHERE Id = @Id";

        command.Parameters.AddWithValue("@Id", plugin.Id);
        command.Parameters.AddWithValue("@Name", plugin.Name);
        command.Parameters.AddWithValue("@Version", plugin.Version);
        command.Parameters.AddWithValue("@Author", plugin.Author ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@Description", plugin.Description ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@ManifestPath", plugin.ManifestPath);
        command.Parameters.AddWithValue("@AssemblyPath", plugin.AssemblyPath);
        command.Parameters.AddWithValue("@AssemblySha256", (object?)plugin.AssemblySha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("@ManifestSha256", (object?)plugin.ManifestSha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("@HybridAssemblySha256", (object?)plugin.HybridAssemblySha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("@Enabled", plugin.Enabled ? 1 : 0);
        command.Parameters.AddWithValue("@PermissionMode", plugin.PermissionMode);
        command.Parameters.AddWithValue("@MaxChildProcesses", plugin.MaxChildProcesses);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Plugins WHERE Id = @Id";
        command.Parameters.AddWithValue("@Id", pluginId);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> ExistsAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Plugins WHERE Id = @Id";
        command.Parameters.AddWithValue("@Id", pluginId);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(result) > 0;
    }

    public async Task<List<PluginReadPath>> GetReadPathsAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT Id, PluginId, Path, IsDirectory, CreatedAt
            FROM PluginReadPaths
            WHERE PluginId = @PluginId
            ORDER BY CreatedAt";
        command.Parameters.AddWithValue("@PluginId", pluginId);

        var result = new List<PluginReadPath>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new PluginReadPath
            {
                Id = reader.GetString(0),
                PluginId = reader.GetString(1),
                Path = reader.GetString(2),
                IsDirectory = reader.GetInt32(3) == 1,
                CreatedAt = DateTime.Parse(reader.GetString(4))
            });
        }
        return result;
    }

    public async Task AddReadPathAsync(PluginReadPath readPath, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT OR IGNORE INTO PluginReadPaths (Id, PluginId, Path, IsDirectory, CreatedAt)
            VALUES (@Id, @PluginId, @Path, @IsDirectory, @CreatedAt)";
        command.Parameters.AddWithValue("@Id", readPath.Id);
        command.Parameters.AddWithValue("@PluginId", readPath.PluginId);
        command.Parameters.AddWithValue("@Path", readPath.Path);
        command.Parameters.AddWithValue("@IsDirectory", readPath.IsDirectory ? 1 : 0);
        command.Parameters.AddWithValue("@CreatedAt", readPath.CreatedAt.ToString("O"));

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteReadPathAsync(string id, CancellationToken cancellationToken = default)
    {
        using var connection = await _dbContext.OpenConnectionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM PluginReadPaths WHERE Id = @Id";
        command.Parameters.AddWithValue("@Id", id);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static Plugin MapPlugin(SqliteDataReader reader)
    {
        return new Plugin
        {
            Id = reader.GetString(0),
            Name = reader.GetString(1),
            Version = reader.GetString(2),
            Author = reader.IsDBNull(3) ? null : reader.GetString(3),
            Description = reader.IsDBNull(4) ? null : reader.GetString(4),
            ManifestPath = reader.GetString(5),
            AssemblyPath = reader.GetString(6),
            AssemblySha256 = reader.IsDBNull(7) ? null : reader.GetString(7),
            ManifestSha256 = reader.IsDBNull(8) ? null : reader.GetString(8),
            HybridAssemblySha256 = reader.IsDBNull(9) ? null : reader.GetString(9),
            InstalledAt = DateTime.Parse(reader.GetString(10)),
            Enabled = reader.GetInt32(11) == 1,
            PermissionMode = reader.GetString(12),
            MaxChildProcesses = reader.GetInt32(13)
        };
    }
}
