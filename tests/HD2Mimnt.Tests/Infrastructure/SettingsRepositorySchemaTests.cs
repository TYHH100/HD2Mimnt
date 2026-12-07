using HD2Mimnt.Infrastructure.Repositories;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HD2Mimnt.Tests.Infrastructure;

/// <summary>
/// 设置库的 schema 标记：建表与 WAL 只在首次接触文件时做一次，
/// 之后每次保存只读 user_version，不再重复执行 DDL。
/// </summary>
public sealed class SettingsRepositorySchemaTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "HD2MimntSettingsSchema",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task FreshDatabase_CreatesSchemaAndEnablesWal()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "hd2mimnt.db");
        var repository = new SettingsRepository(path);

        await repository.ApplyAsync(new Dictionary<string, string> { ["UI.Theme"] = "\"dark\"" },
            Array.Empty<string>());

        Assert.Equal("\"dark\"", repository.ReadAll()["UI.Theme"]);
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        using var journal = connection.CreateCommand();
        journal.CommandText = "PRAGMA journal_mode";
        Assert.Equal("wal", Convert.ToString(journal.ExecuteScalar()));
    }

    [Fact]
    public async Task ExistingDatabase_WithMarker_StillReadsAndWrites()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "hd2mimnt.db");
        var first = new SettingsRepository(path);
        await first.ApplyAsync(new Dictionary<string, string> { ["UI.Language"] = "\"zh-CN\"" },
            Array.Empty<string>());

        // 新实例走「标记已存在」的短路分支，不能再执行 DDL；读写必须照常可用。
        var second = new SettingsRepository(path);
        Assert.Equal("\"zh-CN\"", second.ReadAll()["UI.Language"]);

        await second.ApplyAsync(new Dictionary<string, string> { ["UI.Language"] = "\"en-US\"" },
            Array.Empty<string>());
        Assert.Equal("\"en-US\"", second.ReadAll()["UI.Language"]);

        await second.ResetAsync(null);
        Assert.Empty(second.ReadAll());
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
