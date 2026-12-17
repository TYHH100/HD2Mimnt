using System.Globalization;

namespace HD2Mimnt.Core.ModelPreview;

/// <summary>
/// Armor selection semantics shared by the preview worker and UI. Selecting a merged
/// armor-set option keeps every mesh whose archive list intersects the option ids, plus
/// shared/unresolved meshes whose archive list is empty.
/// </summary>
public static class ModelPreviewArmorSelection
{
    public const string AllId = "__all__";

    public static IReadOnlyList<ModelPreviewMesh> Filter(
        IReadOnlyList<ModelPreviewMesh> meshes,
        IReadOnlyList<string>? armorIds)
    {
        ArgumentNullException.ThrowIfNull(meshes);
        if (armorIds is not { Count: > 0 })
            return meshes;
        if (armorIds.Any(static id => string.IsNullOrWhiteSpace(id) ||
                                      string.Equals(id, AllId, StringComparison.OrdinalIgnoreCase)))
            return meshes;
        return meshes
            .Where(mesh => mesh.ArmorIds.Count == 0 ||
                           armorIds.Any(id => mesh.ArmorIds.Contains(id, StringComparer.OrdinalIgnoreCase)))
            .ToArray();
    }
}

/// <summary>
/// Applies a parsed <see cref="ArmorSetIndex"/> to a preview result: maps each mesh Unit
/// to the archive hashes of the kits that reference it and builds the merged armor-set
/// options shown by the UI. Names come from the online archive name table; unknown
/// archives fall back to a stable placeholder.
/// </summary>
public static class ModelPreviewArmorResolver
{
    public const string DefaultAllName = "All model parts";

    public static void Apply(
        ModelPreviewResult result,
        ArmorSetIndex index,
        IReadOnlyDictionary<ulong, string> archiveNames,
        string? allName = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(archiveNames);

        result.Armors.Clear();
        foreach (var mesh in result.Meshes)
        {
            mesh.ArmorIds = index.TryGetArchives(mesh.UnitId, out var archives)
                ? archives
                    .Select(static archive => archive.ToString("x16", CultureInfo.InvariantCulture))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(static id => id, StringComparer.OrdinalIgnoreCase)
                    .ToArray()
                : [];
        }

        result.Armors.Add(new ModelPreviewArmorOption
        {
            Id = ModelPreviewArmorSelection.AllId,
            Ids = [ModelPreviewArmorSelection.AllId],
            Name = allName ?? DefaultAllName,
            IsAll = true,
            MeshCount = result.Meshes.Count
        });

        var idGroups = result.Meshes
            .SelectMany(static mesh => mesh.ArmorIds)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(id => (Id: id, Name: ResolveName(id, archiveNames)))
            .GroupBy(static pair => pair.Name, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static group => group.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var idGroup in idGroups)
        {
            var ids = idGroup
                .Select(static pair => pair.Id)
                .OrderBy(static id => id, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var meshCount = result.Meshes.Count(mesh =>
                ids.Any(id => mesh.ArmorIds.Contains(id, StringComparer.OrdinalIgnoreCase)));
            result.Armors.Add(new ModelPreviewArmorOption
            {
                Id = ids[0],
                Ids = ids,
                Name = idGroup.Key,
                MeshCount = meshCount
            });
        }
    }

    private static string ResolveName(string archiveId, IReadOnlyDictionary<ulong, string> archiveNames)
    {
        if (ulong.TryParse(archiveId, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hash) &&
            archiveNames.TryGetValue(hash, out var name) && !string.IsNullOrWhiteSpace(name))
            return name.Trim();
        return $"Armor {archiveId}";
    }
}
