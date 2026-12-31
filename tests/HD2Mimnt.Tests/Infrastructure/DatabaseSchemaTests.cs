using System.Text;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Repositories;
using Microsoft.Data.Sqlite;

namespace HD2Mimnt.Tests.Infrastructure;

/// <summary>
/// 表结构演进的守护测试。
/// 现状：没有迁移框架，结构靠 <c>CREATE TABLE IF NOT EXISTS</c> 加逐列 <c>ALTER TABLE ... ADD COLUMN</c> 补齐；
/// 新增列若只改 CREATE TABLE 而漏掉 ALTER，新库正常、旧库升级后缺列，运行期才报错。
/// 这里用「删除所有可删列后重新初始化」验证补列逻辑，用快照锁住当前结构，防止无意识漂移。
/// </summary>
public sealed class DatabaseSchemaTests : IDisposable
{
    private static readonly string SnapshotPath =
        Path.Combine(AppContext.BaseDirectory, "Infrastructure", "schema-snapshot.txt");

    /// <summary>
    /// 历史上通过 ALTER TABLE 补出来的列，与 <c>HD2MimntDbContext</c> 的补列逻辑一一对应。
    /// 新增补列时必须同步这里，否则「漏写 ALTER」不会被发现。
    /// </summary>
    private static readonly (string Table, string Column)[] HistoricalColumns =
    [
        ("Mods", "Author"),
        ("Mods", "Description"),
        ("Mods", "PlatformId"),
        ("Mods", "PlatformModId"),
        ("Mods", "PlatformVersion"),
        ("Mods", "LastUpdateCheck"),
        ("Mods", "PlatformLinkJson"),
        ("Mods", "Hash"),
        ("Mods", "ContentFingerprint"),
        ("Mods", "Notice"),
        ("Mods", "UserTags"),
        ("Mods", "ResourceTypeIds"),
        ("Mods", "BslRole"),
        ("Mods", "BslDetectionVersion"),
        ("ProfileSeparators", "IsCollapsed"),
        ("ProfileSeparators", "Color"),
        ("ProfileSeparators", "MemberCount"),
        ("Plugins", "AssemblySha256"),
        ("Plugins", "ManifestSha256"),
        ("Plugins", "HybridAssemblySha256"),
        ("Plugins", "MaxChildProcesses"),
        ("Profiles", "IsLuaGroupCollapsed"),
        ("Profiles", "LuaSeparatorColor"),
        ("Profiles", "IsLibraryLayout"),
        ("Profiles", "DefaultMigrationStateJson"),
        ("Profiles", "IsDefault"),
        ("Profiles", "SortOrder"),
        ("ProfileMods", "OptionsJson"),
        ("DeploymentRecords", "OptionsSnapshotJson"),
        ("DeploymentRecords", "DeploymentOrderIndex"),
        ("DeploymentRecords", "ModVersion"),
        ("DeploymentRecords", "GamePath"),
        ("DeploymentRecords", "DeploymentOrder"),
        ("DeploymentRecords", "AppliedAt"),
        ("DeploymentFiles", "GamePath"),
        ("DeploymentFiles", "SourceKey"),
        ("DeploymentFiles", "SourceRelativePath"),
        ("AIProviderConfigs", "EnableThinking"),
        ("AIProviderConfigs", "ThinkingEffort"),
    ];

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"hd2mimnt_schema_{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TryDelete(_dbPath);
        TryDelete(_dbPath + ".init.lock");
    }

    /// <summary>重复初始化必须幂等：启动流程可能因异常重试，不能重复补列时报错或改变结构。</summary>
    [Fact]
    public async Task InitializeDatabase_CalledTwice_IsIdempotent()
    {
        var context = new HD2MimntDbContext(_dbPath);

        await context.InitializeDatabaseAsync();
        var first = ReadSchema(_dbPath);

        await context.InitializeDatabaseAsync();
        var second = ReadSchema(_dbPath);

        Assert.Equal(first, second);
    }

    /// <summary>
    /// 删掉所有历史补列，再重新初始化：每一列都必须被 ALTER 补回来。
    /// 只针对 <see cref="HistoricalColumns"/>，因为初始建表就有的列本就不走补列路径。
    /// </summary>
    [Fact]
    public async Task InitializeDatabase_DroppedHistoricalColumns_AreRestored()
    {
        var context = new HD2MimntDbContext(_dbPath);
        await context.InitializeDatabaseAsync();
        var expected = ReadSchema(_dbPath);

        // 清单里出现当前结构没有的列，说明清单已过期（列被移除或改名），需要同步。
        foreach (var (table, column) in HistoricalColumns)
        {
            Assert.Contains($"{table}.{column}", expected);
        }

        var dropped = new List<string>();
        foreach (var (table, column) in HistoricalColumns)
        {
            if (TryDropColumn(_dbPath, table, column)) dropped.Add($"{table}.{column}");
        }

        Assert.True(
            dropped.Count >= HistoricalColumns.Length * 3 / 4,
            $"只删除了 {dropped.Count}/{HistoricalColumns.Length} 列，补列逻辑覆盖不足：{string.Join(", ", dropped)}");
        Assert.NotEqual(expected, ReadSchema(_dbPath));

        await context.InitializeDatabaseAsync();

        Assert.Equal(expected, ReadSchema(_dbPath));
    }

    /// <summary>
    /// 结构快照：任何列增删都必须显式更新基准文件。
    /// 更新基准时同时确认旧库升级路径（ALTER 补齐或默认值）已处理，不能只改 CREATE TABLE。
    /// </summary>
    [Fact]
    public async Task Schema_MatchesSnapshot()
    {
        var context = new HD2MimntDbContext(_dbPath);
        await context.InitializeDatabaseAsync();
        var actual = ReadSchema(_dbPath);

        if (!File.Exists(SnapshotPath))
        {
            Assert.Fail($"缺少结构快照文件 {SnapshotPath}。当前结构如下，请确认后写入该文件：{Environment.NewLine}{Render(actual)}");
        }

        var expected = File.ReadAllLines(SnapshotPath)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToArray();

        var added = actual.Except(expected, StringComparer.Ordinal).ToList();
        var removed = expected.Except(actual, StringComparer.Ordinal).ToList();
        if (added.Count == 0 && removed.Count == 0) return;

        var builder = new StringBuilder();
        builder.AppendLine("表结构与快照不一致。");
        builder.AppendLine($"  新增 {added.Count} 项：{string.Join(", ", added)}");
        builder.AppendLine($"  移除 {removed.Count} 项：{string.Join(", ", removed)}");
        builder.AppendLine("确认旧库升级路径已处理后，用下面的完整结构更新快照文件：");
        builder.AppendLine(Render(actual));
        Assert.Fail(builder.ToString());
    }

    /// <summary>旧版本遗留的 DeploymentTransactions 行带无级联外键，升级初始化必须清理，否则删除模组会失败。</summary>
    [Fact]
    public async Task InitializeDatabase_ClearsLegacyDeploymentTransactions()
    {
        using var context = new HD2MimntDbContext(_dbPath);
        await context.InitializeDatabaseAsync();
        var modId = Guid.NewGuid();
        using (var connection = await context.OpenConnectionAsync())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = @"
                INSERT INTO Mods (Id, Name, Version, Path, ImportedAt, ModifiedAt)
                VALUES (@Mod, 'Legacy Tx', '1', 'C:\m', @Now, @Now);
                INSERT INTO DeploymentTransactions (Id, SessionId, ModId, Operation, Method, Status, StartTime)
                VALUES (@Tx, @Session, @Mod, 'Install', 'Copy', 'Completed', @Now);";
            command.Parameters.AddWithValue("@Mod", modId.ToString());
            command.Parameters.AddWithValue("@Tx", Guid.NewGuid().ToString());
            command.Parameters.AddWithValue("@Session", Guid.NewGuid().ToString());
            command.Parameters.AddWithValue("@Now", DateTime.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync();
        }

        await context.InitializeDatabaseAsync();

        using (var connection = await context.OpenConnectionAsync())
        {
            using (var count = connection.CreateCommand())
            {
                count.CommandText = "SELECT COUNT(*) FROM DeploymentTransactions";
                Assert.Equal(0L, Convert.ToInt64(await count.ExecuteScalarAsync()));
            }
            using (var delete = connection.CreateCommand())
            {
                delete.CommandText = "DELETE FROM Mods WHERE Id = @Mod";
                delete.Parameters.AddWithValue("@Mod", modId.ToString());
                await delete.ExecuteNonQueryAsync();
            }
        }
    }

    /// <summary>
    /// 重复初始化不得改动 schema：子进程（任务/预览 Worker）每次启动都会执行初始化，
    /// 若重复 DROP/CREATE FTS 触发器或旧索引，会与主进程删除模组并发并让 FTS 内部报 no such table: Mods。
    /// </summary>
    [Fact]
    public async Task InitializeDatabase_SecondRun_DoesNotChangeSchemaVersion()
    {
        using var context = new HD2MimntDbContext(_dbPath);
        await context.InitializeDatabaseAsync();
        var firstVersion = ReadSchemaVersion(_dbPath);

        await context.InitializeDatabaseAsync();
        var secondVersion = ReadSchemaVersion(_dbPath);

        Assert.Equal(firstVersion, secondVersion);
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger' AND name IN ('mods_fts_insert', 'mods_fts_update', 'mods_fts_delete')";
        Assert.Equal(3L, Convert.ToInt64(command.ExecuteScalar()));
    }

    /// <summary>触发器缺失时必须补建并重建 FTS 索引，否则后续删除/更新模组不会同步全文索引。</summary>
    [Fact]
    public async Task InitializeDatabase_MissingFtsTrigger_IsRecreated()
    {
        using var context = new HD2MimntDbContext(_dbPath);
        await context.InitializeDatabaseAsync();
        var modId = Guid.NewGuid().ToString();
        using (var connection = await context.OpenConnectionAsync())
        {
            using var insert = connection.CreateCommand();
            insert.CommandText =
                "INSERT INTO Mods (Id, Name, Version, Path, ImportedAt, ModifiedAt) VALUES (@Id, 'FtsProbeMod', '1', 'C:\\m', @Now, @Now)";
            insert.Parameters.AddWithValue("@Id", modId);
            insert.Parameters.AddWithValue("@Now", DateTime.UtcNow.ToString("O"));
            await insert.ExecuteNonQueryAsync();
            using var drop = connection.CreateCommand();
            drop.CommandText = "DROP TRIGGER mods_fts_delete";
            await drop.ExecuteNonQueryAsync();
        }
        var before = ReadSchemaVersion(_dbPath);

        await context.InitializeDatabaseAsync();

        Assert.True(ReadSchemaVersion(_dbPath) > before);
        using var check = new SqliteConnection($"Data Source={_dbPath}");
        check.Open();
        using (var trigger = check.CreateCommand())
        {
            trigger.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger' AND name = 'mods_fts_delete'";
            Assert.Equal(1L, Convert.ToInt64(trigger.ExecuteScalar()));
        }
        using (var delete = check.CreateCommand())
        {
            delete.CommandText = "DELETE FROM Mods WHERE Id = @Id";
            delete.Parameters.AddWithValue("@Id", modId);
            await delete.ExecuteNonQueryAsync();
        }
        using (var match = check.CreateCommand())
        {
            match.CommandText = "SELECT COUNT(*) FROM ModsFTS WHERE ModsFTS MATCH 'FtsProbeMod'";
            Assert.Equal(0L, Convert.ToInt64(match.ExecuteScalar()));
        }
    }

    /// <summary>
    /// 子进程启动初始化与主进程删除模组并发：初始化不得再改动 schema，
    /// 否则删除触发器在 FTS5 内部准备时会报 no such table: Mods / vtable constructor failed。
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task ConcurrentInitializeAndModDelete_DoesNotFail()
    {
        using var db = new HD2MimntDbContext(_dbPath);
        await db.InitializeDatabaseAsync();
        var repository = new ModRepository(db);
        var mod = new Mod
        {
            Id = Guid.NewGuid(), Name = "Concurrent Probe", Version = "1", Path = "C:\\m",
            ImportedAt = DateTime.UtcNow, ModifiedAt = DateTime.UtcNow
        };
        await repository.AddAsync(mod);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        var initialize = Task.Run(async () =>
        {
            using var second = new HD2MimntDbContext(_dbPath);
            while (!cts.IsCancellationRequested)
            {
                try { await second.InitializeDatabaseAsync(); }
                catch (Exception ex) when (!cts.IsCancellationRequested) { errors.Add(ex); break; }
            }
        });
        var delete = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await repository.DeleteAsync(mod.Id);
                    await repository.AddAsync(mod);
                }
                catch (Exception ex) when (!cts.IsCancellationRequested) { errors.Add(ex); break; }
            }
        });
        await Task.WhenAll(initialize, delete);
        Assert.Empty(errors);
    }

    /// <summary>插件子进程配额必须能落库并在读取/更新后保持一致。</summary>
    [Fact]
    public async Task PluginRepository_RoundTripsMaxChildProcesses()
    {
        using var context = new HD2MimntDbContext(_dbPath);
        await context.InitializeDatabaseAsync();
        var repository = new PluginRepository(context);
        var plugin = new Plugin
        {
            Id = "com.hd2mimnt.fixtures.limit", Name = "Limit", Version = "1.0.0",
            ManifestPath = "manifest.json", AssemblyPath = "plugin.dll",
            InstalledAt = DateTime.UtcNow, PermissionMode = "Sandbox", MaxChildProcesses = 2
        };

        await repository.AddAsync(plugin);
        Assert.Equal(2, (await repository.GetByIdAsync(plugin.Id))!.MaxChildProcesses);

        plugin.MaxChildProcesses = 3;
        await repository.UpdateAsync(plugin);
        Assert.Equal(3, (await repository.GetByIdAsync(plugin.Id))!.MaxChildProcesses);
        Assert.Equal(3, (await repository.GetAllAsync()).Single(p => p.Id == plugin.Id).MaxChildProcesses);
    }

    private static long ReadSchemaVersion(string dbPath)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA schema_version";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static string[] ReadSchema(string dbPath)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath}");
        connection.Open();

        var entries = new List<string>();
        foreach (var table in ReadTables(connection))
        {
            foreach (var column in ReadColumns(connection, table))
            {
                entries.Add($"{table}.{column}");
            }
        }

        entries.Sort(StringComparer.Ordinal);
        return [.. entries];
    }

    private static bool TryDropColumn(string dbPath, string table, string column)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath}");
        connection.Open();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"ALTER TABLE \"{table}\" DROP COLUMN \"{column}\"";
            command.ExecuteNonQuery();
            return true;
        }
        catch (SqliteException)
        {
            // 被索引或唯一约束引用的列无法删除，跳过即可；其余列仍能覆盖补列逻辑。
            return false;
        }
    }

    private static List<string> ReadTables(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
        using var reader = command.ExecuteReader();

        var tables = new List<string>();
        while (reader.Read()) tables.Add(reader.GetString(0));
        return tables;
    }

    private static List<string> ReadColumns(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\")";
        using var reader = command.ExecuteReader();

        var columns = new List<string>();
        while (reader.Read()) columns.Add(reader.GetString(1));
        return columns;
    }

    private static string Render(IEnumerable<string> entries)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# 数据库结构快照：表.列，按序数排序。修改结构时必须同步更新并确认旧库升级路径。");
        foreach (var entry in entries) builder.AppendLine(entry);
        return builder.ToString();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // 临时文件删除失败不影响测试结论。
        }
    }
}
