using HD2Mimnt.Core.Entities;

namespace HD2Mimnt.Core.Interfaces;

/// <summary>
/// 支持按页浏览在线模组的平台。不支持分页的平台由调用方退回默认浏览。
/// </summary>
public interface IPagedBrowsePlatform
{
    Task<PlatformSearchResult> BrowsePageAsync(ModBrowseFeed feed, int page, CancellationToken cancellationToken = default);
}
