using HD2Mimnt.Application.Services;

namespace HD2Mimnt.UI.Services;

public interface IFileLogService
{
    /// <summary>当天正在写入的日志文件（界面显示与“打开所在目录”用）。</summary>
    string LogFilePath { get; }

    Task<IReadOnlyList<string>> ReadRecentAsync(int maxLines, CancellationToken cancellationToken = default);
    Task ExportAsync(string destinationPath, CancellationToken cancellationToken = default);

    /// <summary>按当前保留天数清理过期日志分片；保留天数设置变更后可直接调用。</summary>
    void TrimExpired();
}

/// <summary>
/// 日志文件按天分片：application-yyyy-MM-dd.log。单日超过上限时再滚出
/// application-yyyy-MM-dd_HHmmss.log，保证任何时刻单个文件都不会无限增长。
/// </summary>
public sealed class FileLogService : IFileLogService
{
    private readonly string _directory;
    private readonly string _fileStem;
    private readonly Func<int> _retentionDays;

    public FileLogService(string logDirectory, Func<int>? retentionDays = null)
    {
        _directory = logDirectory;
        _fileStem = "application";
        _retentionDays = retentionDays ?? (() => 30);
        Directory.CreateDirectory(_directory);
        // 构造即做一次过期清理：升级后旧日志不会一直留着。
        TrimExpired();
    }

    public void TrimExpired() => FileLogProvider.TrimExpired(_directory, _fileStem, _retentionDays());

    public string LogFilePath => CurrentLogPath(_directory, _fileStem);

    internal static string CurrentLogPath(string directory, string fileStem) =>
        Path.Combine(directory, $"{fileStem}-{DateTime.Now:yyyy-MM-dd}.log");

    public async Task<IReadOnlyList<string>> ReadRecentAsync(int maxLines, CancellationToken cancellationToken = default)
    {
        if (maxLines <= 0) return Array.Empty<string>();
        var collected = new List<string>();
        // 新文件在前：先读今天的，读满就不再碰更早的文件。
        foreach (var file in LogFiles().AsEnumerable().Reverse())
        {
            if (collected.Count >= maxLines) break;
            var tail = await Task.Run(() => ReadTail(file, maxLines - collected.Count, cancellationToken), cancellationToken);
            collected.InsertRange(0, tail);
        }

        return collected;
    }

    public async Task ExportAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        await using var target = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        foreach (var source in LogFiles())
        {
            if (!File.Exists(source)) continue;
            try
            {
                await using var input = new FileStream(source, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                await input.CopyToAsync(target, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 单个分片读取失败不影响整次导出。
            }
        }
    }

    /// <summary>按时间升序返回参与读取/导出的日志分片（含旧版本的单文件日志）。</summary>
    private IReadOnlyList<string> LogFiles()
    {
        var files = new List<string>();
        var legacy = Path.Combine(_directory, $"{_fileStem}.log");
        if (File.Exists(legacy)) files.Add(legacy);
        files.AddRange(Directory.GetFiles(_directory, $"{_fileStem}-*.log")
            .OrderBy(path => path, StringComparer.Ordinal));
        return files;
    }

    private static IReadOnlyList<string> ReadTail(string path, int maxLines, CancellationToken cancellationToken)
    {
        if (maxLines <= 0 || !File.Exists(path)) return Array.Empty<string>();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        // 从尾部反向读取：同时限制字节数与行数。
        const int byteLimit = 8 * 1024 * 1024;
        var blocks = new List<byte[]>();
        var position = stream.Length;
        var bytesRead = 0;
        var lineBreaks = 0;
        while (position > 0 && bytesRead < byteLimit && lineBreaks <= maxLines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var length = (int)Math.Min(64 * 1024, Math.Min(position, byteLimit - bytesRead));
            position -= length;
            stream.Position = position;
            var block = new byte[length];
            var read = 0;
            while (read < length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = stream.Read(block, read, length - read);
                if (count == 0) break;
                read += count;
            }
            if (read != length) Array.Resize(ref block, read);
            lineBreaks += block.Count(value => value == (byte)'\n');
            blocks.Add(block);
            bytesRead += length;
        }
        blocks.Reverse();
        var text = System.Text.Encoding.UTF8.GetString(blocks.SelectMany(block => block).ToArray());
        if (position > 0)
        {
            var boundary = text.IndexOf('\n');
            text = boundary >= 0 ? text[(boundary + 1)..] : string.Empty;
        }
        var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines.TakeLast(maxLines).ToArray();
    }
}
