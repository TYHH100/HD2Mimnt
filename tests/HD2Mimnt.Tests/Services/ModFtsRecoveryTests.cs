using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Infrastructure.Archive;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Repositories;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HD2Mimnt.Tests.Services;

/// <summary>
/// ModsFTS 外部内容索引缺少词条时，写入触发器会报 malformed；仓储层应重建索引并重试一次。
/// </summary>
public sealed class ModFtsRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "HD2MimntFtsRecovery",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task DeleteMod_WhenFtsIndexIsEmpty_RebuildsAndDeletes()
    {
        Directory.CreateDirectory(_root);
        using var db = new HD2MimntDbContext(Path.Combine(_root, "hd2mimnt.db"));
        await db.InitializeDatabaseAsync();
        var repository = new ModRepository(db);
        var library = Path.Combine(_root, "library");
        var mods = new ModService(repository, library, new SharpCompressArchiveExtractor());

        var id = await AddModAsync(repository, library, "Alpha 1");
        await EmptyFtsIndexAsync(db);

        Assert.True(await mods.DeleteModAsync(id));
        Assert.Null(await repository.GetByIdAsync(id));
        await AssertFtsIntegrityAsync(db);
    }

    [Fact]
    public async Task UpdateMod_WhenFtsIndexIsEmpty_RebuildsAndUpdatesIndex()
    {
        Directory.CreateDirectory(_root);
        using var db = new HD2MimntDbContext(Path.Combine(_root, "hd2mimnt.db"));
        await db.InitializeDatabaseAsync();
        var repository = new ModRepository(db);
        var library = Path.Combine(_root, "library");
        var mods = new ModService(repository, library, new SharpCompressArchiveExtractor());

        var id = await AddModAsync(repository, library, "Alpha 1");
        await EmptyFtsIndexAsync(db);
        var mod = (await repository.GetByIdAsync(id))!;
        mod.Name = "Beta 2";
        await repository.UpdateAsync(mod);

        Assert.Equal("Beta 2", (await repository.GetByIdAsync(id))!.Name);
        await AssertFtsIntegrityAsync(db);
        using var connection = await db.OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM ModsFTS WHERE ModsFTS MATCH 'Beta'";
        Assert.Equal(1L, Convert.ToInt64(await command.ExecuteScalarAsync()));
    }

    private static async Task<Guid> AddModAsync(ModRepository repository, string library, string name)
    {
        var id = Guid.NewGuid();
        var path = Path.Combine(library, id.ToString());
        Directory.CreateDirectory(path);
        await repository.AddAsync(new Mod
        {
            Id = id,
            Name = name,
            Version = "1.0",
            Path = path,
            ImportedAt = DateTime.UtcNow,
            ModifiedAt = DateTime.UtcNow
        });
        return id;
    }

    /// <summary>重建一个空的 FTS 外部内容索引，模拟历史脏数据导致索引缺词条。</summary>
    private static async Task EmptyFtsIndexAsync(HD2MimntDbContext db)
    {
        using var connection = await db.OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            DROP TABLE ModsFTS;
            CREATE VIRTUAL TABLE ModsFTS USING fts5(
                Id UNINDEXED,
                Name,
                Description,
                Author,
                content='Mods',
                content_rowid='rowid'
            );
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertFtsIntegrityAsync(HD2MimntDbContext db)
    {
        using var connection = await db.OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO ModsFTS(ModsFTS) VALUES('integrity-check')";
        await command.ExecuteNonQueryAsync();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
