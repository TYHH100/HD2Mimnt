namespace HD2Mimnt.Core.Entities;

/// <summary>用户在权限页为单个插件手动添加的额外只读位置（文件或目录）。</summary>
public sealed class PluginReadPath
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string PluginId { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
