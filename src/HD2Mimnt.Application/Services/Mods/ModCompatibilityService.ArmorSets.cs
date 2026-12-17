using HD2Mimnt.Core.Entities;

namespace HD2Mimnt.Application.Services;

public sealed partial class ModCompatibilityService
{
    /// <summary>
    /// Returns the dynamically fetched armor set index snapshot. A missing provider is
    /// reported as an error snapshot so the settings page can degrade without throwing.
    /// </summary>
    public Task<ArmorSetIndexSnapshot> GetArmorSetIndexAsync(bool refresh = false,
        CancellationToken cancellationToken = default)
        => _armorSets?.GetAsync(refresh, cancellationToken)
           ?? Task.FromResult(new ArmorSetIndexSnapshot
           {
               Source = string.Empty,
               UpdateError = "护甲套装索引服务未配置。"
           });
}
