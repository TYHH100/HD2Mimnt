namespace HD2Mimnt.Core.Tutorials;

/// <summary>
/// 引导配置的文件存储：一份配置一个 JSON 文件，名称取自配置标识。
/// 写入走临时文件再替换，避免保存中断留下半份配置。
/// </summary>
public sealed class TutorialDefinitionStore : ITutorialDefinitionStore
{
    private const string Extension = ".json";

    public TutorialDefinitionStore(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            throw new ArgumentException("引导配置目录不能为空。", nameof(directoryPath));
        DirectoryPath = Path.GetFullPath(directoryPath);
    }

    public string DirectoryPath { get; }

    public Task<IReadOnlyList<TutorialSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        var directory = DirectoryPath;
        if (!Directory.Exists(directory))
            return Task.FromResult<IReadOnlyList<TutorialSummary>>([]);

        // 列表只需要摘要：逐文件轻量解析，单份损坏不应让整个列表失败。
        return Task.Run<IReadOnlyList<TutorialSummary>>(() =>
        {
            var summaries = new List<TutorialSummary>();
            foreach (var file in Directory.EnumerateFiles(directory, "*" + Extension))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var definition = TutorialDefinitionJson.Deserialize(File.ReadAllText(file));
                    summaries.Add(new TutorialSummary(
                        definition.Id,
                        string.IsNullOrWhiteSpace(definition.Title) ? Path.GetFileNameWithoutExtension(file) : definition.Title,
                        definition.Description,
                        definition.Steps.Count,
                        definition.UpdatedUtc,
                        file));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    // 保留其它配置可用；具体失败在打开该文件时给出原因。
                }
            }

            return summaries.OrderByDescending(item => item.UpdatedUtc).ToList();
        }, cancellationToken);
    }

    public async Task<TutorialDefinition> LoadAsync(string id, CancellationToken cancellationToken = default)
    {
        var path = GetFilePath(id);
        if (!File.Exists(path))
            throw new InvalidDataException($"未找到引导配置：{id}");

        var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        return TutorialDefinitionJson.Deserialize(json);
    }

    public async Task SaveAsync(TutorialDefinition definition, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var directory = DirectoryPath;
        Directory.CreateDirectory(directory);

        var path = GetFilePath(definition.Id);
        var temporary = path + ".tmp";
        var json = TutorialDefinitionJson.Serialize(definition);
        try
        {
            await File.WriteAllTextAsync(temporary, json, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        var path = GetFilePath(id);
        if (!File.Exists(path)) return Task.FromResult(false);
        File.Delete(path);
        return Task.FromResult(true);
    }

    /// <summary>把配置标识映射成安全文件名；非法路径字符替换为下划线。</summary>
    public string GetFilePath(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("引导配置标识不能为空。", nameof(id));

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(id.Length);
        foreach (var ch in id)
            builder.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);

        var safe = builder.ToString().Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(safe)) safe = "tutorial";
        return Path.Combine(DirectoryPath, safe + Extension);
    }
}
