using System.Text;
using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.Core.ModelConversion;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>
/// IAS 2.0 转换入口：先判断输入属于哪条路线（普通替换 / 配对骨骼包 / 已是成品），
/// 再转给对应的转换器。识别需要读补丁目录，所以放在 Infrastructure。
/// </summary>
public sealed class Ias2Converter : IIas2Converter
{
    private static readonly string[] ReadyMarkers = ["mods/ias_port/", "ordinaryReplacement", "IAS_PATCH_MODEL"];

    public Ias2Inspection Inspect(string modPath, CancellationToken token = default)
    {
        var groups = 0;
        var ready = false;
        var hasUnit = false;
        var knownUnit = false;
        var rig = false;
        foreach (var file in Directory.EnumerateFiles(modPath, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            if (name.Equals("mod_group.json", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".rigbin", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".hd2phys", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".hd2pose", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".isolation.ini", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".hd2irpack.zip", StringComparison.OrdinalIgnoreCase))
                rig = true;
            if (!Ias2PatchName.IsMain(name)) continue;
            groups++;
            byte[] toc;
            try { toc = File.ReadAllBytes(file); }
            catch (IOException) { continue; }
            IReadOnlyDictionary<(ulong Type, ulong Id), IasArchiveRow> rows;
            try { rows = IasArchive.ReadRows(toc); }
            catch (InvalidDataException) { continue; }
            foreach (var (key, row) in rows)
            {
                if (key.Type == IasResourceTypes.Lua && row.TocSize > 0
                                                      && row.TocOffset + row.TocSize <= (ulong)toc.Length)
                {
                    var code = new ReadOnlySpan<byte>(toc, (int)row.TocOffset, (int)row.TocSize);
                    foreach (var marker in ReadyMarkers)
                    {
                        if (code.IndexOf(Encoding.ASCII.GetBytes(marker)) < 0) continue;
                        ready = true;
                        break;
                    }
                }
                else if (key.Type == IasResourceTypes.Unit)
                {
                    hasUnit = true;
                    if (Ias2Catalog.Owners.ContainsKey($"{key.Id:x16}")) knownUnit = true;
                }
            }
        }
        var pack = rig ? FindRigPack(modPath) : null;
        if (ready) return new Ias2Inspection(Ias2InputKind.Ready, "已经是 IAS 2.0 成品，无需重复转换。", groups);
        if (rig && pack is not null)
            return new Ias2Inspection(Ias2InputKind.RigPack, "含 IAS 成品骨骼包，走配对转换路线。", groups, pack);
        if (rig) return new Ias2Inspection(Ias2InputKind.Model, "含骨骼数据但缺少隔离路由（.isolation.ini），请选择完整成品骨骼包。", groups);
        if (!hasUnit) return new Ias2Inspection(Ias2InputKind.Unsupported, "包内没有护甲模型 Unit。", groups);
        return knownUnit
            ? new Ias2Inspection(Ias2InputKind.Ordinary, "普通护甲替换，可按原版装备目录生成 F4 外观。", groups)
            : new Ias2Inspection(Ias2InputKind.Model, "模型使用私有部件编号，需要配套骨骼包才能绑定。", groups);
    }

    public Task<Ias2ArtifactResult> BuildAsync(Ias2ConvertRequest request, IProgress<Ias2BuildProgress>? progress,
        CancellationToken token = default)
        => request.RigPackPath is null
            ? Ias2OrdinaryConverter.BuildAsync(request, progress, token)
            : Ias2PairedConverter.BuildAsync(request, progress, token);

    /// <summary>
    /// 配对路线需要骨骼数据：优先用模组自带的 .hd2irpack.zip，
    /// 其次用带 mod_group.json 的目录，最后退到直接带 .isolation.ini 的原生骨骼包目录。
    /// </summary>
    public static string? FindRigPack(string root)
    {
        var archives = Directory.EnumerateFiles(root, "*.hd2irpack.zip", SearchOption.AllDirectories)
            .OrderBy(path => path.Length).ThenBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
        if (archives.Count > 0) return archives[0];
        var manifests = Directory.EnumerateFiles(root, "mod_group.json", SearchOption.AllDirectories).ToList();
        if (manifests.Count == 1) return Path.GetDirectoryName(manifests[0]);
        var isolations = Directory.EnumerateFiles(root, "*.isolation.ini", SearchOption.AllDirectories)
            .OrderBy(path => path.Length).ThenBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
        return isolations.Count > 0 ? Path.GetDirectoryName(isolations[0]) : null;
    }
}

/// <summary>补丁主文件名判定，避免把 .stream/.gpu_resources 当成独立组。</summary>
internal static class Ias2PatchName
{
    private static readonly System.Text.RegularExpressions.Regex Pattern = new(
        "\\A[0-9a-f]{16}\\.patch_\\d+\\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.Compiled);

    public static bool IsMain(string name) => Pattern.IsMatch(name);
}
