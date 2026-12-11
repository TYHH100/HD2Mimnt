using System.Text.RegularExpressions;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>F4 外观里一个可切换部件的一个选项：选中后把若干原版部件指到指定私有部件。</summary>
public sealed record Ias2DomainOption(string Id, string Label, IReadOnlyDictionary<string, string> Routes);

/// <summary>F4 外观里的一个可切换部件。</summary>
public sealed record Ias2DomainPart(string Id, string Label, string Default, IReadOnlyList<Ias2DomainOption> Options);

/// <summary>隔离路由的解析结果：原版部件 → 私有部件，以及 F4 外观树。</summary>
public sealed record Ias2AppearanceResult(
    IReadOnlyDictionary<string, (string Private, string Domain)> Routes,
    IReadOnlyDictionary<string, IReadOnlyList<Ias2DomainPart>> Domains,
    IReadOnlySet<string> References);

/// <summary>
/// 上游 converter/ias_appearance.py 的移植：从 .isolation.ini / .difference.ini 还原
/// 原版部件到作者私有部件的路由，并生成 F4 自由部件树。
/// </summary>
public static class Ias2Appearance
{
    private static readonly Regex Stable = new("\\A[A-Za-z0-9_.-]+\\z", RegexOptions.Compiled);
    private static readonly Regex Identity = new("\\A[0-9a-f]{16}\\z", RegexOptions.Compiled);

    public static string Domain(string? value) => value switch
    {
        "body" or "armor" or "armour" => "body",
        "helmet" or "head" => "head",
        _ => throw new InvalidDataException("未知的 IAS 装备域：" + (value ?? "<空>"))
    };

    /// <summary>0x + 16 位十六进制；其它写法一律视为坏数据。</summary>
    public static string UnitId(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length != 18 || !text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            || !ulong.TryParse(text[2..], System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var id))
            throw new InvalidDataException("无效的 IAS Unit/归档编号：" + (value ?? "<空>"));
        return $"{id:x16}";
    }

    /// <summary>装备键：8 位十六进制（隔离文件里带 0x 前缀）。</summary>
    public static string EquipmentKey(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        var digits = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;
        if (!uint.TryParse(digits, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var key))
            throw new InvalidDataException("无效的 IAS 装备键：" + (value ?? "<空>"));
        return $"{key:x08}";
    }

    public static Ias2AppearanceResult Read(Ias2RigPack pack,
        IReadOnlyDictionary<string, string> privateIds,
        IReadOnlyDictionary<string, (string Archive, string Equipment)> selections,
        CancellationToken token = default)
    {
        var routes = new Dictionary<string, (string Private, string Domain)>(StringComparer.Ordinal);
        var baseline = new Dictionary<string, string>(StringComparer.Ordinal);
        var domains = selections.Keys.ToDictionary(key => key, _ => new List<MutablePart>(), StringComparer.Ordinal);
        var grouped = new List<(IReadOnlyList<(string Key, string Value)> Rows, Dictionary<string, string> Fields)>();
        var differences = new List<(string Domain, string Path, IReadOnlyList<(string Key, string Value)> Rows,
            Dictionary<string, string> Fields)>();

        foreach (var path in pack.Names)
        {
            token.ThrowIfCancellationRequested();
            var difference = path.EndsWith(".difference.ini", StringComparison.OrdinalIgnoreCase);
            if (!difference && !path.EndsWith(".isolation.ini", StringComparison.OrdinalIgnoreCase)) continue;
            var rows = pack.Rows(path);
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in rows) fields[key] = value;
            if (difference && fields.GetValueOrDefault("manifest_version") == "4"
                            && fields.ContainsKey("body_base_group"))
            {
                if (selections.TryGetValue("body", out var selected)
                    && fields.TryGetValue("body_appearance_key", out var appearanceKey)
                    && SameKey(appearanceKey, selected.Equipment)
                    && (!fields.TryGetValue("body_archive", out var bodyArchive)
                        || UnitId(bodyArchive) == selected.Archive))
                    grouped.Add((rows, fields));
                continue;
            }
            if (!fields.TryGetValue("domain", out var domainValue)) continue;
            var domain = Domain(domainValue);
            if (!selections.TryGetValue(domain, out var selection)) continue;
            if (!fields.TryGetValue("archive", out var archiveValue)
                || UnitId(archiveValue) != selection.Archive
                || !fields.TryGetValue("equipment", out var equipmentValue)
                || EquipmentKey(equipmentValue) != selection.Equipment) continue;
            if (difference)
            {
                differences.Add((domain, path, rows, fields));
                continue;
            }
            foreach (var (key, value) in rows)
            {
                if (key != "unit") continue;
                var parts = value.Split(',');
                if (parts.Length != 2) throw new InvalidDataException("隔离行格式错误：" + path + " / " + value);
                var stock = UnitId(parts[0]);
                var author = UnitId(parts[1]);
                var route = (Private( privateIds, author), domain);
                if (routes.TryGetValue(stock, out var existing) && existing != route)
                    throw new InvalidDataException("同一原版部件的隔离路由冲突：" + stock);
                routes[stock] = route;
                baseline[stock] = author;
            }
        }

        var references = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (rows, fields) in grouped)
        {
            var (part, refs) = BodyGroups(rows, fields, baseline, routes, privateIds);
            if (!domains.TryGetValue("body", out var list))
                throw new InvalidDataException("骨骼包带身体配色组，但本次没有选择身体装备。");
            list.Add(part);
            references.UnionWith(refs);
        }
        foreach (var (domain, path, rows, fields) in differences)
        {
            if (fields.GetValueOrDefault("difference_logic") != "free_parts")
                throw new InvalidDataException($"暂不支持该差分配置的判定方式：{path} / {fields.GetValueOrDefault("difference_logic")}");
            domains[domain].AddRange(FreeParts(rows, path, baseline, routes, privateIds, references));
        }
        var routed = routes.Values.Select(route => route.Domain).ToHashSet(StringComparer.Ordinal);
        if (!routed.SetEquals(selections.Keys))
            throw new InvalidDataException("所选装备缺少隔离路由，请确认骨骼包与装备一致。");

        var result = domains.ToDictionary(pair => pair.Key,
            pair => (IReadOnlyList<Ias2DomainPart>)pair.Value.Select(item => item.Build()).ToList(),
            StringComparer.Ordinal);
        Validate(result, routes);
        return new Ias2AppearanceResult(routes, result, references);
    }

    /// <summary>上游 target_sets：外观选项只能引用同一域的路由，且同一原版部件不能被两个部件同时驱动。</summary>
    private static void Validate(IReadOnlyDictionary<string, IReadOnlyList<Ias2DomainPart>> domains,
        IReadOnlyDictionary<string, (string Private, string Domain)> routes)
    {
        var variants = routes.Keys.ToDictionary(key => key, key => new HashSet<string>(StringComparer.Ordinal) { routes[key].Private },
            StringComparer.Ordinal);
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        var partIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (domain, parts) in domains)
        foreach (var part in parts)
        {
            if (!Stable.IsMatch(part.Id) || !partIds.Add(part.Id))
                throw new InvalidDataException("外观部件编号重复或含非法字符：" + part.Id);
            var options = part.Options.Select(option => option.Id).ToList();
            if (!options.Contains(part.Default, StringComparer.Ordinal) || options.Distinct(StringComparer.Ordinal).Count() != options.Count
                || !options.All(Stable.IsMatch))
                throw new InvalidDataException("外观部件的选项或默认值不合法：" + part.Id);
            foreach (var option in part.Options)
            foreach (var (key, target) in option.Routes)
            {
                if (!routes.TryGetValue(key, out var route) || route.Domain != domain || !Identity.IsMatch(target))
                    throw new InvalidDataException($"外观选项路由不合法：{key} → {target}");
                if (owners.TryGetValue(key, out var owner) && owner != part.Id)
                    throw new InvalidDataException("同一原版部件被多个外观部件引用，请合并：" + key);
                owners[key] = part.Id;
                variants[key].Add(target);
            }
        }
    }

    private static (MutablePart Part, List<string> References) BodyGroups(
        IReadOnlyList<(string Key, string Value)> rows, Dictionary<string, string> fields,
        IReadOnlyDictionary<string, string> baseline,
        IReadOnlyDictionary<string, (string Private, string Domain)> routes,
        IReadOnlyDictionary<string, string> privateIds)
    {
        if (!fields.TryGetValue("body_base_group", out var baseGroup))
            throw new InvalidDataException("身体配色组缺少 body_base_group。");
        var groupIds = new List<string> { baseGroup };
        groupIds.AddRange(rows.Where(row => row.Key == "body_group").Select(row => row.Value));
        var choices = new Dictionary<string, MutableOption>(StringComparer.Ordinal);
        foreach (var id in groupIds)
        {
            if (choices.ContainsKey(id)) throw new InvalidDataException("身体配色组 ID 重复：" + id);
            choices[id] = new MutableOption(id, id);
        }
        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        var variants = new Dictionary<(string Part, string Option), (string Source, string Target)>();
        foreach (var (key, value) in rows)
        {
            switch (key)
            {
                case "body_part":
                {
                    var items = value.Split(',');
                    if (items.Length < 4) throw new InvalidDataException("body_part 行格式错误：" + value);
                    parts[items[0]] = UnitId(items[1]);
                    break;
                }
                case "body_option":
                {
                    var items = value.Split(',');
                    if (items.Length < 4) throw new InvalidDataException("body_option 行格式错误：" + value);
                    variants[(items[0], items[1])] = (UnitId(items[2]), UnitId(items[3]));
                    break;
                }
                case "body_base_group_display_name":
                case "body_group_display_name":
                {
                    var split = value.IndexOf(',');
                    if (split < 0) throw new InvalidDataException("配色组显示名格式错误：" + value);
                    if (choices.TryGetValue(value[..split], out var choice))
                        choice.Label = value[(split + 1)..];
                    break;
                }
            }
        }
        // 旧清单可能写原版 Unit，也可能写作者隔离出来的默认部件。
        var sources = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (stock, route) in routes)
        {
            if (route.Domain != "body") continue;
            AddSource(stock, stock);
            if (baseline.TryGetValue(stock, out var author)) AddSource(author, stock);
        }
        var defaults = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var source in parts.Values)
        foreach (var stock in sources.GetValueOrDefault(source) ?? [])
            defaults[stock] = routes[stock].Private;
        foreach (var choice in choices.Values) choice.Routes = new Dictionary<string, string>(defaults, StringComparer.Ordinal);

        var references = new List<string>();
        foreach (var (key, value) in rows)
        {
            if (key == "body_group_member")
            {
                var items = value.Split(',');
                if (items.Length < 3) throw new InvalidDataException("body_group_member 行格式错误：" + value);
                if (!variants.TryGetValue((items[1], items[2]), out var variant))
                    throw new InvalidDataException("配色组引用了未定义的选项：" + value);
                if (!parts.TryGetValue(items[1], out var source) || source != variant.Source)
                    throw new InvalidDataException($"身体配色 {items[0]} 的部件与选项来源不一致：{items[1]}");
                if (!choices.TryGetValue(items[0], out var choice))
                    throw new InvalidDataException("配色组引用了未定义的组：" + items[0]);
                foreach (var stock in sources.GetValueOrDefault(variant.Source) ?? [])
                    choice.Routes[stock] = variant.Target == variant.Source
                        ? routes[stock].Private
                        : Private(privateIds, variant.Target);
            }
            else if (key == "rig_profile")
            {
                var items = value.Split(',');
                if (items.Length < 3 || items[0] != "body") continue;
                if (!variants.TryGetValue((items[1], items[2]), out var variant))
                    throw new InvalidDataException("rig_profile 引用了未定义的选项：" + value);
                if (variant.Target == variant.Source)
                    references.AddRange((sources.GetValueOrDefault(variant.Source) ?? [])
                        .Select(stock => baseline.GetValueOrDefault(stock, stock)));
                else
                    references.Add(variant.Target);
            }
        }
        return (new MutablePart(fields.GetValueOrDefault("manifest_id") ?? baseGroup, "身体外观", baseGroup,
            choices.Values.ToList()), references);

        void AddSource(string key, string stock)
        {
            if (!sources.TryGetValue(key, out var list)) sources[key] = list = [];
            list.Add(stock);
        }
    }

    private static List<MutablePart> FreeParts(IReadOnlyList<(string Key, string Value)> rows, string path,
        IReadOnlyDictionary<string, string> baseline,
        IReadOnlyDictionary<string, (string Private, string Domain)> routes,
        IReadOnlyDictionary<string, string> privateIds, HashSet<string> references)
    {
        var parts = new Dictionary<string, MutablePart>(StringComparer.Ordinal);
        var options = new Dictionary<(string Part, string Option), MutableOption>();
        foreach (var (key, value) in rows)
        {
            if (key == "free_part")
            {
                var items = value.Split(',');
                if (items.Length < 3) throw new InvalidDataException("free_part 行格式错误：" + value);
                if (parts.ContainsKey(items[0])) throw new InvalidDataException("重复的部件：" + items[0]);
                parts[items[0]] = new MutablePart(items[0], items[0], items[2], []);
            }
            else if (key == "free_option")
            {
                var items = value.Split(',');
                if (items.Length < 3) throw new InvalidDataException("free_option 行格式错误：" + value);
                if (options.ContainsKey((items[0], items[1]))) throw new InvalidDataException("重复的选项：" + value);
                var option = new MutableOption(items[1], items[1]);
                options[(items[0], items[1])] = option;
                if (!parts.TryGetValue(items[0], out var part))
                    throw new InvalidDataException("选项引用了未定义的部件：" + items[0]);
                part.Options.Add(option);
            }
        }
        foreach (var (key, value) in rows)
        {
            switch (key)
            {
                case "free_part_display_name":
                {
                    var split = value.IndexOf(',');
                    if (split > 0 && parts.TryGetValue(value[..split], out var part)) part.Label = value[(split + 1)..];
                    break;
                }
                case "free_option_display_name":
                {
                    var items = value.Split(',', 3);
                    if (items.Length == 3 && options.TryGetValue((items[0], items[1]), out var option))
                        option.Label = items[2];
                    break;
                }
                case "free_route":
                {
                    var items = value.Split(',');
                    if (items.Length < 5) throw new InvalidDataException("free_route 行格式错误：" + value);
                    if (!options.TryGetValue((items[0], items[1]), out var option))
                        throw new InvalidDataException("路由引用了未定义的选项：" + value);
                    var stock = UnitId(items[2]);
                    var fallback = UnitId(items[3]);
                    var target = UnitId(items[4]);
                    if (baseline.GetValueOrDefault(stock) != fallback)
                        throw new InvalidDataException($"隔离路由与差分配置不一致：{path} / {stock}");
                    var selected = Private(privateIds, target);
                    if (option.Routes.TryGetValue(stock, out var existing) && existing != selected)
                        throw new InvalidDataException($"同一选项出现冲突路由：{value}");
                    option.Routes[stock] = selected;
                    break;
                }
                case "free_rig_profile":
                {
                    var items = value.Split(',');
                    if (items.Length < 3) throw new InvalidDataException("free_rig_profile 行格式错误：" + value);
                    if (!options.ContainsKey((items[0], items[1])))
                        throw new InvalidDataException("rig_profile 引用了未定义的选项：" + value);
                    references.Add(UnitId(items[2]));
                    break;
                }
                case "free_part":
                case "free_option":
                    break;
                default:
                    if (key.StartsWith("free_", StringComparison.Ordinal))
                        throw new InvalidDataException($"暂不支持该差分配置字段：{path} / {key}");
                    break;
            }
        }
        return parts.Values.ToList();
    }

    private static bool SameKey(string left, string right)
    {
        var a = left.Trim();
        var b = right.Trim();
        var digitsA = a.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? a[2..] : a;
        var digitsB = b.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? b[2..] : b;
        return ulong.TryParse(digitsA, System.Globalization.NumberStyles.HexNumber,
                   System.Globalization.CultureInfo.InvariantCulture, out var valueA)
               && ulong.TryParse(digitsB, System.Globalization.NumberStyles.HexNumber,
                   System.Globalization.CultureInfo.InvariantCulture, out var valueB)
               && valueA == valueB;
    }

    private static string Private(IReadOnlyDictionary<string, string> privateIds, string author)
        => privateIds.TryGetValue(author, out var value)
            ? value
            : throw new InvalidDataException("IAS 路由在模型中找不到对应部件：" + author);

    private sealed class MutableOption(string id, string label)
    {
        public string Id { get; } = id;

        public string Label { get; set; } = label;

        public Dictionary<string, string> Routes { get; set; } = new(StringComparer.Ordinal);

        public Ias2DomainOption Build()
            => new(Id, Label, new Dictionary<string, string>(Routes, StringComparer.Ordinal));
    }

    private sealed class MutablePart(string id, string label, string @default, List<MutableOption> options)
    {
        public string Id { get; } = id;

        public string Label { get; set; } = label;

        public string Default { get; } = @default;

        public List<MutableOption> Options { get; } = options;

        public Ias2DomainPart Build() => new(Id, Label, Default, Options.Select(option => option.Build()).ToList());
    }
}
