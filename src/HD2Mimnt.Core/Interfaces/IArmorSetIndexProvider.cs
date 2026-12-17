namespace HD2Mimnt.Core.Interfaces;

/// <summary>
/// Supplies the armor set index used by model preview and other features. Implementations
/// fetch the index from the online filediver data library on explicit request and cache it
/// locally; the data is never embedded in the application binaries.
/// </summary>
public interface IArmorSetIndexProvider
{
    /// <summary>Gets the snapshot, downloading or refreshing it when required.</summary>
    Task<HD2Mimnt.Core.Entities.ArmorSetIndexSnapshot> GetAsync(bool refresh = false,
        CancellationToken cancellationToken = default);

    /// <summary>Reads only the persisted snapshot and never starts a download.</summary>
    Task<HD2Mimnt.Core.Entities.ArmorSetIndexSnapshot?> GetCachedAsync(
        CancellationToken cancellationToken = default)
        => Task.FromResult<HD2Mimnt.Core.Entities.ArmorSetIndexSnapshot?>(null);
}
