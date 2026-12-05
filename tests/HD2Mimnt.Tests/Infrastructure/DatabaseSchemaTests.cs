using System.Text;
using HD2Mimnt.Infrastructure.Data;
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
