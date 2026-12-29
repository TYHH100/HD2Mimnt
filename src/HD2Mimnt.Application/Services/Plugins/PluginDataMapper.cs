using HD2Mimnt.Core.Entities;
using HD2Mimnt.PluginSDK;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// Core 实体 → PluginSDK DTO 的统一映射。
/// 不输出宿主文件路径：<see cref="PluginModInfo.SourcePath"/> 自 1.6.0 起恒为空字符串，
/// 需要读取内容的插件必须经 <see cref="IPluginArchiveAccess"/>（受权限、路径约束与大小上限保护）。
/// </summary>
internal static class PluginDataMapper
{
    public static PluginModInfo ToModInfo(Mod mod)
    {
        var tags = new List<string>();
        if (mod.Tags is { Count: > 0 })
        {
            tags.AddRange(mod.Tags);
        }

        if (mod.UserTags is { Count: > 0 })
        {
            foreach (var tag in mod.UserTags)
            {
                if (!tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                {
                    tags.Add(tag);
                }
            }
        }

        return new PluginModInfo
        {
            Id = mod.Id,
            Name = mod.Name,
            Description = mod.Description,
            Version = mod.Version,
            Author = mod.Author,
            Category = mod.Category.ToString(),
            Tags = tags,
            SourcePath = string.Empty,
            FileCount = 0,
            TotalSize = mod.Size,
            ImportedAt = mod.ImportedAt,
            Metadata = new Dictionary<string, string>()
        };
    }

    public static PluginProfileInfo ToProfileInfo(Profile profile) => new()
    {
        Id = profile.Id,
        Name = profile.Name,
        Description = profile.Description,
        IsActive = profile.IsActive,
        ModCount = profile.Mods.Count(item => item.Enabled),
        CreatedAt = profile.CreatedAt
    };
}
