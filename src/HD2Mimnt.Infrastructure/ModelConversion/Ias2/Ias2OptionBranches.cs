using System.Buffers.Binary;
using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.Core.ModelConversion;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>成品里的一个配色补丁：文件名沿用源归档与槽位，内容已按成品身份重写。</summary>
public sealed record Ias2BranchPatch(string Name, byte[] Toc, byte[] Gpu, byte[] Stream,
    bool GpuPresent, bool StreamPresent);

/// <summary>一个分支目录打包后的成品目录序号（<c>Material/1/{Index}</c>）与内容。</summary>
public sealed record Ias2BranchOutput(int Index, string Folder, IReadOnlyList<Ias2BranchPatch> Patches);

/// <summary>选项缩略图：源模组内的相对路径与成品内的相对路径。</summary>
public sealed record Ias2Image(int BranchIndex, string SourcePath, string Relative);

/// <summary>成品里的一套配色选项：规划、已打包的分支与清单要写的图片路径。</summary>
public sealed record Ias2OptionsArtifact(Ias2OptionPlan Plan, IReadOnlyList<Ias2BranchOutput> Branches,
    IReadOnlyList<Ias2Image?> Images)
{
    /// <summary>分支目录在成品里的编号（<c>Material/1/{Index}</c>）。</summary>
    public int Index(string folder)
        => Branches.First(branch => string.Equals(branch.Folder, folder, StringComparison.OrdinalIgnoreCase)).Index;
}

/// <summary>
/// 配色分支打包：把模组清单里互斥的每个差异目录单独打成成品 <c>Material/1/N</c>，
/// Unit 换成主模型同一份私有身份，材质/贴图/package 原样保留。
/// 部署时只展开选中的那一项，配色就在管理器里切换，不需要转换前先选颜色。
/// </summary>
public static class Ias2OptionBranches
{
    /// <summary>配色结构只在用户没有显式选择组件时启用；合集版本选择优先保留。</summary>
    public static Ias2OptionPlan? Resolve(Ias2ConvertRequest request, CancellationToken token)
        => request.Components is { Count: > 0 } ? null : Ias2OptionPlanner.Plan(request.ModPath, token);

    /// <summary>按已解析的规划打包全部分支与缩略图。</summary>
    public static Ias2OptionsArtifact Build(string modPath, Ias2OptionPlan plan,
        Func<string, byte[], (ulong Alias, ulong BonesId)?> identity, List<string> notes, CancellationToken token)
    {
        var branches = Collect(modPath, plan, identity, notes, token);
        return new Ias2OptionsArtifact(plan, branches, Images(modPath, plan, branches));
    }

    /// <param name="identity">
    /// 主模型的私有身份：Unit 键（16 位十六进制）与该部件的原始 TOC → (alias, bonesId)。
    /// 返回 null 表示主模型没有这个部件——那说明该分支是另一套模型，不能混进同一成品。
    /// </param>
    public static IReadOnlyList<Ias2BranchOutput> Collect(string modPath, Ias2OptionPlan options,
        Func<string, byte[], (ulong Alias, ulong BonesId)?> identity, List<string> notes, CancellationToken token)
    {
        var result = new List<Ias2BranchOutput>(options.BranchFolders.Count);
        for (var index = 0; index < options.BranchFolders.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var folder = options.BranchFolders[index];
            using var branch = Ias2Source.Open(modPath, [folder], token, allowDuplicateSlots: true);
            var patches = new List<Ias2BranchPatch>(branch.Groups.Count);
            foreach (var group in branch.Groups)
            {
                token.ThrowIfCancellationRequested();
                var records = new Dictionary<(ulong Type, ulong Id), IasResource>(group.Records);
                var rewritten = 0;
                foreach (var ((type, id), resource) in group.Records.ToList())
                {
                    if (type != IasResourceTypes.Unit) continue;
                    var key = $"{id:x16}";
                    if (identity(key, resource.Toc) is not { } target)
                        throw new InvalidDataException(
                            $"配色「{folder}」包含主模型没有的部件 {key}，请把这个配色单独作为模组转换。");
                    var local = (byte[])resource.Toc.Clone();
                    if (local.Length < 16) throw new InvalidDataException("配色分支的模型部件头部不完整：" + key);
                    BinaryPrimitives.WriteUInt64LittleEndian(local.AsSpan(8), target.BonesId);
                    records.Remove((IasResourceTypes.Unit, id));
                    records[(IasResourceTypes.Unit, target.Alias)] = resource with { Toc = local };
                    rewritten++;
                }
                if (rewritten > 0)
                    notes.Add($"配色「{folder}」替换了 {rewritten} 个部件的外观，已沿用主模型的私有身份。");
                using var toc = new MemoryStream();
                using var gpu = new MemoryStream();
                using var stream = new MemoryStream();
                IasArchive.WriteTo(records, toc, gpu, stream, token);
                patches.Add(new Ias2BranchPatch(Path.GetFileName(group.MainName), toc.ToArray(), gpu.ToArray(),
                    stream.ToArray(), group.GpuName is not null, group.StreamName is not null));
            }
            result.Add(new Ias2BranchOutput(index + 1, folder, patches));
        }
        return result;
    }

    /// <summary>选项缩略图：清单声明的图片优先，没有时退回分支目录里的 icon.*。</summary>
    public static IReadOnlyList<Ias2Image?> Images(string modPath, Ias2OptionPlan options,
        IReadOnlyList<Ias2BranchOutput> branches)
    {
        var result = new List<Ias2Image?>(options.Choices.Count);
        foreach (var choice in options.Choices)
        {
            var folder = choice.Folders[^1];
            var branch = branches.First(item => string.Equals(item.Folder, folder, StringComparison.OrdinalIgnoreCase));
            var source = Find(modPath, choice.Image, folder);
            result.Add(source is null
                ? null
                : new Ias2Image(branch.Index, source,
                    $"Material/1/{branch.Index}/icon{Path.GetExtension(source).ToLowerInvariant()}"));
        }
        return result;
    }

    private static string? Find(string modPath, string? declared, string folder)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(declared))
            candidates.Add(Path.Combine(modPath, declared.Replace('/', Path.DirectorySeparatorChar)));
        var directory = Path.Combine(modPath, folder.Replace('/', Path.DirectorySeparatorChar));
        if (Directory.Exists(directory))
            candidates.AddRange(new[] { "icon.png", "icon.jpg", "icon.jpeg", "icon.webp" }
                .Select(name => Path.Combine(directory, name)));
        foreach (var candidate in candidates)
        {
            if (!File.Exists(candidate)) continue;
            if (Path.GetExtension(candidate).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".webp")) continue;
            return Path.GetRelativePath(modPath, candidate).Replace('\\', '/');
        }
        return null;
    }

    /// <summary>成品清单的 <c>Options</c>：根目录开关在前，互斥配色组在后。</summary>
    public static IasValue ManifestOptions(Ias2OptionsArtifact? art)
    {
        var options = new List<IasValue>
        {
            IasValue.Obj(("Name", IasValue.Of("启用")),
                ("Include", IasValue.Of(new List<IasValue> { IasValue.Of("Addon") })))
        };
        if (art is null) return IasValue.Of(options);
        var choices = new List<IasValue>(art.Plan.Choices.Count);
        for (var index = 0; index < art.Plan.Choices.Count; index++)
        {
            var choice = art.Plan.Choices[index];
            var include = new List<IasValue>(choice.Folders.Count);
            foreach (var folder in choice.Folders)
                include.Add(IasValue.Of($"Material/1/{art.Index(folder)}"));
            var image = art.Images[index]?.Relative;
            choices.Add(IasValue.Obj(
                ("Name", IasValue.Of(choice.Name)),
                ("Description", IasValue.Of(string.Empty)),
                ("Image", image is null ? IasValue.Nil.Instance : IasValue.Of(image)),
                ("Include", IasValue.Of(include))));
        }
        // 父选项默认启用，默认子选项由部署器取索引 0——与源模组第一个配色的顺序一致。
        options.Add(IasValue.Obj(
            ("Name", IasValue.Of(art.Plan.GroupName)),
            ("Description", IasValue.Of(string.Empty)),
            ("Image", IasValue.Nil.Instance),
            ("DefaultEnabled", IasValue.Of(true)),
            ("SubOptions", IasValue.Of(choices))));
        return IasValue.Of(options);
    }

    /// <summary>把配色分支与选项缩略图写进成品。</summary>
    public static void Write(Ias2Output output, string modPath, Ias2OptionsArtifact? art, CancellationToken token)
    {
        if (art is null) return;
        foreach (var branch in art.Branches)
        {
            var prefix = "Material/1/" + branch.Index.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/";
            foreach (var patch in branch.Patches)
            {
                token.ThrowIfCancellationRequested();
                output.Write(prefix + patch.Name, patch.Toc, token);
                // 边车只在源模组带过的时候写：凭空补一份会让游戏读到不存在的资源。
                if (patch.GpuPresent) output.Write(prefix + patch.Name + ".gpu_resources", patch.Gpu, token);
                if (patch.StreamPresent) output.Write(prefix + patch.Name + ".stream", patch.Stream, token);
            }
        }
        foreach (var image in art.Images)
        {
            if (image is null) continue;
            var source = Path.Combine(modPath, image.SourcePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(source)) continue;
            output.Write(image.Relative, File.ReadAllBytes(source), token);
        }
    }

    /// <summary>回读成品：配色补丁与缩略图必须都在。</summary>
    public static void Verify(Ias2Output output, Ias2OptionsArtifact? art)
    {
        if (art is null) return;
        foreach (var branch in art.Branches)
        foreach (var patch in branch.Patches)
        {
            var name = $"Material/1/{branch.Index}/{patch.Name}";
            if (output.Read(name) is null) throw new InvalidDataException("成品缺少配色补丁：" + name);
        }
        foreach (var image in art.Images)
        {
            if (image is null) continue;
            if (output.Read(image.Relative) is null) throw new InvalidDataException("成品缺少选项缩略图：" + image.Relative);
        }
    }
}
