using HD2Mimnt.Core.Entities;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Repositories;
using Xunit;

namespace HD2Mimnt.Tests.Repositories;

public class PluginExecutionRepositoryTests : IDisposable
{
    private const string PluginId = "test.history.plugin";
    private readonly HD2MimntDbContext _dbContext;
    private readonly PluginExecutionRepository _repository;
    private readonly string _testDbPath;

    public PluginExecutionRepositoryTests()
    {
        _testDbPath = Path.Combine(Path.GetTempPath(), $"test_plugin_history_{Guid.NewGuid()}.db");
        _dbContext = new HD2MimntDbContext(_testDbPath);
        _dbContext.InitializeDatabaseAsync().Wait();
        _repository = new PluginExecutionRepository(_dbContext);

        using var connection = _dbContext.OpenConnectionAsync().GetAwaiter().GetResult();
        using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT INTO Plugins (Id, Name, Version, ManifestPath, AssemblyPath, InstalledAt, Enabled, PermissionMode)
            VALUES (@Id, @Name, @Version, @ManifestPath, @AssemblyPath, @InstalledAt, 1, 'Sandbox')";
        command.Parameters.AddWithValue("@Id", PluginId);
        command.Parameters.AddWithValue("@Name", "History Plugin");
        command.Parameters.AddWithValue("@Version", "1.0.0");
        command.Parameters.AddWithValue("@ManifestPath", "manifest.json");
        command.Parameters.AddWithValue("@AssemblyPath", "plugin.dll");
        command.Parameters.AddWithValue("@InstalledAt", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        try
        {
            if (File.Exists(_testDbPath))
            {
                File.Delete(_testDbPath);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private Task SeedAsync(int count)
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        return Task.WhenAll(Enumerable.Range(0, count).Select(i => _repository.AddAsync(new PluginExecutionHistory
        {
            Id = Guid.NewGuid().ToString(),
            PluginId = PluginId,
            Command = $"cmd{i}",
            StartTime = start.AddMinutes(i),
            EndTime = start.AddMinutes(i).AddSeconds(1),
            Status = "Completed",
            Result = $"result-{i}"
        })));
    }

    [Fact]
    public async Task GetByPluginIdAsync_ZeroLimit_ReturnsAllRecordsNewestFirst()
    {
        await SeedAsync(5);

        var all = await _repository.GetByPluginIdAsync(PluginId, 0);

        Assert.Equal(5, all.Count);
        Assert.Equal("cmd4", all[0].Command);
        Assert.Equal("cmd0", all[^1].Command);
        Assert.Equal("result-4", all[0].Result);
    }

    [Fact]
    public async Task GetByPluginIdAsync_PositiveLimit_ReturnsNewestRecordsOnly()
    {
        await SeedAsync(5);

        var limited = await _repository.GetByPluginIdAsync(PluginId, 2);

        Assert.Equal(2, limited.Count);
        Assert.Equal("cmd4", limited[0].Command);
        Assert.Equal("cmd3", limited[1].Command);
    }

    [Fact]
    public async Task GetByPluginIdAsync_WithOffset_ReturnsDistinctPages()
    {
        await SeedAsync(5);

        var page1 = await _repository.GetByPluginIdAsync(PluginId, 2, 0);
        var page2 = await _repository.GetByPluginIdAsync(PluginId, 2, 2);

        Assert.Equal(new[] { "cmd4", "cmd3" }, page1.Select(e => e.Command));
        Assert.Equal(new[] { "cmd2", "cmd1" }, page2.Select(e => e.Command));
    }

    [Fact]
    public async Task TrimAsync_KeepLatestAndClearAll_Work()
    {
        await SeedAsync(5);

        Assert.Equal(3, await _repository.TrimAsync(PluginId, 2));
        var remaining = await _repository.GetByPluginIdAsync(PluginId, 0);
        Assert.Equal(new[] { "cmd4", "cmd3" }, remaining.Select(e => e.Command));

        Assert.Equal(2, await _repository.TrimAsync(PluginId, 0));
        Assert.Empty(await _repository.GetByPluginIdAsync(PluginId, 0));
    }

    [Fact]
    public async Task AddAsync_OverlongResult_IsTruncated()
    {
        await _repository.AddAsync(new PluginExecutionHistory
        {
            Id = Guid.NewGuid().ToString(),
            PluginId = PluginId,
            Command = "long",
            StartTime = DateTime.UtcNow,
            Status = "Completed",
            Result = new string('x', PluginExecutionRepository.MaxTextLength + 100)
        });

        var record = Assert.Single(await _repository.GetByPluginIdAsync(PluginId, 0));
        Assert.Contains("已截断", record.Result);
        Assert.True(record.Result!.Length <= PluginExecutionRepository.MaxTextLength + 10);
    }
}
