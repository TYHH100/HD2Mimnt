using System.Text.Json;
using System.Text.RegularExpressions;
using HD2Mimnt.Core.ModelConversion;

namespace HD2Mimnt.Infrastructure.ModelConversion;

/// <summary>
/// 按组件文件名里的 16 位资源编号把合集模组拆成多个版本：模型组件按补丁编号分组，
/// 配套组件按编号归入对应版本，纯材质组件随每个版本携带。
/// </summary>
public static class Hd2ClVariantPlanner
{
    private const string MaterialArchive = "9ba626afa44a3aa3";
    private static readonly Regex Token = new("[0-9a-fA-F]{16}", RegexOptions.Compiled);

    public static IReadOnlyList<Hd2ClVariantPlan> Plan(string modPath)
    {        var folders = Hd2ClArtifactBuilder.ComponentFolders(modPath)
            .Select(folder => Inspect(modPath, folder))
            .ToList();
        if (folders.Count <= 1) return [Single(folders)];

        var patchGroups = folders
            .Where(folder => folder.PatchTokens.Any(token => token != MaterialArchive))
            .ToList();
        if (patchGroups.Count == 0) return [Single(folders)];

        var groups = Group(patchGroups);
        if (groups.Count <= 1) return [Single(folders)];

        var shared = folders
            .Where(folder => folder is { PatchTokens.Count: > 0, CompanionCount: 0 } && folder.PatchTokens.All(token => token == MaterialArchive))
            .ToList();
        var companions = folders
            .Where(folder => !patchGroups.Contains(folder) && !shared.Contains(folder) && folder.CompanionCount > 0)
            .ToList();
        var assignments = companions.Select(folder =>
        {
            var best = groups.Max(group => Overlap(folder, group));
            var hits = best == 0
                ? new List<List<FolderInfo>>()
                : groups.Where(group => Overlap(folder, group) == best).ToList();
            return (Folder: folder, Groups: hits);
        }).ToList();
        // 同一份配套同时对应多个补丁组（头/躯干拆开导出）时，它们属于同一个模型，不能当成不同版本。
        if (assignments.Any(item => item.Groups.Count > 1))
            groups = MergeGroups(groups, assignments);
        var orphanCompanions = assignments.Where(item => item.Groups.Count == 0).Select(item => item.Folder).ToList();
        var extra = groups.ToDictionary(group => group, _ => new List<FolderInfo>());
        foreach (var folder in companions)
        {
            var best = groups.Max(group => Overlap(folder, group));
            if (best == 0)
            {
                if (!orphanCompanions.Contains(folder)) orphanCompanions.Add(folder);
                continue;
            }
            foreach (var group in groups.Where(group => Overlap(folder, group) == best))
                extra[group].Add(folder);
        }
        if (groups.Count <= 1) return [Single(folders)];

        return groups.Select(group =>
        {
            var anchor = group.OrderBy(folder => folder.Relative, StringComparer.OrdinalIgnoreCase).First();
            var members = extra[group].Concat(orphanCompanions).Concat(shared).Concat(group)
                .Select(folder => folder.Relative)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return new Hd2ClVariantPlan(anchor.Relative, ReadName(anchor), members);
        }).ToList();
    }

    /// <summary>
    /// 在合集分组之上再按互斥外观选项拆分。互斥只认清单结构：同一个父选项下的多个
    /// <c>SubOptions</c> 才是「二选一」（例如 4K/2K、穿鞋/不穿鞋、扣球/脖球），必须分别转换；
    /// 分属不同选项的目录是加载叠加（基础身体 + 换色 + 换袜子），每次都要一起带上。
    /// 清单没有声明互斥分支时保持原样，不按目录数量猜测。
    /// </summary>
    public static IReadOnlyList<Hd2ClVariantPlan> PlanExclusive(string modPath)
    {
        var subOptions = ReadSubOptions(modPath);
        var result = new List<Hd2ClVariantPlan>();
        foreach (var plan in Plan(modPath))
        {
            var splits = Split(modPath, plan, subOptions);
            for (var index = 0; index < splits.Count; index++)
            {
                var (folders, labels) = splits[index];
                if (labels.Count == 0)
                {
                    result.Add(plan);
                    continue;
                }
                result.Add(new Hd2ClVariantPlan($"{plan.Id}#{index}",
                    plan.Name + " · " + string.Join(" + ", labels), folders));
            }
        }
        return result;
    }

    private static List<(IReadOnlyList<string> Folders, IReadOnlyList<string> Labels)> Split(string root,
        Hd2ClVariantPlan plan, IReadOnlyDictionary<string, OptionName> subOptions)
    {
        var unchanged = new List<(IReadOnlyList<string>, IReadOnlyList<string>)> { (plan.Folders, []) };
        var patches = new List<(string Folder, string Directory)>();
        foreach (var folder in plan.Folders)
        {
            var full = Path.Combine(root, folder.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(full)) continue;
            foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(file);
                if (!Hd2ClArtifactBuilder.IsPatchFile(name)) continue;
                var directory = Path.GetRelativePath(root, Path.GetDirectoryName(file)!)
                    .Replace('\\', '/');
                patches.Add((folder, directory));
            }
        }
        if (patches.Count == 0) return unchanged;

        var branches = patches.Select(item => item.Directory)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(directory => subOptions.ContainsKey(directory))
            .GroupBy(directory => subOptions[directory].Parent, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.OrderBy(directory => directory, StringComparer.OrdinalIgnoreCase).ToList())
            .ToList();
        // 清单没有声明互斥分支时保持原样：分属不同选项的目录本来就是叠加层，
        // 拆成「每个目录一个版本」只会产出缺模型或只有贴图的残包。
        if (branches.Count == 0) return unchanged;

        // 分支组合过多时退回原样：让用户自己只勾一个外观目录，比生成十几个版本更清楚。
        var combinations = new List<List<string>> { new() };
        foreach (var options in branches)
        {
            if (combinations.Count * options.Count > 8) return unchanged;
            combinations = combinations
                .SelectMany(prefix => options.Select(option => prefix.Append(option).ToList()))
                .ToList();
        }

        var result = new List<(IReadOnlyList<string>, IReadOnlyList<string>)>();
        foreach (var combination in combinations)
        {
            var chosen = combination.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var folders = new List<string>();
            foreach (var folder in plan.Folders)
            {
                var owned = patches.Where(item => item.Folder == folder)
                    .Select(item => item.Directory).Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(item => item, StringComparer.OrdinalIgnoreCase).ToList();
                var involved = owned
                    .Where(directory => branches.Any(options => options.Contains(directory, StringComparer.OrdinalIgnoreCase)))
                    .ToList();
                if (involved.Count == 0)
                {
                    folders.Add(folder);
                    continue;
                }
                // 同一组件里与分支无关的目录（材质、基础身体）始终保留。
                folders.AddRange(owned.Where(directory => !involved.Contains(directory, StringComparer.OrdinalIgnoreCase)));
                folders.AddRange(involved.Where(chosen.Contains));
            }
            var labels = combination
                .Select(directory => subOptions.TryGetValue(directory, out var option)
                    ? option.Name
                    : Path.GetFileName(directory))
                .ToList();
            result.Add((folders.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), labels));
        }
        return result;
    }

    private sealed record OptionName(string Parent, string Name);

    /// <summary>
    /// 清单里 <c>Options[].SubOptions[].Include</c> 的目录到「父选项 + 显示名」的映射。
    /// 父选项用清单路径加序号标识，避免两个没有 Include 的父选项被当成同一条互斥分支。
    /// </summary>
    private static IReadOnlyDictionary<string, OptionName> ReadSubOptions(string root)
    {
        var result = new Dictionary<string, OptionName>(StringComparer.OrdinalIgnoreCase);
        foreach (var manifest in Directory.EnumerateFiles(root, "manifest.json", SearchOption.AllDirectories))
        {
            var parent = Path.GetRelativePath(root, Path.GetDirectoryName(manifest)!).Replace('\\', '/');
            var prefix = parent == "." ? string.Empty : parent + "/";
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                if (document.RootElement.ValueKind != JsonValueKind.Object) continue;
                if (!document.RootElement.TryGetProperty("Options", out var options)
                    || options.ValueKind != JsonValueKind.Array) continue;
                Walk(options, prefix, prefix + "|", result);
            }
            catch (JsonException)
            {
            }
            catch (IOException)
            {
            }
        }
        return result;

        static void Walk(JsonElement options, string prefix, string parent, Dictionary<string, OptionName> result)
        {
            var index = 0;
            foreach (var option in options.EnumerateArray())
            {
                var position = index++;
                if (option.ValueKind != JsonValueKind.Object) continue;
                var key = parent + position.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!option.TryGetProperty("SubOptions", out var sub) || sub.ValueKind != JsonValueKind.Array) continue;
                var inner = 0;
                foreach (var item in sub.EnumerateArray())
                {
                    var slot = inner++;
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var name = item.TryGetProperty("Name", out var label) ? label.GetString() : null;
                    if (item.TryGetProperty("Include", out var include) && include.ValueKind == JsonValueKind.Array
                        && name is { Length: > 0 })
                    {
                        foreach (var entry in include.EnumerateArray())
                        {
                            var value = entry.GetString()?.Replace('\\', '/').TrimEnd('/');
                            if (string.IsNullOrWhiteSpace(value) || value == ".") continue;
                            result[prefix + value] = new OptionName(key, name);
                        }
                    }
                    if (item.TryGetProperty("SubOptions", out var deeper) && deeper.ValueKind == JsonValueKind.Array)
                        Walk(deeper, prefix, key + "." + slot.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            result);
                }
            }
        }
    }

    private static int Overlap(FolderInfo folder, List<FolderInfo> group)
        => folder.Tokens.Intersect(group.SelectMany(item => item.Tokens), StringComparer.OrdinalIgnoreCase).Count();

    private static List<List<FolderInfo>> MergeGroups(List<List<FolderInfo>> groups,
        List<(FolderInfo Folder, List<List<FolderInfo>> Groups)> assignments)
    {
        var parent = Enumerable.Range(0, groups.Count).ToArray();
        int Find(int value)
        {
            while (parent[value] != value) value = parent[value] = parent[parent[value]];
            return value;
        }
        void Union(int left, int right)
        {
            left = Find(left);
            right = Find(right);
            if (left != right) parent[right] = left;
        }
        foreach (var (_, hits) in assignments)
        {
            var positions = hits.Select(group => groups.IndexOf(group)).Where(position => position >= 0).ToList();
            for (var position = 1; position < positions.Count; position++) Union(positions[0], positions[position]);
        }
        return groups
            .Select((group, position) => (group, root: Find(position)))
            .GroupBy(pair => pair.root)
            .OrderBy(group => group.Min(pair => pair.group.Min(item => item.Relative)), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.SelectMany(pair => pair.group).ToList())
            .ToList();
    }

    private static List<List<FolderInfo>> Group(List<FolderInfo> patchGroups)
    {
        var parent = Enumerable.Range(0, patchGroups.Count).ToArray();
        int Find(int index)
        {
            while (parent[index] != index) index = parent[index] = parent[parent[index]];
            return index;
        }
        void Union(int left, int right)
        {
            left = Find(left);
            right = Find(right);
            if (left != right) parent[right] = left;
        }
        var byToken = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < patchGroups.Count; index++)
        {
            foreach (var token in patchGroups[index].PatchTokens)
            {
                if (byToken.TryGetValue(token, out var first)) Union(first, index);
                else byToken[token] = index;
            }
        }
        return patchGroups
            .Select((folder, index) => (folder, root: Find(index)))
            .GroupBy(pair => pair.root)
            .OrderBy(group => group.Min(pair => pair.folder.Relative), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Select(pair => pair.folder).ToList())
            .ToList();
    }

    private static Hd2ClVariantPlan Single(List<FolderInfo> folders)
    {
        var first = folders.FirstOrDefault();
        return new Hd2ClVariantPlan("all", first is null ? "模型" : ReadName(first),
            folders.Select(folder => folder.Relative).ToList());
    }

    private static FolderInfo Inspect(string root, string folder)
    {
        var relative = Path.GetRelativePath(root, folder).Replace('\\', '/');
        var patchTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var companions = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(file);
            if (Hd2ClArtifactBuilder.IsPatchFile(name))
            {
                var token = name[..16].ToLowerInvariant();
                patchTokens.Add(token);
                tokens.Add(token);
                continue;
            }
            if (Hd2ClArtifactBuilder.IsCompanionFile(name)) companions++;
            // 头/躯干拆开导出时，某个部件的编号可能只出现在 hd2author/hd2preview 里，
            // 因此非补丁文件都要参与编号提取，不能只认 rigbin/hd2phys。
            foreach (Match match in Token.Matches(name)) tokens.Add(match.Value.ToLowerInvariant());
        }
        return new FolderInfo(relative, folder, patchTokens, tokens, companions);
    }

    /// <summary>组件名优先取组件清单，缺失时退回目录名；合集模组的一级选项名由调用方覆盖。</summary>
    private static string ReadName(FolderInfo folder)
    {
        var manifest = Path.Combine(folder.Full, "manifest.json");
        if (File.Exists(manifest))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("Name", out var name)
                    && name.GetString() is { Length: > 0 } value)
                    return value;
            }
            catch (JsonException)
            {
            }
            catch (IOException)
            {
            }
        }
        return Path.GetFileName(folder.Relative);
    }

    private sealed record FolderInfo(
        string Relative,
        string Full,
        HashSet<string> PatchTokens,
        HashSet<string> Tokens,
        int CompanionCount);
}
