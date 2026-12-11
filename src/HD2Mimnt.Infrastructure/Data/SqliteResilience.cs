using Microsoft.Data.Sqlite;

namespace HD2Mimnt.Infrastructure.Data;

/// <summary>
/// 数据盘繁忙时的数据库操作重试。
/// 连接串的 DefaultTimeout 与 busy_timeout 已经把「短暂排队」消化在 SQLite 内部；
/// 这里只处理超时后仍失败的瞬时错误，把偶发 I/O 抖动从「操作失败」降级为「多等一会儿」。
/// 只包裹自带事务、失败时整体回滚的写方法，重试不会造成半提交。
/// </summary>
public static class SqliteResilience
{
    private const int MaxAttempts = 4;

    /// <summary>BUSY/LOCKED 是锁竞争，IOERR/PROTOCOL 是底层 I/O 短时失败；其余错误（如损坏）直接抛出。</summary>
    private static bool IsTransient(SqliteException exception)
        => exception.SqliteErrorCode is 5 or 6 or 10 or 15;

    public static Task RunAsync(Func<Task> action, CancellationToken cancellationToken = default)
        => RunAsync(async () =>
        {
            await action().ConfigureAwait(false);
            return true;
        }, cancellationToken);

    public static async Task<T> RunAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (SqliteException exception) when (attempt < MaxAttempts - 1 && IsTransient(exception))
            {
                await Task.Delay(Backoff(attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>100/200/400ms 递增，叠加 0~50ms 抖动，避免多个写入者同一时刻再次撞车。</summary>
    private static TimeSpan Backoff(int attempt)
        => TimeSpan.FromMilliseconds(100 * (1 << attempt) + Random.Shared.Next(0, 51));
}
