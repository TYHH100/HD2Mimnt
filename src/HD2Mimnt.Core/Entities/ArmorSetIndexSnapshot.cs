using HD2Mimnt.Core.ModelPreview;

namespace HD2Mimnt.Core.Entities;

/// <summary>In-memory snapshot of the dynamically fetched armor set index.</summary>
public sealed class ArmorSetIndexSnapshot
{
    public ArmorSetIndex Index { get; init; } = ArmorSetIndex.Empty;
    public string CachePath { get; init; } = string.Empty;
    public DateTime? UpdatedAtUtc { get; init; }
    public string Source { get; init; } = string.Empty;
    public string? UpdateError { get; init; }
}
