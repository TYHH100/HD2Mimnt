using System.Text.Json;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>成品里的一个互斥外观选项：显示名、图片与它携带的分支目录（相对模组根）。</summary>
public sealed record Ias2OptionChoice(string Name, string? Image, IReadOnlyList<string> Folders);

/// <summary>
/// 配色模组的归一化结果。<see cref="SharedFolders"/> 是所有选项共有的模型目录（进主补丁），
/// <see cref="BranchFolders"/> 是把各选项差异目录按首次出现顺序去重后的清单——
/// 多个选项共用同一份差异（例如两套配色共用一套配套）时只复制一次。
/// </summary>
public sealed record Ias2OptionPlan(
    string GroupName,
    IReadOnlyList<string> SharedFolders,
    IReadOnlyList<Ias2OptionChoice> Choices,
    IReadOnlyList<string> BranchFolders);

/// <summary>
/// 把「同一个模型 + 多种配色」的清单选项归一化成成品内的互斥选项。
///
/// 源模组常见写法是几个平级 V1 选项，每项都带「本体 + 配套 + 一个配色目录」；
/// 直接全量扫描会撞上同槽位补丁与互斥目录的校验，只能要求用户先选一个颜色。
/// 这里把每项都包含的目录视为模型本体（共享），其余差异目录做成互斥分支，
/// 转换后由用户在管理器里切换配色，与 HD2CL 的「材质配色」组同一思路。
///
/// 判定刻意保守：清单没有声明这种结构、或任何一项没有差异目录、或所有项的差异完全相同时，
/// 都返回 null，退回原来的单分支行为，避免把「版本差异」误合并成配色。
/// </summary>
public static class Ias2OptionPlanner
{
    private const int MaximumChoices = 64;

    /// <summary>成品清单里配色组的固定名称；不取模组名，换语言后也不会失效。</summary>
    public const string DefaultGroupName = "外观配色";

    public static Ias2OptionPlan? Plan(string modPath, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(modPath) || !Directory.Exists(modPath)) return null;
        var root = Path.GetFullPath(modPath);
        // 清单可能位于组件子目录（components/1/manifest.json），Include 以清单所在目录为基准。
        // 优先按子目录清单规划；子目录不成立时再试根目录清单。
        foreach (var manifest in Manifests(root))
        {
            token.ThrowIfCancellationRequested();
            if (Read(manifest, root, token) is { } plan) return plan;
        }
        return null;
    }

    private static IEnumerable<string> Manifests(string root)
        => Directory.EnumerateFiles(root, "manifest.json", SearchOption.AllDirectories)
            .OrderBy(path => Path.GetRelativePath(root, path).Count(ch => ch is '/' or '\\'))
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase);

    private static Ias2OptionPlan? Read(string manifest, string root, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(manifest)!;
        var prefix = Path.GetRelativePath(root, directory).Replace('\\', '/');
        if (prefix == ".") prefix = string.Empty;
        List<(string Name, string? Image, List<string> Folders)> options;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifest));
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!document.RootElement.TryGetProperty("Options", out var items)
                || items.ValueKind != JsonValueKind.Array) return null;
            options = new List<(string, string?, List<string>)>();
            foreach (var item in items.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (item.ValueKind != JsonValueKind.Object) return null;
                // 互斥子选项是另一套结构，不在这里归一化。
                if (item.TryGetProperty("SubOptions", out var sub) && sub.ValueKind == JsonValueKind.Array
                    && sub.GetArrayLength() > 0) return null;
                if (!item.TryGetProperty("Include", out var include) || include.ValueKind != JsonValueKind.Array)
                    return null;
                var folders = new List<string>();
                foreach (var entry in include.EnumerateArray())
                {
                    var folder = Resolve(root, prefix, entry.GetString());
                    if (folder is null) return null;
                    if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) folders.Add(folder);
                }
                if (folders.Count == 0) return null;
                var name = item.TryGetProperty("Name", out var label) ? label.GetString() : null;
                var image = item.TryGetProperty("Image", out var picture) ? ResolveFile(root, prefix, picture.GetString()) : null;
                options.Add((string.IsNullOrWhiteSpace(name) ? string.Empty : name.Trim(), image, folders));
            }
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        if (options.Count is < 2 or > MaximumChoices) return null;
        var total = options.Count;
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var option in options)
        foreach (var folder in option.Folders)
            counts[folder] = counts.GetValueOrDefault(folder) + 1;

        var shared = counts.Where(pair => pair.Value == total).Select(pair => pair.Key).ToList();
        if (shared.Count == 0) return null;
        var sharedSet = shared.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var choices = new List<Ias2OptionChoice>();
        var branches = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var option in options)
        {
            var own = option.Folders.Where(folder => !sharedSet.Contains(folder)).ToList();
            // 没有差异的选项只是普通开关，不参与配色组。
            if (own.Count == 0) return null;
            foreach (var folder in own)
            {
                if (!seen.Add(folder)) continue;
                branches.Add(folder);
            }
            choices.Add(new Ias2OptionChoice(option.Name, option.Image, own));
        }
        if (branches.Count == 0) return null;
        // 所有选项的差异完全一致说明它们是同一组叠加层，不是互斥配色。
        var signatures = choices.Select(choice => string.Join('\u0001', choice.Folders
            .Select(folder => folder.ToLowerInvariant()).OrderBy(folder => folder, StringComparer.Ordinal)))
            .Distinct(StringComparer.Ordinal).Count();
        if (signatures < 2) return null;

        return new Ias2OptionPlan(DefaultGroupName, shared, choices, branches);
    }

    /// <summary>把清单里的相对目录解析成相对模组根、以 / 分隔的规范路径；越界或不存在时返回 null。</summary>
    private static string? Resolve(string root, string prefix, string? value)
    {
        var relative = Normalize(value);
        if (relative is null) return null;
        var candidates = new List<string>();
        if (prefix.Length > 0) candidates.Add(prefix + "/" + relative);
        candidates.Add(relative);
        foreach (var candidate in candidates)
        {
            if (!Inside(root, candidate)) continue;
            if (Directory.Exists(Path.Combine(root, candidate.Replace('/', Path.DirectorySeparatorChar))))
                return candidate;
        }
        return null;
    }

    private static string? ResolveFile(string root, string prefix, string? value)
    {
        var relative = Normalize(value);
        if (relative is null) return null;
        foreach (var candidate in prefix.Length > 0
                     ? new[] { prefix + "/" + relative, relative }
                     : new[] { relative })
        {
            if (!Inside(root, candidate)) continue;
            if (File.Exists(Path.Combine(root, candidate.Replace('/', Path.DirectorySeparatorChar))))
                return candidate;
        }
        return null;
    }

    private static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Replace('\\', '/').Trim();
        while (text.StartsWith("./", StringComparison.Ordinal)) text = text[2..];
        text = text.TrimEnd('/');
        if (text.Length == 0 || text == "." || Path.IsPathRooted(text)) return null;
        return text;
    }

    private static bool Inside(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
