using HD2Mimnt.Application.Services;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Repositories;
using Microsoft.Data.Sqlite;
using Xunit;
using HD2Mimnt.Infrastructure.Archive;

namespace HD2Mimnt.Tests.Services;

/// <summary>
/// 模组删除必须“先删库、后删文件”：数据库删除失败时源文件必须完整保留，供用户重试。
/// </summary>
[Trait("Category", "Slow")]
public sealed class ModDeletionSafetyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "HD2MimntDeleteSafety",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task DeleteMod_DatabaseFailure_KeepsSourceFilesAndRow()
    {
        Directory.CreateDirectory(_root);
        using var db = new HD2MimntDbContext(Path.Combine(_root, "hd2mimnt.db"));
        await db.InitializeDatabaseAsync();
        var repository = new ModRepository(db);
        var library = Path.Combine(_root, "library");
        var mods = new ModService(repository, library, new SharpCompressArchiveExtractor());

        var source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        await File.WriteAllBytesAsync(Path.Combine(source, "0123456789abcdef.patch_0"), [1, 3, 5, 7]);
        await File.WriteAllTextAsync(Path.Combine(source, "manifest.json"),
            """{"name":"Deletion Safety","version":"1.0"}""");
        var id = await mods.ImportModAsync(source);
        var mod = (await repository.GetByIdAsync(id))!;
        var sourceFile = Path.Combine(mod.Path, "0123456789abcdef.patch_0");
        Assert.True(File.Exists(sourceFile));

        using (var connection = await db.OpenConnectionAsync())
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "CREATE TRIGGER block_mod_delete BEFORE DELETE ON Mods BEGIN SELECT RAISE(ABORT, 'blocked'); END";
            await command.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<SqliteException>(() => mods.DeleteModAsync(id));

        Assert.True(File.Exists(sourceFile));
        Assert.NotNull(await repository.GetByIdAsync(id));
    }

    [Fact]
    public async Task DeleteMod_PathAtLibraryRoot_DoesNotDeleteLibrary()
    {
        Directory.CreateDirectory(_root);
        using var db = new HD2MimntDbContext(Path.Combine(_root, "hd2mimnt.db"));
        await db.InitializeDatabaseAsync();
        var repository = new ModRepository(db);
        var library = Path.Combine(_root, "library");
        var mods = new ModService(repository, library, new SharpCompressArchiveExtractor());

        var source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        await File.WriteAllBytesAsync(Path.Combine(source, "0123456789abcdef.patch_0"), [1, 3, 5, 7]);
        await File.WriteAllTextAsync(Path.Combine(source, "manifest.json"),
            """{"name":"Library Root Safety","version":"1.0"}""");
        var id = await mods.ImportModAsync(source);

        var sentinel = Path.Combine(library, "keep.txt");
        await File.WriteAllTextAsync(sentinel, "keep");
        using (var connection = await db.OpenConnectionAsync())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE Mods SET Path = @Path WHERE Id = @Id";
            command.Parameters.AddWithValue("@Path", library);
            command.Parameters.AddWithValue("@Id", id.ToString());
            await command.ExecuteNonQueryAsync();
        }

        Assert.True(await mods.DeleteModAsync(id));

        Assert.True(File.Exists(sentinel));
        Assert.True(Directory.Exists(library));
        Assert.Null(await repository.GetByIdAsync(id));
    }

    /// <summary>删库失败时配置引用必须原样保留，不能出现“配置里已消失但模组与文件仍在”。</summary>
    [Fact]
    public async Task DeleteMod_DatabaseFailure_KeepsProfileMembership()
    {
        Directory.CreateDirectory(_root);
        using var db = new HD2MimntDbContext(Path.Combine(_root, "hd2mimnt.db"));
        await db.InitializeDatabaseAsync();
        var repository = new ModRepository(db);
        var library = Path.Combine(_root, "library");
        var profileService = new ProfileService(new ProfileRepository(db), repository);
        var mods = new ModService(repository, library, new SharpCompressArchiveExtractor(), profileService: profileService);

        var id = await ImportSimpleModAsync(mods, "Membership Failure");
        var profileId = await profileService.CreateProfileAsync("失败保留");
        await profileService.SetModsEnabledAsync(profileId, new[] { id }, true);

        using (var connection = await db.OpenConnectionAsync())
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "CREATE TRIGGER block_mod_delete BEFORE DELETE ON Mods BEGIN SELECT RAISE(ABORT, 'blocked'); END";
            await command.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<SqliteException>(() => mods.DeleteModAsync(id));

        var profile = await profileService.GetProfileByIdAsync(profileId);
        Assert.NotNull(profile);
        Assert.Contains(profile!.Mods, item => item.ModId == id);
    }

    /// <summary>删库成功但目录被占用时，必须通知界面残留路径，不能静默吞掉清理失败。</summary>
    [Fact]
    public async Task DeleteMod_FileCleanupFailure_RaisesWarningAndKeepsDirectory()
    {
        Directory.CreateDirectory(_root);
        using var db = new HD2MimntDbContext(Path.Combine(_root, "hd2mimnt.db"));
        await db.InitializeDatabaseAsync();
        var repository = new ModRepository(db);
        var library = Path.Combine(_root, "library");
        var mods = new ModService(repository, library, new SharpCompressArchiveExtractor());

        var id = await ImportSimpleModAsync(mods, "Cleanup Warning");
        var mod = (await repository.GetByIdAsync(id))!;
        var warnings = new List<ModService.ModCleanupWarning>();
        mods.FileCleanupFailed += (_, warning) => warnings.Add(warning);

        using (var stream = new FileStream(Path.Combine(mod.Path, "0123456789abcdef.patch_0"),
                   FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.True(await mods.DeleteModAsync(id));

            Assert.Null(await repository.GetByIdAsync(id));
            Assert.True(Directory.Exists(mod.Path));
            var warning = Assert.Single(warnings);
            Assert.Equal(id, warning.ModId);
            Assert.Equal(mod.Name, warning.ModName);
            Assert.Equal(mod.Path, warning.Path);
            Assert.False(string.IsNullOrWhiteSpace(warning.Message));
        }
    }

    /// <summary>删库成功后配置成员随外键级联移除，配置清理不得再抛错阻断文件删除。</summary>
    [Fact]
    public async Task DeleteMod_Success_RemovesProfileMembership()
    {
        Directory.CreateDirectory(_root);
        using var db = new HD2MimntDbContext(Path.Combine(_root, "hd2mimnt.db"));
        await db.InitializeDatabaseAsync();
        var repository = new ModRepository(db);
        var library = Path.Combine(_root, "library");
        var profileService = new ProfileService(new ProfileRepository(db), repository);
        var mods = new ModService(repository, library, new SharpCompressArchiveExtractor(), profileService: profileService);

        var id = await ImportSimpleModAsync(mods, "Membership Success");
        var profileId = await profileService.CreateProfileAsync("成功清理");
        await profileService.SetModsEnabledAsync(profileId, new[] { id }, true);

        Assert.True(await mods.DeleteModAsync(id));

        var profile = await profileService.GetProfileByIdAsync(profileId);
        Assert.NotNull(profile);
        Assert.DoesNotContain(profile!.Mods, item => item.ModId == id);
    }

    private async Task<Guid> ImportSimpleModAsync(ModService mods, string name)
    {
        var source = Path.Combine(_root, "source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(source);
        await File.WriteAllBytesAsync(Path.Combine(source, "0123456789abcdef.patch_0"), [1, 3, 5, 7]);
        await File.WriteAllTextAsync(Path.Combine(source, "manifest.json"),
            $$"""{"name":"{{name}}","version":"1.0"}""");
        return await mods.ImportModAsync(source);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
