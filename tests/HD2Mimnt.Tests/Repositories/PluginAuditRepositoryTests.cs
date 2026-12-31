using HD2Mimnt.Core.Entities;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Repositories;
using Xunit;

namespace HD2Mimnt.Tests.Repositories;

public class PluginAuditRepositoryTests : IDisposable
{
    private const string PluginId = "test.audit.plugin";
    private readonly HD2MimntDbContext _dbContext;
    private readonly PluginAuditRepository _repository;
    private readonly string _testDbPath;

    public PluginAuditRepositoryTests()
    {
        _testDbPath = Path.Combine(Path.GetTempPath(), $"test_plugin_audit_{Guid.NewGuid()}.db");
        _dbContext = new HD2MimntDbContext(_testDbPath);
        _dbContext.InitializeDatabaseAsync().Wait();
        _repository = new PluginAuditRepository(_dbContext);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        try
        {
            if (File.Exists(_testDbPath)) File.Delete(_testDbPath);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static PluginAuditEntry NewEntry(int index, string? traceId = null, string? parentId = null)
        => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            PluginId = PluginId,
            TraceId = traceId ?? string.Empty,
            ParentId = parentId,
            Kind = PluginAuditKinds.Command,
            Action = $"cmd{index}",
            Summary = $"执行命令 cmd{index}",
            Status = PluginAuditStatuses.Success,
            StartedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(index),
            DurationMs = index
        };

    [Fact]
    public async Task AddAsync_BuildsHashChain_AndVerifyPasses()
    {
        for (var i = 0; i < 5; i++)
        {
            await _repository.AddAsync(NewEntry(i));
        }

        var chain = await _repository.GetChainAsync(PluginId);
        var integrity = await _repository.VerifyChainAsync(PluginId);

        Assert.Equal(5, chain.Count);
        Assert.Equal(PluginAuditEntry.GenesisHash, chain[0].PrevHash);
        for (var i = 1; i < chain.Count; i++)
        {
            Assert.Equal(chain[i - 1].Hash, chain[i].PrevHash);
        }
        Assert.Equal(chain[^1].Hash, chain[^1].ComputeHash());
        Assert.True(integrity.Valid);
        Assert.Equal(5, integrity.EntryCount);
        Assert.Null(integrity.BrokenIndex);
    }

    [Fact]
    public async Task GetByPluginIdAsync_ReturnsNewestFirst_AndHonorsLimit()
    {
        for (var i = 0; i < 5; i++)
        {
            await _repository.AddAsync(NewEntry(i));
        }

        var all = await _repository.GetByPluginIdAsync(PluginId, 0);
        var limited = await _repository.GetByPluginIdAsync(PluginId, 2);

        Assert.Equal(5, all.Count);
        Assert.Equal("cmd4", all[0].Action);
        Assert.Equal(2, limited.Count);
        Assert.Equal("cmd4", limited[0].Action);
        Assert.Equal("cmd3", limited[1].Action);
    }

    [Fact]
    public async Task VerifyChainAsync_TamperedRecord_IsDetected()
    {
        for (var i = 0; i < 3; i++)
        {
            await _repository.AddAsync(NewEntry(i));
        }

        using (var connection = await _dbContext.OpenConnectionAsync())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE PluginAuditLog SET Summary = '篡改后的摘要' WHERE Action = 'cmd1'";
            await command.ExecuteNonQueryAsync();
        }

        var integrity = await _repository.VerifyChainAsync(PluginId);

        Assert.False(integrity.Valid);
        Assert.NotNull(integrity.BrokenIndex);
        Assert.Contains("哈希", integrity.Message ?? string.Empty);
    }

    [Fact]
    public async Task VerifyChainAsync_DeletedTailRecord_IsDetectedByChainHead()
    {
        for (var i = 0; i < 3; i++)
        {
            await _repository.AddAsync(NewEntry(i));
        }

        using (var connection = await _dbContext.OpenConnectionAsync())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM PluginAuditLog WHERE Action = 'cmd2'";
            await command.ExecuteNonQueryAsync();
        }

        var integrity = await _repository.VerifyChainAsync(PluginId);

        Assert.False(integrity.Valid);
        Assert.Equal(2, integrity.EntryCount);
        Assert.Contains("链头", integrity.Message ?? string.Empty);
    }

    [Fact]
    public async Task AddAsync_ConcurrentWrites_KeepChainValid()
    {
        var tasks = Enumerable.Range(0, 20).Select(i => _repository.AddAsync(NewEntry(i)));
        await Task.WhenAll(tasks);

        var integrity = await _repository.VerifyChainAsync(PluginId);

        Assert.True(integrity.Valid);
        Assert.Equal(20, integrity.EntryCount);
    }

    [Fact]
    public async Task VerifyChainAsync_EmptyPlugin_IsValid()
    {
        var integrity = await _repository.VerifyChainAsync(PluginId);

        Assert.True(integrity.Valid);
        Assert.Equal(0, integrity.EntryCount);
    }

    [Fact]
    public async Task AddAsync_AfterChainHeadDeleted_RecordsSecurityEntryInsteadOfSilentRebuild()
    {
        for (var i = 0; i < 3; i++)
        {
            await _repository.AddAsync(NewEntry(i));
        }

        // 模拟外部删改：删除链头登记行后再写入
        await using var connection = await _dbContext.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM PluginAuditChainHeads WHERE PluginId = @PluginId";
        command.Parameters.AddWithValue("@PluginId", PluginId);
        await command.ExecuteNonQueryAsync();

        await _repository.AddAsync(NewEntry(3));

        var chain = await _repository.GetChainAsync(PluginId);
        Assert.Equal(5, chain.Count);
        var anomaly = chain.Single(e => e.Action == "audit.chain");
        Assert.Equal(PluginAuditKinds.Security, anomaly.Kind);
        Assert.Equal(PluginAuditStatuses.Blocked, anomaly.Status);
        // 续接后链本身仍然完整：异常靠这条记录暴露，而不是靠链断裂
        var integrity = await _repository.VerifyChainAsync(PluginId);
        Assert.True(integrity.Valid);
        Assert.Equal(5, integrity.EntryCount);
    }

    [Fact]
    public async Task GetByPluginIdAsync_WithOffset_ReturnsDistinctPages()
    {
        for (var i = 0; i < 5; i++)
        {
            await _repository.AddAsync(NewEntry(i));
        }

        var page1 = await _repository.GetByPluginIdAsync(PluginId, 2, 0);
        var page2 = await _repository.GetByPluginIdAsync(PluginId, 2, 2);

        Assert.Equal(new[] { "cmd4", "cmd3" }, page1.Select(e => e.Action));
        Assert.Equal(new[] { "cmd2", "cmd1" }, page2.Select(e => e.Action));
    }

    [Fact]
    public async Task TrimAsync_KeepLatest_KeepsHashChainValid()
    {
        for (var i = 0; i < 5; i++)
        {
            await _repository.AddAsync(NewEntry(i));
        }

        var removed = await _repository.TrimAsync(PluginId, 2);

        Assert.Equal(3, removed);
        var chain = await _repository.GetChainAsync(PluginId);
        Assert.Equal(new[] { "cmd3", "cmd4" }, chain.Select(e => e.Action));
        Assert.NotEqual(PluginAuditEntry.GenesisHash, chain[0].PrevHash);
        var integrity = await _repository.VerifyChainAsync(PluginId);
        Assert.True(integrity.Valid);
        Assert.Equal(2, integrity.EntryCount);

        await _repository.AddAsync(NewEntry(5));
        Assert.True((await _repository.VerifyChainAsync(PluginId)).Valid);
    }

    [Fact]
    public async Task TrimAsync_ClearAll_RemovesRecordsAndChainHead()
    {
        for (var i = 0; i < 3; i++)
        {
            await _repository.AddAsync(NewEntry(i));
        }

        Assert.Equal(3, await _repository.TrimAsync(PluginId, 0));
        Assert.Empty(await _repository.GetChainAsync(PluginId));
        var integrity = await _repository.VerifyChainAsync(PluginId);
        Assert.True(integrity.Valid);
        Assert.Equal(0, integrity.EntryCount);

        await _repository.AddAsync(NewEntry(3));
        Assert.True((await _repository.VerifyChainAsync(PluginId)).Valid);
    }
}
