using System.Text.Json;
using System.Text.RegularExpressions;
using HD2Mimnt.Core.Hd2IAS;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// 依据模组目录中的客观标识符识别其来源系统，返回应写入 Tags 的系统标签。
/// IAS 2.0 与角色库成品可以同时命中（双系统包）；HD2IAS 源模组仍由导入工作流单独标记。
/// 检测只读模组目录，不修改清单或补丁内容。
/// </summary>
public static partial class ModSystemTagDetector
{
    [GeneratedRegex(@"^[0-9a-fA-F]{16,32}\.patch_([1-3])$", RegexOptions.CultureInvariant)]
    private static partial Regex CharacterLibraryPatchPattern();

    /// <summary>检测模组系统标签；目录不存在或没有可识别标识符时返回空集合。</summary>
    public static IReadOnlyList<string> Detect(string? modRoot)
    {
        if (string.IsNullOrWhiteSpace(modRoot) || !Directory.Exists(modRoot)) return [];

        var tags = new List<string>(2);

        // 双系统包显式声明 role / ias2 两套清单与文件映射。
        var dualFormat = FindChildFile(modRoot, "hd2_dual_formats.json");
        if (dualFormat != null)
        {
            TryReadJson(dualFormat, root =>
            {
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("formats", out var formats)
                    || formats.ValueKind != JsonValueKind.Object) return;
                if (HasProperty(formats, "role")) Add(tags, Hd2ClProductTag.Value);
                if (HasProperty(formats, "ias2")) Add(tags, Ias2ProductTag.Value);
            });
        }

        // IAS 2.0 成品：IAS2 资源目录，或运行时生成的 ias_port Lua。
        if (FindChildDirectory(modRoot, "IAS2") != null) Add(tags, Ias2ProductTag.Value);
        var luaRoot = FindChildDirectory(modRoot, "LuaExtracted");
        var luaMods = luaRoot == null ? null : FindChildDirectory(luaRoot, "mods");
        var iasPort = luaMods == null ? null : FindChildDirectory(luaMods, "ias_port");
        if (iasPort != null && Directory.EnumerateFiles(iasPort).Any(path =>
                Path.GetFileName(path).StartsWith("ias_", StringComparison.OrdinalIgnoreCase)
                && path.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)))
        {
            Add(tags, Ias2ProductTag.Value);
        }

        // 角色库成品沿用角色库工具生成的清单：只有 Name/Guid/Description（可含 IconPath/Version），
        // 没有管理器写入的 Author/ModVersion/Tags；补丁是 32 位归档 ID 加低序号。
        if (tags.Contains(Hd2ClProductTag.Value, StringComparer.OrdinalIgnoreCase)) return tags;
        var manifest = FindChildFile(modRoot, "manifest.json");
        if (manifest != null)
        {
            TryReadJson(manifest, root =>
            {
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("Guid", out var guid)
                    || guid.ValueKind != JsonValueKind.String
                    || HasProperty(root, "Author")
                    || HasProperty(root, "ModVersion")
                    || HasProperty(root, "Tags")) return;
                if (Directory.EnumerateFiles(modRoot).Any(path =>
                        CharacterLibraryPatchPattern().IsMatch(Path.GetFileName(path))))
                {
                    Add(tags, Hd2ClProductTag.Value);
                }
            });
        }

        return tags;
    }

    private static void Add(List<string> tags, string tag)
    {
        if (!tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) tags.Add(tag);
    }

    private static string? FindChildFile(string directory, string fileName)
        => Directory.EnumerateFiles(directory)
            .FirstOrDefault(path => string.Equals(Path.GetFileName(path), fileName, StringComparison.OrdinalIgnoreCase));

    private static string? FindChildDirectory(string directory, string name)
        => Directory.EnumerateDirectories(directory)
            .FirstOrDefault(path => string.Equals(Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)),
                name, StringComparison.OrdinalIgnoreCase));

    private static bool HasProperty(JsonElement element, string name)
        => element.EnumerateObject().Any(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase));

    private static void TryReadJson(string path, Action<JsonElement> read)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            read(document.RootElement);
        }
        catch (JsonException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
