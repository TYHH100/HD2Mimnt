using HD2Mimnt.Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HD2Mimnt.Tests.Infrastructure;

/// <summary>数据盘抖动时的重试语义：只重试瞬时错误，非瞬时错误立即抛出。</summary>
public sealed class SqliteResilienceTests
{
    [Fact]
    public async Task RunAsync_RetriesBusyUntilSuccess()
    {
        var attempts = 0;

        var result = await SqliteResilience.RunAsync(() =>
        {
            attempts++;
            if (attempts < 3) throw new SqliteException("database is locked", 5);
            return Task.FromResult(attempts);
        });

        Assert.Equal(3, result);
    }

    [Fact]
    public async Task RunAsync_RetriesIoError()
    {
        var attempts = 0;

        await SqliteResilience.RunAsync(() =>
        {
            attempts++;
            if (attempts < 2) throw new SqliteException("disk I/O error", 10);
            return Task.CompletedTask;
        });

        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task RunAsync_DoesNotRetryPermanentError()
    {
        var attempts = 0;

        await Assert.ThrowsAsync<SqliteException>(() => SqliteResilience.RunAsync<int>(() =>
        {
            attempts++;
            throw new SqliteException("database disk image is malformed", 11);
        }));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task RunAsync_GivesUpAfterMaxAttempts()
    {
        var attempts = 0;

        await Assert.ThrowsAsync<SqliteException>(() => SqliteResilience.RunAsync(() =>
        {
            attempts++;
            throw new SqliteException("database is locked", 5);
        }));

        Assert.Equal(4, attempts);
    }
}
