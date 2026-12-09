using System.Text.Json;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>原版装备配方里的单个部件。Cell 是游戏装备槽，用于判断“整套替换”还是“只换一部分”。</summary>
public sealed record Ias2Part(string Resource, int Cell, string? Tint, string? Pattern);

/// <summary>原版装备的一种体型/外观组合。</summary>
public sealed record Ias2Recipe(string Key, string Domain, int Shape, IReadOnlyList<Ias2Part> Parts);

/// <summary>一套原版装备归档及其身体/头盔配方。</summary>
public sealed record Ias2Contract(
    string Id,
    string Archive,
    string Domain,
    IReadOnlyList<string> Appearances,
    string? SolverArchive,
    string? MinimumRuntime,
    IReadOnlyList<Ias2Recipe> Recipes,
    string DisplayName);

/// <summary>原版 Unit 的来源信息，用于体型识别与替代部件。</summary>
public sealed record Ias2StockUnit(string Source, int Nodes, string Sha256, string? BodyType, string? PieceType);

/// <summary>
/// IAS 2.0 转换使用的只读数据表：原版装备目录与骨名表。
/// 数据来自上游 Worker 的 stock_catalog.json / bones.json，随游戏版本更新。
/// </summary>
public static class Ias2Catalog
{
    public static readonly IReadOnlyList<Ias2Contract> Contracts = LoadContracts();
    public static readonly IReadOnlyList<Ias2Contract> PhysicalContracts = FilterAliases(Contracts);
    public static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> Owners = BuildOwners(Contracts);
    public static readonly IReadOnlyDictionary<string, string> Families = BuildFamilies(Contracts);
    public static readonly IReadOnlyDictionary<string, Ias2StockUnit> Units = BuildUnits(Contracts);
    public static readonly IReadOnlyDictionary<uint, string> Bones = LoadBones();

    private static IReadOnlyList<Ias2Contract> LoadContracts()
    {
        using var document = JsonDocument.Parse(Read("ias2_stock_catalog.json"));
        var descriptions = new Dictionary<string, string>(StringComparer.Ordinal);
        if (document.RootElement.TryGetProperty("stock_descriptions", out var rows))
        {
            foreach (var row in rows.EnumerateArray())
            {
                var id = row.GetProperty("id").GetString()!;
                descriptions[id] = row.TryGetProperty("display_name", out var name)
                    ? name.GetString() ?? id
                    : id;
            }
        }

        var result = new List<Ias2Contract>();
        foreach (var item in document.RootElement.GetProperty("stock_contracts").EnumerateArray())
        {
            var id = item.GetProperty("id").GetString()!;
            var archive = item.GetProperty("archive").GetString()!.ToLowerInvariant();
            var domain = item.GetProperty("domain").GetString()!;
            var appearances = item.TryGetProperty("appearances", out var appearanceRows)
                ? appearanceRows.EnumerateArray().Select(value => value.GetString()!).ToList()
                : [];
            var solver = item.TryGetProperty("solverArchive", out var solverValue)
                ? solverValue.GetString()?.ToLowerInvariant()
                : null;
            var minimum = item.TryGetProperty("minimumRuntime", out var minimumValue)
                ? minimumValue.GetString()
                : null;
            var recipes = new List<Ias2Recipe>();
            foreach (var recipe in item.GetProperty("recipes").EnumerateArray())
            {
                var parts = new List<Ias2Part>();
                foreach (var part in recipe.GetProperty("parts").EnumerateArray())
                {
                    parts.Add(new Ias2Part(
                        part.GetProperty("resource").GetString()!.ToLowerInvariant(),
                        part.TryGetProperty("cell", out var cell) ? cell.GetInt32() : 0,
                        part.TryGetProperty("tint", out var tint) ? tint.GetString() : null,
                        part.TryGetProperty("pattern", out var pattern) ? pattern.GetString() : null));
                }
                recipes.Add(new Ias2Recipe(
                    recipe.GetProperty("key").GetString()!,
                    recipe.GetProperty("domain").GetString()!,
                    recipe.GetProperty("shape").GetInt32(),
                    parts));
            }
            result.Add(new Ias2Contract(id, archive, domain, appearances, solver, minimum, recipes,
                descriptions.GetValueOrDefault(id, id)));
        }
        return result;
    }

    /// <summary>上游 physical_contracts：solverArchive 的旧别名不再算物理归属。</summary>
    private static IReadOnlyList<Ias2Contract> FilterAliases(IReadOnlyList<Ias2Contract> contracts)
    {
        var aliases = new HashSet<(string Archive, string Key)>();
        foreach (var contract in contracts.Where(item => item.SolverArchive is not null))
        foreach (var appearance in contract.Appearances)
            aliases.Add((contract.SolverArchive!, appearance));
        return contracts
            .Select(contract => contract with
            {
                Recipes = contract.Recipes
                    .Where(recipe => !aliases.Contains((contract.Archive, recipe.Key)))
                    .ToList()
            })
            .ToList();
    }

    private static IReadOnlyDictionary<string, IReadOnlySet<string>> BuildOwners(IReadOnlyList<Ias2Contract> contracts)
    {
        var owners = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var contract in contracts)
        foreach (var recipe in contract.Recipes)
        foreach (var part in recipe.Parts)
        {
            if (!owners.TryGetValue(part.Resource, out var set))
                owners[part.Resource] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(contract.Archive);
        }
        return owners.ToDictionary(pair => pair.Key,
            pair => (IReadOnlySet<string>)pair.Value, StringComparer.Ordinal);
    }

    private static IReadOnlyDictionary<string, string> BuildFamilies(IReadOnlyList<Ias2Contract> contracts)
    {
        var families = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var contract in contracts)
            families[contract.Archive] = contract.SolverArchive ?? contract.Archive;
        return families;
    }

    private static IReadOnlyDictionary<string, Ias2StockUnit> BuildUnits(IReadOnlyList<Ias2Contract> contracts)
    {
        var units = new Dictionary<string, Ias2StockUnit>(StringComparer.Ordinal);
        using var document = JsonDocument.Parse(Read("ias2_stock_catalog.json"));
        foreach (var item in document.RootElement.GetProperty("stock_contracts").EnumerateArray())
        {
            if (!item.TryGetProperty("units", out var rows)) continue;
            foreach (var row in rows.EnumerateArray())
            {
                var source = row.GetProperty("source").GetString()!.ToLowerInvariant();
                var value = new Ias2StockUnit(
                    source,
                    row.TryGetProperty("source_nodes", out var nodes) ? nodes.GetInt32() : 0,
                    row.TryGetProperty("source_sha256", out var sha) ? sha.GetString() ?? string.Empty : string.Empty,
                    row.TryGetProperty("source_body_type", out var body) ? body.GetString() : null,
                    row.TryGetProperty("source_piece_type", out var piece) ? piece.GetString() : null);
                if (units.TryGetValue(source, out var existing) && existing != value)
                    throw new InvalidDataException("IAS 装备目录里同一原版 Unit 出现了不一致的来源信息：" + source);
                units[source] = value;
            }
        }
        return units;
    }

    private static IReadOnlyDictionary<uint, string> LoadBones()
    {
        using var document = JsonDocument.Parse(Read("ias2_bones.json"));
        var result = new Dictionary<uint, string>(capacity: 8192);
        foreach (var item in document.RootElement.EnumerateObject())
        {
            var hash = uint.Parse(item.Name, System.Globalization.CultureInfo.InvariantCulture);
            var name = item.Value.GetString();
            if (!string.IsNullOrEmpty(name)) result[hash] = name;
        }
        return result;
    }

    private static byte[] Read(string file)
    {
        using var stream = typeof(Ias2Catalog).Assembly.GetManifestResourceStream(
            "HD2Mimnt.Infrastructure.ModelConversion.Data." + file)
            ?? throw new InvalidOperationException("缺少内置数据：" + file);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
