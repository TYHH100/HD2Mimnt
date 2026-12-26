using HD2Mimnt.Core.IO;
using System.Globalization;
using System.Text.RegularExpressions;
using HD2Mimnt.Core.Entities;

namespace HD2Mimnt.Application.Services;

/// <summary>与旧管理器一致，只展开选中目录直属的补丁，按资源前缀累计部署编号。</summary>
internal static partial class PatchDeploymentPlanner
{
    [GeneratedRegex(@"^([a-z0-9]{16})\.patch_([0-9]+)(\.(?:stream|gpu_resources))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PatchNameRegex();

    internal sealed record FileEntry(string? SourcePath, string FileName, bool RelativeToGameRoot = false,
        string Prefix = "", string Suffix = "", int ResourceOrdinal = 0,
        string? SourceRelativePath = null, string? SourceKey = null);

    internal static string MakePatchSourceKey(string relativePath)
        => "patch:" + relativePath.Replace('\\', '/').ToLowerInvariant();

    internal static string MakeNativeSourceKey(string relativeTarget)
        => "native:" + relativeTarget.Replace('\\', '/').ToLowerInvariant();

    internal static bool TryParseTarget(string path, out string prefix, out int index, out string suffix)
    {
        var match = PatchNameRegex().Match(Path.GetFileName(path));
        prefix = match.Groups[1].Value;
        suffix = match.Groups[3].Value;
        index = 0;
        return match.Success && int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out index);
    }

    internal static List<string> CollectSelectedFiles(Mod mod, string? optionsJson, CancellationToken cancellationToken)
        => CollectSelectedFiles(mod, optionsJson, cancellationToken, null);

    internal static List<string> CollectSelectedFiles(Mod mod, string? optionsJson, CancellationToken cancellationToken,
        ModManifest? manifestOverride)
    {
        var manifest = manifestOverride ?? mod.Manifest;
        var state = ProfileModOptionResolver.ResolveEffective(manifest, optionsJson);
        var plan = ProfileModOptionResolver.ResolveDeployPlan(manifest, state);
        if (plan.Scope == OptionDeployScope.InvalidSelection)
            return new();

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mod.Path));
        var directories = plan.Scope == OptionDeployScope.DirectoryList
            ? plan.Directories
            : FullDirectoryRoots(root, manifest, state);
        var files = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = Path.GetFullPath(Path.Combine(root, relative));
            if ((!directory.Equals(root, StringComparison.OrdinalIgnoreCase) && !PathGuard.IsInsideRoot(root, directory))
                || !visited.Add(directory) || !Directory.Exists(directory))
                continue;

            // 递归会把未选中的嵌套变体一并部署。
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                         .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var match = PatchNameRegex().Match(Path.GetFileName(file));
                if (match.Success && int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    files.Add(file);
            }
        }
        return files;
    }

    // 清单没有 Include 映射时回退全量部署；只扫描根目录会漏掉新格式 data 包里 data/ 下的补丁。
    // 兜底：全部选项都缺映射且没有子选项（推断清单形态）时，按选项名进入各自子目录，
    // 即使将来某个清单写入端漏写 Include，也不会把整个模组的补丁静默跳过。
    private static IEnumerable<string> FullDirectoryRoots(string root, ModManifest? manifest,
        ProfileModOptionsState state)
    {
        yield return ".";
        if (Directory.Exists(Path.Combine(root, "data"))) yield return "data";
        if (manifest is not { ManifestVersion: ManifestVersion.V1, Options: { Count: > 0 } options }
            || options.Any(option => option.Include != null || option.SubOptions is { Count: > 0 }))
            yield break;

        var toggles = state.OptionToggles;
        for (var i = 0; i < options.Count; i++)
            if (toggles == null || i >= toggles.Count || toggles[i])
                yield return options[i].Name;
    }

    internal static List<FileEntry> BuildFiles(IReadOnlyList<string> selectedFiles, Dictionary<string, int> nextIndexes,
        CancellationToken cancellationToken = default, string? modRoot = null)
    {
        var result = new List<FileEntry>();
        var resourceOrdinal = 0;
        foreach (var directory in selectedFiles.GroupBy(Path.GetDirectoryName, StringComparer.OrdinalIgnoreCase))
        {
            var matches = directory.Select(file => (File: file, Match: PatchNameRegex().Match(Path.GetFileName(file)))).ToList();
            foreach (var resource in matches.GroupBy(item => item.Match.Groups[1].Value.ToLowerInvariant()))
            {
                // 原编号只属于当前资源前缀，不能为其它 bundle 的编号创建空主文件。
                var indexes = resource.Select(item => int.Parse(item.Match.Groups[2].Value, CultureInfo.InvariantCulture))
                    .Distinct().Order();
                var next = nextIndexes.GetValueOrDefault(resource.Key);
                foreach (var originalIndex in indexes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var triplet = resource.Where(item => int.Parse(item.Match.Groups[2].Value, CultureInfo.InvariantCulture) == originalIndex)
                        .ToDictionary(item => item.Match.Groups[3].Value, item => item.File, StringComparer.OrdinalIgnoreCase);
                    if (!triplet.ContainsKey(""))
                        throw new InvalidDataException($"补丁缺少主文件：{Path.Combine(directory.Key!, $"{resource.Key}.patch_{originalIndex}")}");
                    // 游戏不认 0 字节占位（加载即崩溃）：只部署实际存在的伴随文件，缺失项不生成占位。
                    var ordinal = resourceOrdinal++;
                    foreach (var suffix in new[] { "", ".gpu_resources", ".stream" })
                        if (triplet.TryGetValue(suffix, out var file))
                        {
                            var relative = SourceRelativePath(modRoot, file);
                            result.Add(new FileEntry(file, $"{resource.Key}.patch_{next}{suffix}", false,
                                resource.Key, suffix, ordinal, relative, MakePatchSourceKey(relative)));
                        }
                    next++;
                }
                nextIndexes[resource.Key] = next;
            }
        }
        return result;
    }

    private static string SourceRelativePath(string? modRoot, string file)
    {
        if (string.IsNullOrWhiteSpace(modRoot)) return Path.GetFileName(file);
        try
        {
            var relative = Path.GetRelativePath(modRoot, file);
            return relative.StartsWith("..", StringComparison.Ordinal) ? Path.GetFileName(file) : relative.Replace('\\', '/');
        }
        catch (ArgumentException)
        {
            return Path.GetFileName(file);
        }
    }
}
