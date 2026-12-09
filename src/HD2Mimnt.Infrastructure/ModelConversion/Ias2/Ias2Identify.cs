using HD2Mimnt.Core.ModelConversion;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>一个可转换外观：同一套原版装备的身体/头盔部件与体型槽位。</summary>
public sealed class Ias2Outfit
{
    public required string Label { get; init; }
    public required string Family { get; init; }
    public Dictionary<string, List<string>> Shapes { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<int>> Slots { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<string>> Alternatives { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 普通护甲替换的槽位识别：按原版装备目录把作者 Unit 对应到身体/头盔槽，
/// 并区分“整套替换”和“只替换部分 Cell”。
/// </summary>
public static class Ias2Identify
{
    public const string MainArchive = "9ba626afa44a3aa3";

    public static IReadOnlyDictionary<(string Archive, string Equipment, string Domain), Ias2Outfit> Identify(
        IReadOnlyDictionary<string, IasResource> units,
        IReadOnlyDictionary<string, HashSet<string>> locations)
    {
        var outfits = new Dictionary<(string, string, string), Ias2Outfit>();
        var owners = Ias2Catalog.Owners;
        foreach (var contract in Ias2Catalog.PhysicalContracts)
        {
            var archive = contract.Archive;
            if (contract.SolverArchive is not null
                && !locations.Values.Any(group => group.Contains(archive))) continue;
            Dictionary<(string Key, string Domain, string Part), List<string>>? alternatives = null;
            foreach (var recipe in contract.Recipes)
            {
                var domain = recipe.Domain == "helmet" ? "head" : "body";
                var parts = new Dictionary<string, int>(StringComparer.Ordinal);
                var duplicate = false;
                foreach (var part in recipe.Parts)
                {
                    if (!parts.TryAdd(part.Resource, part.Cell)) duplicate = true;
                }
                if (duplicate || parts.Count == 0) continue;
                var hit = parts.Keys.Where(key => units.ContainsKey(key)
                    && (locations.TryGetValue(key, out var group)
                        && (group.Contains(archive) || group.Contains(MainArchive)))).ToList();
                if (hit.Count == 0) continue;
                var partial = hit.Count != parts.Count;
                if (partial && !hit.Any(key => locations.TryGetValue(key, out var group)
                        && (group.Contains(archive)
                            || (owners.TryGetValue(key, out var set) && set.SetEquals([archive])))))
                    continue;
                var missingCells = parts.Keys.Except(hit).Select(key => parts[key]).ToHashSet();
                var cells = hit.Select(key => parts[key]).Where(cell => !missingCells.Contains(cell)).ToHashSet();
                hit = hit.Where(key => cells.Contains(parts[key])).ToList();
                if (hit.Count == 0) continue;
                var key3 = (archive, recipe.Key, domain);
                alternatives ??= AlternateShapeUnits(contract.Recipes);
                if (!outfits.TryGetValue(key3, out var outfit))
                {
                    outfit = new Ias2Outfit { Label = contract.DisplayName, Family = Family(archive) };
                    outfits[key3] = outfit;
                }
                foreach (var part in hit)
                {
                    outfit.Alternatives[part] = alternatives.GetValueOrDefault(
                        (recipe.Key, recipe.Domain, part), []);
                }
                var shape = recipe.Shape.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (outfit.Shapes.TryGetValue(shape, out var existing) && !existing.SequenceEqual(hit))
                    throw new InvalidDataException("同一护甲体型有多套部件，请分开转换。");
                outfit.Shapes[shape] = hit;
                if (partial) outfit.Slots[shape] = cells.Order().ToList();
            }
        }
        return outfits;
    }

    /// <summary>同一槽位只有一种 Unit 时才视为可互相替代的体型；多件套装不猜替代关系。</summary>
    private static Dictionary<(string, string, string), List<string>> AlternateShapeUnits(
        IReadOnlyList<Ias2Recipe> recipes)
    {
        var slots = new Dictionary<(string Key, string Domain, int Cell),
            Dictionary<int, HashSet<string>>>();
        foreach (var recipe in recipes)
        foreach (var part in recipe.Parts)
        {
            var slot = (recipe.Key, recipe.Domain, part.Cell);
            if (!slots.TryGetValue(slot, out var shapes))
                slots[slot] = shapes = new Dictionary<int, HashSet<string>>();
            if (!shapes.TryGetValue(recipe.Shape, out var resources))
                shapes[recipe.Shape] = resources = new HashSet<string>(StringComparer.Ordinal);
            resources.Add(part.Resource);
        }
        var result = new Dictionary<(string, string, string), List<string>>();
        foreach (var ((equip, domain, _), shapes) in slots)
        {
            if (shapes.Count <= 1 || shapes.Values.Any(resources => resources.Count != 1)) continue;
            var keys = shapes.Values.SelectMany(resources => resources).ToHashSet(StringComparer.Ordinal);
            foreach (var key in keys)
                result[(equip, domain, key)] = keys.Where(other => other != key).Order().ToList();
        }
        return result;
    }

    private static string Family(string archive)
        => Ias2Catalog.Families.TryGetValue(archive, out var family) ? family : archive;

    /// <summary>
    /// 定位原版装备的 package 资源。新版游戏把全部装备 package 收进主归档
    /// （<c>9ba626afa44a3aa3</c>），资源 ID 就是装备归档名；旧版则留在装备归档自身。
    /// </summary>
    public static (string Owner, ulong Id) LocatePackage(IasGameData game, string archive)
    {
        var id = ulong.Parse(archive, System.Globalization.NumberStyles.HexNumber);
        if (game.Table(archive).ContainsKey((IasResourceTypes.Package, id))) return (archive, id);
        if (game.Table(MainArchive).ContainsKey((IasResourceTypes.Package, id))) return (MainArchive, id);
        var own = game.Table(archive).Keys.Where(key => key.Type == IasResourceTypes.Package).ToList();
        if (own.Count == 1) return (archive, own[0].Id);
        throw new InvalidDataException($"原版装备归档 {archive} 找不到对应的 package 资源。");
    }
}
