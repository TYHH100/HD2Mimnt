using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Storage;
using HD2Mimnt.Infrastructure.Archive;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Repositories;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HD2Mimnt.Tests.Services;

public sealed class OrphanModCleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "HD2MimntOrphanCleanup",
        Guid.NewGuid().ToString("N"));
    private readonly string _library;
    private readonly HD2MimntDbContext _dbContext;
    private readonly ModRepository _repository;
    private readonly ModService _service;

    public OrphanModCleanupTests()
    {
        Directory.CreateDirectory(_root);
        _library = Path.Combine(_root, "library");
        Directory.CreateDirectory(_library);
        _dbContext = new HD2MimntDbContext(Path.Combine(_root, "hd2mimnt.db"));
        _dbContext.InitializeDatabaseAsync().GetAwaiter().GetResult();
        _repository = new ModRepository(_dbContext);
        _service = new ModService(_repository, _library, new SharpCompressArchiveExtractor());
    }

    [Fact]
    public async Task GetOrphanModDirectoriesAsync_ReturnsOnlyUnreferencedGuidDirectories()
    {
        var modDir = Path.Combine(_library, Guid.NewGuid().ToString());
        Directory.CreateDirectory(modDir);
        var mod = await AddModAsync("Current", modDir);

        var versionDir = Path.Combine(_library, Guid.NewGuid().ToString());
        Directory.CreateDirectory(versionDir);
        var versionMod = ModVersionStore.Clone(mod);
        versionMod.Path = versionDir;
        versionMod.ThumbnailPath = string.Empty;
        await new ModVersionStore(_library).WriteAsync(mod.Id,
            [new LocalModVersion(Guid.NewGuid(), DateTime.UtcNow, versionMod)]);

        var orphanDir = Path.Combine(_library, Guid.NewGuid().ToString());
        Directory.CreateDirectory(orphanDir);
        await File.WriteAllTextAsync(Path.Combine(orphanDir, "leftover.txt"), "leftover");

        var staleOrphanDir = Path.Combine(_library, Guid.NewGuid().ToString());
        Directory.CreateDirectory(staleOrphanDir);
        var deletedId = Guid.NewGuid();
        await new ModVersionStore(_library).WriteAsync(deletedId,
            [new LocalModVersion(Guid.NewGuid(), DateTime.UtcNow, new Mod
            {
                Id = deletedId, Name = "Deleted", Version = "1.0", Path = staleOrphanDir,
                ThumbnailPath = string.Empty, ImportedAt = DateTime.UtcNow, ModifiedAt = DateTime.UtcNow
            })]);

        Directory.CreateDirectory(Path.Combine(_library, "thumbnails"));
        Directory.CreateDirectory(Path.Combine(_library, "not-a-guid"));

        var orphans = await _service.GetOrphanModDirectoriesAsync();

        Assert.Equal(2, orphans.Count);
        Assert.Contains(orphans, item => item.Path == orphanDir);
        Assert.Contains(orphans, item => item.Path == staleOrphanDir);
        Assert.DoesNotContain(orphans, item => item.Path == modDir);
        Assert.DoesNotContain(orphans, item => item.Path == versionDir);
    }

    [Fact]
    public async Task CleanupOrphanModDirectoriesAsync_DeletesOnlyValidatedOrphans()
    {
        var modDir = Path.Combine(_library, Guid.NewGuid().ToString());
        Directory.CreateDirectory(modDir);
        await AddModAsync("Keep", modDir);
        var orphanDir = Path.Combine(_library, Guid.NewGuid().ToString());
        Directory.CreateDirectory(orphanDir);
        await File.WriteAllTextAsync(Path.Combine(orphanDir, "leftover.txt"), "leftover");
        var outsideDir = Path.Combine(_root, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outsideDir);

        var result = await _service.CleanupOrphanModDirectoriesAsync(
            [orphanDir, modDir, _library, outsideDir, Path.Combine(_library, Guid.NewGuid().ToString())]);

        Assert.Equal(1, result.RemovedCount);
        Assert.Equal(4, result.SkippedCount);
        Assert.Equal(0, result.FailedCount);
        Assert.False(Directory.Exists(orphanDir));
        Assert.True(Directory.Exists(modDir));
        Assert.True(Directory.Exists(outsideDir));
        Assert.True(Directory.Exists(_library));
    }

    [Fact]
    public async Task CleanupOrphanModDirectoriesAsync_LockedDirectory_ReportsFailureAndKeepsDirectory()
    {
        var orphanDir = Path.Combine(_library, Guid.NewGuid().ToString());
        Directory.CreateDirectory(orphanDir);
        var file = Path.Combine(orphanDir, "locked.txt");
        await File.WriteAllTextAsync(file, "locked");
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var result = await _service.CleanupOrphanModDirectoriesAsync([orphanDir]);

            Assert.Equal(0, result.RemovedCount);
            Assert.Equal(1, result.FailedCount);
            Assert.NotEmpty(result.Errors);
            Assert.True(Directory.Exists(orphanDir));
        }
        Assert.True(File.Exists(file));
    }

    private async Task<Mod> AddModAsync(string name, string path)
    {
        var mod = new Mod
        {
            Id = Guid.NewGuid(),
            Name = name,
            Version = "1.0",
            Path = path,
            ImportedAt = DateTime.UtcNow,
            ModifiedAt = DateTime.UtcNow
        };
        await _repository.AddAsync(mod);
        return mod;
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
