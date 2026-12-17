using HD2Mimnt.Core.Entities;

namespace HD2Mimnt.Core.Interfaces;

public interface ICompatibilityResourceNames
{
    Task<CompatibilityResourceNames> GetAsync(bool refresh = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads only the persisted snapshot. Consumers that must not trigger network I/O
    /// (for example model preview) use this overload instead of <see cref="GetAsync"/>.
    /// </summary>
    Task<CompatibilityResourceNames?> GetCachedAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<CompatibilityResourceNames?>(null);
}
