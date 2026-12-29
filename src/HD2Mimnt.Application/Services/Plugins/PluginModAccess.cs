using System.Globalization;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.Resources;
using HD2Mimnt.PluginSDK;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// 进程内直连仓储的 IPluginModAccess 实现（带权限校验）。
/// 插件宿主进程实际走 IPC + <see cref="PluginDataBroker"/>；本类保留给进程内调用与测试使用，
/// 行为与代理保持一致（不输出宿主路径）。
/// </summary>
public class PluginModAccess : IPluginModAccess
{
    private const int MaxTake = 200;
    private const int MaxListedFiles = 5000;

    private readonly IModRepository _modRepository;
    private readonly IPluginService _pluginService;
    private readonly string _pluginId;
    private readonly IModContentIndexRepository? _contentIndexRepository;

    public PluginModAccess(
        IModRepository modRepository,
        IPluginService pluginService,
        string pluginId,
        IModContentIndexRepository? contentIndexRepository = null)
    {
        _modRepository = modRepository;
        _pluginService = pluginService;
        _pluginId = pluginId;
        _contentIndexRepository = contentIndexRepository;
    }

    private async Task EnsureReadPermissionAsync(CancellationToken cancellationToken)
    {
        if (!await _pluginService.CheckPermissionAsync(_pluginId, "mods.read", cancellationToken))
        {
            throw new UnauthorizedAccessException($"Plugin '{_pluginId}' does not have 'mods.read' permission");
        }
    }

    public async Task<PluginModInfo?> GetModAsync(Guid modId, CancellationToken cancellationToken = default)
    {
        await EnsureReadPermissionAsync(cancellationToken);
        var mod = await _modRepository.GetByIdAsync(modId, cancellationToken);
        return mod == null ? null : MapToPluginModInfo(mod);
    }

    public async Task<List<PluginModInfo>> GetAllModsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadPermissionAsync(cancellationToken);
        var mods = await _modRepository.GetAllAsync(cancellationToken);
        return mods.Select(MapToPluginModInfo).ToList();
    }

    public async Task<List<PluginModInfo>> GetModsByCategoryAsync(string category, CancellationToken cancellationToken = default)
    {
        await EnsureReadPermissionAsync(cancellationToken);

        // Parse category string to enum
        if (!Enum.TryParse<Core.Enums.ModCategory>(category, true, out var categoryEnum))
        {
            return new List<PluginModInfo>();
        }

        var mods = await _modRepository.GetByCategoryAsync(categoryEnum, cancellationToken);
        return mods.Select(MapToPluginModInfo).ToList();
    }

    public async Task<List<PluginModInfo>> GetModsByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        await EnsureReadPermissionAsync(cancellationToken);
        var mods = await _modRepository.GetByTagAsync(tag, cancellationToken);
        return mods.Select(MapToPluginModInfo).ToList();
    }

    public async Task<PluginModSearchResult> SearchModsAsync(string? query, int skip = 0, int take = 50, CancellationToken cancellationToken = default)
    {
        await EnsureReadPermissionAsync(cancellationToken);
        var normalizedSkip = Math.Max(0, skip);
        var normalizedTake = Math.Clamp(take <= 0 ? 50 : take, 1, MaxTake);
        var text = query?.Trim() ?? string.Empty;

        var mods = (await _modRepository.GetAllAsync(cancellationToken)).ToList();
        var filtered = text.Length == 0
            ? mods
            : mods.Where(mod =>
                mod.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
                || (mod.Description?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
                || (mod.Author?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
                || (mod.Tags?.Any(tag => tag.Contains(text, StringComparison.OrdinalIgnoreCase)) ?? false)
                || (mod.UserTags?.Any(tag => tag.Contains(text, StringComparison.OrdinalIgnoreCase)) ?? false)).ToList();

        return new PluginModSearchResult
        {
            Total = filtered.Count,
            Skip = normalizedSkip,
            Take = normalizedTake,
            Items = filtered
                .OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase)
                .Skip(normalizedSkip)
                .Take(normalizedTake)
                .Select(MapToPluginModInfo)
                .ToList()
        };
    }

    public async Task<List<PluginModFileInfo>> GetModFilesAsync(Guid modId, CancellationToken cancellationToken = default)
    {
        await EnsureReadPermissionAsync(cancellationToken);
        var mod = await _modRepository.GetByIdAsync(modId, cancellationToken);
        var files = new List<PluginModFileInfo>();
        if (mod is null || string.IsNullOrWhiteSpace(mod.Path) || !Directory.Exists(mod.Path))
        {
            return files;
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        foreach (var file in Directory.EnumerateFiles(mod.Path, "*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(file);
            files.Add(new PluginModFileInfo
            {
                RelativePath = Path.GetRelativePath(mod.Path, file).Replace('\\', '/'),
                Size = info.Length,
                Extension = info.Extension,
                LastModified = info.LastWriteTimeUtc
            });

            if (files.Count >= MaxListedFiles)
            {
                break;
            }
        }

        files.Sort((left, right) => string.Compare(left.RelativePath, right.RelativePath, StringComparison.OrdinalIgnoreCase));
        return files;
    }

    public async Task<List<PluginModResourceInfo>> GetModResourcesAsync(Guid modId, CancellationToken cancellationToken = default)
    {
        await EnsureReadPermissionAsync(cancellationToken);
        var resources = new List<PluginModResourceInfo>();
        if (_contentIndexRepository is null)
        {
            return resources;
        }

        var entries = await _contentIndexRepository.GetByModAsync(modId, cancellationToken);
        foreach (var entry in entries)
        {
            if (entry.Kind != ModContentKind.PatchResource || string.IsNullOrEmpty(entry.TypeId))
            {
                continue;
            }

            ResourceTypeDefinition? definition = null;
            if (ulong.TryParse(entry.TypeId, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var typeId))
            {
                definition = ResourceTypeCatalog.All.FirstOrDefault(type => type.Id == typeId);
            }

            resources.Add(new PluginModResourceInfo
            {
                RelativePath = entry.RelativePath,
                TypeId = entry.TypeId,
                ResourceId = entry.ResourceId ?? string.Empty,
                TypeName = definition?.Name ?? string.Empty,
                DisplayName = definition?.DisplayName ?? string.Empty,
                DataSize = entry.DataSize,
                StreamSize = entry.StreamSize,
                GpuSize = entry.GpuSize,
                DataOffset = entry.DataOffset
            });
        }

        return resources;
    }

    /// <summary>
    /// Map Core.Entities.Mod to PluginSDK.PluginModInfo (DTO)
    /// This prevents plugins from accessing internal implementation details
    /// </summary>
    private static PluginModInfo MapToPluginModInfo(Core.Entities.Mod mod)
        => PluginDataMapper.ToModInfo(mod);
}
