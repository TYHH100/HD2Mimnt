namespace HD2Mimnt.Application.Services;

/// <summary>纹理降采样备份的占用统计，供 UI 提示用户清理，避免十几 G 备份长期滞留。</summary>
public sealed record TextureBackupInfo(string DirectoryPath, long TotalBytes, int BatchCount)
{
    public bool Exists => TotalBytes > 0 || BatchCount > 0;
    public string SizeText => TotalBytes <= 0
        ? "0 MB"
        : TotalBytes < 1024L * 1024
            ? $"{TotalBytes / 1024.0:F1} KB"
            : TotalBytes < 1024L * 1024 * 1024
                ? $"{TotalBytes / (1024.0 * 1024.0):F1} MB"
                : $"{TotalBytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
}

/// <summary>
/// 纹理降采样备份的查询与清理：备份保存在应用数据目录，降采样只用于失败回滚，
/// 改写成功后即可由用户确认删除。目录不存在或为空时统计为空，不抛异常。
/// </summary>
public sealed class TextureBackupService(string backupRoot)
{
    private string BackupDirectory => Path.Combine(backupRoot, "TextureDownscale");

    /// <summary>目录不存在则用根目录本身提示；只有统计/清理时才接触文件系统。</summary>
    public string DirectoryPath => BackupRoot;

    public string BackupRoot => backupRoot;

    public Task<TextureBackupInfo> GetInfoAsync(CancellationToken token = default)
        => Task.Run(() =>
        {
            if (!Directory.Exists(BackupDirectory)) return new TextureBackupInfo(BackupDirectory, 0, 0);
            long bytes = 0;
            var batches = 0;
            foreach (var directory in Directory.EnumerateDirectories(BackupDirectory))
            {
                token.ThrowIfCancellationRequested();
                batches++;
                foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                {
                    try { bytes += new FileInfo(file).Length; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
            }
            return new TextureBackupInfo(BackupDirectory, bytes, batches);
        }, token);

    /// <summary>删除纹理降采样备份目录。调用方须先经用户二次确认。</summary>
    public Task DeleteAsync(CancellationToken token = default)
        => Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (Directory.Exists(BackupDirectory))
                Directory.Delete(BackupDirectory, recursive: true);
        }, token);
}