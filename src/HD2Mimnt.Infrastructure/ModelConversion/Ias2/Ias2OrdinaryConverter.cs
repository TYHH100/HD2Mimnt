using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.Core.ModelConversion;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>
/// 普通护甲替换 → IAS 2.0 模型模组。对应上游 ordinary.py：
/// 用原版装备骨架做绑定基准，生成私有 Unit/Bones、入口 Lua 和装备 package 依赖，
/// 最终写出标准 HD2MM 模型 ZIP（manifest + Addon/*.patch_N 三件套）。
/// </summary>
public static class Ias2OrdinaryConverter
{
    private const ulong PackageType = IasResourceTypes.Package;
    private const ulong UnitType = IasResourceTypes.Unit;
    private const ulong BonesType = IasResourceTypes.Bones;
    private const ulong MaterialType = IasResourceTypes.Material;
    private const ulong TextureType = IasResourceTypes.Texture;

    public static Task<Ias2ArtifactResult> BuildAsync(Ias2ConvertRequest request,
        IProgress<Ias2BuildProgress>? progress, CancellationToken token)
        => Task.Run(() => Build(request, progress, token), token);

    private static Ias2ArtifactResult Build(Ias2ConvertRequest request,
        IProgress<Ias2BuildProgress>? progress, CancellationToken token)
    {
        var notes = new List<string>();
        progress?.Report(new(5, "扫描模型补丁"));
        // 配色模组的差异目录不能一起扫：管理器部署时会把它们叠在一起，最后只剩一种颜色。
        // 先按清单切出共享模型目录，差异目录留到后面打成成品内的互斥选项。
        var options = Ias2OptionBranches.Resolve(request, token);
        using var source = Ias2Source.Open(request.ModPath, options?.SharedFolders ?? request.Components, token,
            ordinaryStreamCompat: true, allowDuplicateSlots: true);
        notes.AddRange(source.Notes);
        var units = new Dictionary<string, IasResource>(StringComparer.Ordinal);
        var packages = new Dictionary<string, IasResource>(StringComparer.Ordinal);
        var records = new Dictionary<(ulong Type, ulong Id), IasResource>();
        var locations = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var origins = new Dictionary<(ulong Type, ulong Id), List<MaterialSource>>();
        var sources = new List<MaterialSource>();

        // 上游 ordinary 恒按 armor=True 调用 armor_groups；这里再叠一层部署语义：管理器部署时会把
        // 各组件里的同槽位补丁顺序重编号成 patch_0…patch_N，游戏按槽序加载、高槽位覆盖低槽位。
        // 所以同一归档的多个组按扫描顺序合并成一个版本，分散在不同目录的部件都是叠加层。
        foreach (var bucket in source.Groups.GroupBy(group => group.Archive)
                     .OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var groups = bucket.OrderBy(group => group.Sequence).ToList();
            var merged = new Dictionary<(ulong Type, ulong Id), (IasResource Resource, int Sequence)>();
            var overridden = 0;
            foreach (var group in groups)
            {
                token.ThrowIfCancellationRequested();
                // 独立渲染配置：整份三件套原样拷贝，不进任何依赖表。必须在资源类型校验之前判定，
                // 否则 render_config 会被当成"护甲外观以外的资源"拒绝。
                if (group.Records.Count == 1
                    && group.Records.ContainsKey((Ias2MaterialPatches.RenderConfigType, Parse(bucket.Key))))
                {
                    sources.Add(new MaterialSource(group, new Dictionary<(ulong Type, ulong Id), IasResource>(),
                        new HashSet<(ulong, ulong)>()));
                    continue;
                }
                var materials = new Dictionary<(ulong Type, ulong Id), IasResource>();
                var kept = new Dictionary<(ulong Type, ulong Id), IasResource>();
                var modelKeys = new HashSet<(ulong Type, ulong Id)>();
                foreach (var (key, resource) in group.Records)
                {
                    if (key.Type is MaterialType or TextureType)
                    {
                        materials[key] = resource;
                        continue;
                    }
                    modelKeys.Add(key);
                    if (key.Type == UnitType)
                    {
                        if (merged.TryGetValue(key, out var prior) && !Same(prior.Resource, resource))
                        {
                            if (prior.Sequence >= group.Sequence) continue;
                            if (!Ias2MaterialPatches.IsMaterialOverlay(prior.Resource, resource,
                                    materials.Keys.Where(item => item.Type == MaterialType)
                                        .Select(item => item.Id).ToHashSet()))
                                overridden++;
                        }
                        merged[key] = (resource, group.Sequence);
                        continue;
                    }
                    if (key.Type == PackageType)
                    {
                        var uid = $"{key.Id:x16}";
                        if (packages.TryGetValue(uid, out var existing) && !Same(existing, resource))
                            throw new InvalidDataException("模型包含相互冲突的装备 package：" + uid);
                        packages[uid] = resource;
                        continue;
                    }
                    if (key.Type != BonesType)
                        throw new InvalidDataException(
                            $"这个包包含护甲外观以外的资源，请选择单独的护甲模型包（{key.Type:x16}/{key.Id:x16}）。");
                    kept[key] = resource;
                }
                // 作者自带骨骼：上游原样放进核心补丁，私有 Unit 直接引用，不再另生成一份。
                foreach (var (key, resource) in kept) Put(records, key, resource);
                if (modelKeys.Count > 0 && materials.Count == 0)
                {
                    // 纯模型组只提供 Unit/Bones，不需要另写一份作者文件。
                    sources.Add(new MaterialSource(group, materials, modelKeys));
                    continue;
                }
                var current = new MaterialSource(group, materials, modelKeys);
                sources.Add(current);
                foreach (var (key, resource) in materials)
                {
                    if (!origins.TryGetValue(key, out var list)) origins[key] = list = [];
                    foreach (var prior in list)
                        if (!string.Equals(prior.Group.Archive, group.Archive, StringComparison.Ordinal)
                            && !Same(prior.Materials[key], resource))
                            throw new InvalidDataException(
                                $"材质或贴图资源 {key.Type:x16}/{key.Id:x16} 冲突：" +
                                $"{prior.Group.MainName} / {group.MainName}");
                    list.Add(current);
                    // 同一归档内按部署顺序取最后一层；跨归档内容已校验一致，取谁都是同一份。
                    records[key] = list.Where(item => item.Group.Archive == group.Archive)
                        .OrderBy(item => item.Group.Sequence).Last().Materials[key];
                }
            }
            foreach (var (key, item) in merged)
                RegisterUnit(units, locations, bucket.Key, key, item.Resource);
            if (overridden > 0)
                notes.Add($"{bucket.Key} 有 {overridden} 个部件在多个补丁槽位里存在不同版本，" +
                          "已按游戏加载顺序取最高槽位的版本。");
        }

        static ulong Parse(string archive) => ulong.Parse(archive, System.Globalization.NumberStyles.HexNumber);

        if (units.Count == 0)
            throw new InvalidOperationException("此包没有护甲模型 Unit，无法生成可选的 F4 外观。");
        progress?.Report(new(20, "识别原版装备槽位"));
        var outfits = Ias2Identify.Identify(units, locations);
        if (outfits.Count == 0)
            throw new InvalidOperationException(
                "模型部件未能对应到已知护甲槽位。使用私有部件编号的模型请选择配套 IAS 骨骼包。");

        var selected = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (outfitKey, outfit) in outfits)
        foreach (var keys in outfit.Shapes.Values)
        foreach (var key in keys)
        {
            if (!selected.TryGetValue(key, out var set))
                selected[key] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(outfitKey.Archive);
        }
        var arcs = outfits.Keys.Select(key => key.Archive).ToHashSet(StringComparer.Ordinal);
        progress?.Report(new(30, "规划补丁布局"));
        var plan = PlanLayout(source, sources, arcs);
        var supplied = records.Keys.ToHashSet();

        var meta = ReadManifest(source.Root);
        var name = string.IsNullOrWhiteSpace(meta.Name) ? request.Name : meta.Name;
        var author = string.IsNullOrWhiteSpace(request.Author) ? meta.Author ?? string.Empty : request.Author;
        var identity = string.IsNullOrWhiteSpace(meta.Guid) ? Digest(records, units, packages) : meta.Guid!;
        var guid = Ias2Identity.Uuid5(Ias2Identity.UrlNamespace, "hd2/ordinary/" + identity);
        var guidHex = Ias2Identity.Hex(guid);
        var ns = "mods/ias_port/ordinary_" + guidHex;

        progress?.Report(new(40, "生成私有 Unit 与 Bones"));
        var privateIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var dependencies = new Dictionary<string, HashSet<(ulong Type, ulong Id)>>(StringComparer.Ordinal);
        foreach (var key in selected.Keys.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var uid = ulong.Parse(key, System.Globalization.NumberStyles.HexNumber);
            var alias = IasHash.Murmur64(ns + "/unit/" + key);
            var bonesId = IasHash.Murmur64(ns + "/bones/" + key);
            var unit = units[key];
            var local = (byte[])unit.Toc.Clone();
            var originalBones = BinaryPrimitives.ReadUInt64LittleEndian(local.AsSpan(8));
            if (supplied.Contains((BonesType, originalBones)))
            {
                bonesId = originalBones;
            }
            else
            {
                BinaryPrimitives.WriteUInt64LittleEndian(local.AsSpan(8), bonesId);
                Put(records, (BonesType, bonesId),
                    new IasResource(Ias2Identity.MakeBones(local, [], uid, Ias2Catalog.Bones), [], []));
            }
            Put(records, (UnitType, alias), new IasResource(local, unit.Gpu, unit.Stream));
            privateIds[key] = $"{alias:x16}";
            foreach (var arc in selected[key])
            {
                if (!dependencies.TryGetValue(arc, out var deps))
                    dependencies[arc] = deps = [];
                deps.Add((UnitType, alias));
                deps.Add((BonesType, bonesId));
            }
        }

        progress?.Report(new(45, "打包配色选项"));
        (ulong Alias, ulong BonesId)? Identity(string key, byte[] toc)
        {
            if (!units.ContainsKey(key)) return null;
            var alias = IasHash.Murmur64(ns + "/unit/" + key);
            var original = toc.Length >= 16 ? BinaryPrimitives.ReadUInt64LittleEndian(toc.AsSpan(8)) : 0ul;
            // 作者自带骨骼时主流程沿用原 bones id，分支必须一致，否则换色后骨骼引用会指向不存在的资源。
            var bones = supplied.Contains((BonesType, original))
                ? original
                : IasHash.Murmur64(ns + "/bones/" + key);
            return (alias, bones);
        }
        var art = options is null ? null : Ias2OptionBranches.Build(request.ModPath, options, Identity, notes, token);

        progress?.Report(new(50, "编译绑定与入口 Lua"));
        var known = new Dictionary<uint, string>(Ias2Catalog.Bones);
        var game = new IasGameData(request.GameDataRoot);
        var referenceCache = new Dictionary<string, Dictionary<uint, double[]>>(StringComparer.Ordinal);
        var alternativesCache = new Dictionary<string, Dictionary<uint, double[]>>(StringComparer.Ordinal);
        Dictionary<uint, double[]> Reference(string archive, string key)
        {
            var cacheKey = archive + "/" + key;
            if (referenceCache.TryGetValue(cacheKey, out var cached)) return cached;
            var resource = game.Resource(archive, UnitType, ulong.Parse(key, System.Globalization.NumberStyles.HexNumber));
            var frames = Ias2Retarget.StockFrames(resource.Toc, known);
            referenceCache[cacheKey] = frames;
            return frames;
        }
        Dictionary<uint, double[]> Alternative(string archive, string key)
        {
            var cacheKey = archive + "/" + key;
            if (alternativesCache.TryGetValue(cacheKey, out var cached)) return cached;
            var resource = game.Resource(archive, UnitType, ulong.Parse(key, System.Globalization.NumberStyles.HexNumber));
            var frames = Ias2Retarget.StockFrames(resource.Toc, known);
            alternativesCache[cacheKey] = frames;
            return frames;
        }

        var looks = BuildLooks(outfits);
        var scripts = new List<(ulong Id, byte[] Script)>();
        foreach (var (label, parts) in looks)
        {
            token.ThrowIfCancellationRequested();
            var operations = new List<Ias2Operation>();
            var operationIds = new Dictionary<string, int>(StringComparer.Ordinal);
            var profiles = new Dictionary<string, IReadOnlyList<Ias2ProfileRow>>(StringComparer.Ordinal);
            var routes = new List<(string Stock, string Private, string Domain)>();
            var lookId = string.Join("_", parts.Select(part => part.Key.Domain + "_" + part.Key.Equipment));
            var title = looks.Count == 1 ? name : name + " · " + label;
            var modelId = "ordinary_" + guidHex + "_" + lookId;
            foreach (var (key, outfit) in parts)
            {
                foreach (var stock in outfit.Shapes.Values.SelectMany(keys => keys).Distinct(StringComparer.Ordinal)
                             .Order(StringComparer.Ordinal))
                {
                    var alternatives = outfit.Alternatives.TryGetValue(stock, out var keys) ? keys : [];
                    var rows = Ias2Retarget.Profile(units[stock].Toc, Reference(key.Archive, stock), known,
                        operations, operationIds, alternatives.Select(alt => Alternative(key.Archive, alt)));
                    profiles[privateIds[stock]] = rows;
                    routes.Add((stock, privateIds[stock], key.Domain));
                }
            }
            var version = RequiredVersion(parts.Select(part => part.Key.Archive));
            var model = ModelValue(modelId, title, parts, outfit => outfit.Shapes);
            var script = Ias2Descriptor.RenderOwner(
                "mods/ias_port/ias_" + Ias2Identity.Hex(Ias2Identity.Uuid5(guid, lookId)),
                author, version, model, RoutesValue(routes), OperationsValue(operations),
                ProfilesValue(profiles), IasValue.Obj(("hosts", IasValue.Obj()), ("owner", IasValue.Obj())));
            var bytes = Ias2Descriptor.Wrap(script, title, author, version);
            var entry = "mods/ias_port/ias_" + Ias2Identity.Hex(Ias2Identity.Uuid5(guid, lookId));
            var luaId = IasHash.Murmur64(entry);
            var payload = new byte[8 + bytes.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(payload, (uint)bytes.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), 2);
            bytes.CopyTo(payload, 8);
            Put(records, (IasResourceTypes.Lua, luaId), new IasResource(payload, [], [], [0, 0, 16, 16]));
            scripts.Add((luaId, bytes));
            foreach (var (key, _) in parts)
            {
                if (!dependencies.TryGetValue(key.Archive, out var deps))
                    dependencies[key.Archive] = deps = [];
                deps.Add((IasResourceTypes.Lua, luaId));
            }
        }

        progress?.Report(new(65, "重写装备 package 依赖"));
        foreach (var arc in arcs.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var (owner, packageId) = Ias2Identify.LocatePackage(game, arc);
            var stockPackage = game.Resource(owner, PackageType, packageId);
            var authored = Ias2Identity.ReadPairs(stockPackage.Toc).ToList();
            if (packages.TryGetValue(arc, out var authoredPackage))
            {
                foreach (var (type, id) in Ias2Identity.ReadPairs(authoredPackage.Toc))
                {
                    var target = type == UnitType && privateIds.TryGetValue($"{id:x16}", out var alias)
                        ? ulong.Parse(alias, System.Globalization.NumberStyles.HexNumber)
                        : id;
                    authored.Add((type, target));
                }
            }
            var deps = authored.ToHashSet();
            deps.UnionWith(supplied);
            if (dependencies.TryGetValue(arc, out var extra)) deps.UnionWith(extra);
            // 与上游一致：再按 Unit 材质表与材质链补齐一次，装备 package 少写边也能加载。
            Ias2MaterialPatches.ExpandDependencies(deps, records, Origin);
            Put(records, (PackageType, packageId),
                new IasResource(Ias2Identity.WritePairs(stockPackage.Toc, deps), [], []));
        }

        byte[]? Origin((ulong Type, ulong Id) key)
            => origins.TryGetValue(key, out var list)
                ? list.OrderByDescending(item => item.Group.Sequence).First().Materials[key].Toc
                : null;

        progress?.Report(new(80, request.PackageAsZip ? "写出模型 ZIP" : "写出模型文件夹"));
        var preview = Ias2Preview.Resolve(source.Root, request.ThumbnailPath);
        var manifest = ManifestValue(name, guid, author, arcs, preview?.Name, art);
        var outputName = SafeName(name);
        Directory.CreateDirectory(request.OutputDirectory);
        var outputPath = Path.Combine(request.OutputDirectory,
            request.PackageAsZip ? outputName + ".zip" : outputName);
        WriteOutput(outputPath, request.PackageAsZip, manifest, plan, sources, records, preview, request.ModPath, art, token);
        Verify(outputPath, request.PackageAsZip, plan, scripts, art, token);
        progress?.Report(new(100, "转换完成"));
        return new Ias2ArtifactResult(outputName, outputPath, notes);
    }

    private static bool Same(IasResource left, IasResource right)
        => left.Toc.AsSpan().SequenceEqual(right.Toc)
           && left.Stream.Length == right.Stream.Length && left.Gpu.Length == right.Gpu.Length
           && PayloadEquals(left.Stream, right.Stream) && PayloadEquals(left.Gpu, right.Gpu);

    private static bool PayloadEquals(IasPayload left, IasPayload right)
    {
        if (left.Length != right.Length) return false;
        if (left.Length == 0) return true;
        var buffer = new byte[1 << 16];
        for (long offset = 0; offset < left.Length; offset += buffer.Length)
        {
            var count = (int)Math.Min(buffer.Length, left.Length - offset);
            left.CopyTo(offset, buffer.AsSpan(0, count));
            var other = new byte[count];
            right.CopyTo(offset, other);
            if (!buffer.AsSpan(0, count).SequenceEqual(other)) return false;
        }
        return true;
    }

    private static void Put(Dictionary<(ulong Type, ulong Id), IasResource> records,
        (ulong Type, ulong Id) key, IasResource value)
    {
        if (records.TryGetValue(key, out var existing) && !Same(existing, value))
            throw new InvalidDataException($"模型包含相互冲突的资源或多套互斥选项：{key.Type:x16}/{key.Id:x16}");
        records[key] = value;
    }

    private static void RegisterUnit(Dictionary<string, IasResource> units,
        Dictionary<string, HashSet<string>> locations, string archive, (ulong Type, ulong Id) key, IasResource resource)
    {
        var uid = $"{key.Id:x16}";
        if (units.TryGetValue(uid, out var existing) && !Same(existing, resource))
            throw new InvalidDataException("模型包含相互冲突的资源或多套互斥选项：" + uid);
        units[uid] = resource;
        if (!locations.TryGetValue(uid, out var set))
            locations[uid] = set = new HashSet<string>(StringComparer.Ordinal);
        set.Add(archive);
    }

    private sealed record MaterialSource(Ias2Group Group, IReadOnlyDictionary<(ulong, ulong), IasResource> Materials,
        IReadOnlySet<(ulong, ulong)> ModelKeys);

    private sealed record Layout(string CoreStem, Dictionary<string, Dictionary<string, string>> Members,
        IReadOnlyList<MaterialSource> Protected);

    /// <summary>
    /// 输出布局：每个归档按部署顺序重编号成连续的 <c>patch_0…patch_N</c>。作者的不同组件可能
    /// 各自带一份 <c>patch_0</c>，管理器部署时会顺序重编号，成品必须做同样的事才能保住加载顺序。
    /// </summary>
    private static Layout PlanLayout(Ias2Source source, IReadOnlyList<MaterialSource> sources,
        IReadOnlySet<string> arcs)
    {
        var occupied = new Dictionary<(string Archive, int Slot), MaterialSource>();
        var assigned = new List<(MaterialSource Item, string Stem)>();
        var next = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in sources.OrderBy(item => item.Group.Archive, StringComparer.Ordinal)
                     .ThenBy(item => item.Group.Sequence))
        {
            var unknown = item.ModelKeys
                .Where(key => key.Item1 is not (UnitType or BonesType) && key.Item1 != PackageType)
                .ToList();
            if (unknown.Count > 0)
                throw new InvalidDataException("不能安全拆分非模型或未知资源：" + item.Group.MainName);
            if (item.Materials.Count == 0 && item.ModelKeys.Count > 0) continue;
            var archive = item.Group.Archive;
            var slot = next.TryGetValue(archive, out var value) ? value : 0;
            next[archive] = slot + 1;
            occupied[(archive, slot)] = item;
            assigned.Add((item, $"Addon/{archive}.patch_{slot}"));
        }
        var core = FreeStem(Ias2Identify.MainArchive, occupied, boot: true);
        var members = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var (item, stem) in assigned)
        {
            var extensions = new Dictionary<string, string>(StringComparer.Ordinal) { [""] = stem };
            if (item.Group.StreamName is not null) extensions[".stream"] = stem + ".stream";
            if (item.Group.GpuName is not null) extensions[".gpu_resources"] = stem + ".gpu_resources";
            members[item.Group.MainName] = extensions;
        }
        return new Layout(core, members, assigned.Select(item => item.Item).ToList());
    }

    private static string FreeStem(string archive, IReadOnlyDictionary<(string Archive, int Slot), MaterialSource> occupied,
        bool boot = false)
    {
        var holes = 0;
        for (var slot = 0; slot < 4096; slot++)
        {
            var name = $"Addon/{archive}.patch_{slot}";
            if (!occupied.TryGetValue((archive, slot), out var item)) return name;
            if (boot)
            {
                holes = string.Equals(Path.GetFileName(item.Group.MainName), name["Addon/".Length..],
                    StringComparison.OrdinalIgnoreCase) ? 0 : holes + 1;
                if (holes == 64) break;
            }
        }
        throw new InvalidDataException($"归档 {archive} 在扫描范围内没有空闲 Patch 槽位。");
    }

    private static void WriteOutput(string path, bool asZip, IasValue manifest, Layout plan,
        IReadOnlyList<MaterialSource> sources, IReadOnlyDictionary<(ulong Type, ulong Id), IasResource> records,
        Ias2Preview? preview, string modPath, Ias2OptionsArtifact? art, CancellationToken token)
    {
        using var output = Ias2Output.Create(path, asZip);
        output.Write("manifest.json", Encoding.UTF8.GetBytes(IasLua.Compact(manifest)), token);
        if (preview is not null) output.Write(preview.Name, preview.Data, token);
        foreach (var item in plan.Protected)
        {
            var members = plan.Members[item.Group.MainName];
            if (item.ModelKeys.Count > 0)
            {
                using var toc = new MemoryStream();
                using var gpu = new MemoryStream();
                using var stream = new MemoryStream();
                IasArchive.WriteTo(item.Materials.ToDictionary(pair => pair.Key, pair => pair.Value),
                    toc, gpu, stream, token);
                foreach (var (extension, name) in members)
                {
                    var data = extension switch
                    {
                        "" => toc.ToArray(),
                        ".gpu_resources" => gpu.ToArray(),
                        _ => stream.ToArray()
                    };
                    if (extension == ".stream" && data.Length == 0 && item.Group.StreamName is null) continue;
                    if (extension == ".gpu_resources" && data.Length == 0 && item.Group.GpuName is null) continue;
                    output.Write(name, data, token);
                }
            }
            else
            {
                output.Write(members[""], item.Group.Toc, token);
                if (members.TryGetValue(".gpu_resources", out var gpuName))
                    output.Write(gpuName, ReadPayload(item.Group.Gpu, token), token);
                if (members.TryGetValue(".stream", out var streamName))
                    output.Write(streamName, ReadPayload(item.Group.Stream, token), token);
            }
        }
        using var coreToc = new MemoryStream();
        using var coreGpu = new MemoryStream();
        using var coreStream = new MemoryStream();
        IasArchive.WriteTo(records, coreToc, coreGpu, coreStream, token);
        output.Write(plan.CoreStem, coreToc.ToArray(), token);
        output.Write(plan.CoreStem + ".gpu_resources", coreGpu.ToArray(), token);
        output.Write(plan.CoreStem + ".stream", coreStream.ToArray(), token);
        Ias2OptionBranches.Write(output, modPath, art, token);
    }

    private static byte[] ReadPayload(IasPayload payload, CancellationToken token)
    {
        using var stream = new MemoryStream();
        payload.WriteTo(stream, token);
        return stream.ToArray();
    }

    private static void Verify(string path, bool asZip, Layout plan, IReadOnlyList<(ulong Id, byte[] Script)> scripts,
        Ias2OptionsArtifact? art, CancellationToken token)
    {
        using var output = Ias2Output.Open(path, asZip);
        if (output.Read("manifest.json") is null)
            throw new InvalidDataException("成品缺少 manifest.json。");
        var main = output.Read(plan.CoreStem)
                   ?? throw new InvalidDataException("成品缺少模型主补丁。");
        var rows = IasArchive.ReadRows(main);
        foreach (var (id, _) in scripts)
        {
            if (!rows.ContainsKey((IasResourceTypes.Lua, id)))
                throw new InvalidDataException("成品缺少模型入口 Lua。");
        }
        Ias2OptionBranches.Verify(output, art);
        token.ThrowIfCancellationRequested();
    }

    private static IasValue ManifestValue(string name, Guid guid, string author, IReadOnlySet<string> arcs,
        string? icon, Ias2OptionsArtifact? art)
    {
        var entries = new List<(string, IasValue)>
        {
            ("Version", IasValue.Of(1L)),
            ("Guid", IasValue.Of(guid.ToString())),
            ("Name", IasValue.Of(Ias2Identity.PatchTitle(name))),
            ("Author", IasValue.Of(author)),
            ("Options", Ias2OptionBranches.ManifestOptions(art))
        };
        if (icon is not null) entries.Add(("IconPath", IasValue.Of(icon)));
        var minimum = MinimumRuntime(arcs);
        if (minimum is not null)
            entries.Add(("Description", IasValue.Of($"请配合 IAS 2.0 解算前置 {minimum} 或更新版本使用。")));
        return IasValue.Obj(entries.ToArray());
    }

    private static string RequiredVersion(IEnumerable<string> archives)
        => MinimumRuntime(archives.ToHashSet(StringComparer.Ordinal)) ?? "RC3.7.15";

    private static string? MinimumRuntime(IReadOnlySet<string> archives)
    {
        var versions = Ias2Catalog.Contracts
            .Where(contract => archives.Contains(contract.Archive) && !string.IsNullOrWhiteSpace(contract.MinimumRuntime))
            .Select(contract => contract.MinimumRuntime!)
            .ToList();
        return versions.Count == 0 ? null : versions.MaxBy(VersionKey);
    }

    private static (int, int, int) VersionKey(string version)
    {
        var parts = version.StartsWith("RC", StringComparison.OrdinalIgnoreCase) ? version[2..] : version;
        var numbers = parts.Split('.').Select(item => int.TryParse(item, out var value) ? value : 0).ToArray();
        return (numbers.ElementAtOrDefault(0), numbers.ElementAtOrDefault(1), numbers.ElementAtOrDefault(2));
    }

    private static string Digest(
        IReadOnlyDictionary<(ulong Type, ulong Id), IasResource> records,
        IReadOnlyDictionary<string, IasResource> units,
        IReadOnlyDictionary<string, IasResource> packages)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        void Append(IasPayload payload)
        {
            Span<byte> length = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(length, (ulong)payload.Length);
            hash.AppendData(length);
            for (long offset = 0; offset < payload.Length; offset += buffer.Length)
            {
                var count = (int)Math.Min(buffer.Length, payload.Length - offset);
                payload.CopyTo(offset, buffer.AsSpan(0, count));
                hash.AppendData(buffer, 0, count);
            }
        }
        void Entry(ulong type, ulong id, byte[] toc, IasPayload stream, IasPayload gpu)
        {
            hash.AppendData(Encoding.ASCII.GetBytes($"({type},{id})"));
            Span<byte> length = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(length, (ulong)toc.Length);
            hash.AppendData(length);
            hash.AppendData(toc);
            Append(stream);
            Append(gpu);
        }
        foreach (var (key, value) in records.OrderBy(pair => pair.Key.Type).ThenBy(pair => pair.Key.Id))
            Entry(key.Type, key.Id, value.Toc, value.Stream, value.Gpu);
        foreach (var (key, value) in units.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            Entry(UnitType, ulong.Parse(key, System.Globalization.NumberStyles.HexNumber),
                value.Toc, value.Stream, value.Gpu);
        foreach (var (key, value) in packages.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            Entry(PackageType, ulong.Parse(key, System.Globalization.NumberStyles.HexNumber),
                value.Toc, IasPayload.Empty, IasPayload.Empty);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static List<(string Label, List<((string Archive, string Equipment, string Domain) Key, Ias2Outfit Outfit)> Parts)>
        BuildLooks(IReadOnlyDictionary<(string Archive, string Equipment, string Domain), Ias2Outfit> outfits)
    {
        var byLabel = new Dictionary<string, List<((string, string, string) Key, Ias2Outfit Outfit)>>(StringComparer.Ordinal);
        foreach (var (key, outfit) in outfits.OrderBy(pair => pair.Key.Archive, StringComparer.Ordinal)
                     .ThenBy(pair => pair.Key.Equipment, StringComparer.Ordinal)
                     .ThenBy(pair => pair.Key.Domain, StringComparer.Ordinal))
        {
            if (!byLabel.TryGetValue(outfit.Label, out var list))
                byLabel[outfit.Label] = list = [];
            list.Add((key, outfit));
        }
        var looks = new List<(string, List<((string, string, string), Ias2Outfit)>)>();
        foreach (var (label, parts) in byLabel)
        {
            if (parts.Select(part => part.Key.Item3).Distinct(StringComparer.Ordinal).Count() == parts.Count)
            {
                looks.Add((label, parts));
                continue;
            }
            foreach (var part in parts)
            {
                var kind = part.Key.Item3 == "head" ? "头盔" : "身体";
                looks.Add((label + " · " + kind + " " + part.Key.Item2, [part]));
            }
        }
        return looks;
    }

    private static IasValue ModelValue(string id, string title,
        List<((string Archive, string Equipment, string Domain) Key, Ias2Outfit Outfit)> parts,
        Func<Ias2Outfit, Dictionary<string, List<string>>> shapes)
    {
        var domains = new List<(string, IasValue)>();
        var shapeValues = new List<(string, IasValue)>();
        var equipment = new List<(string, IasValue)>();
        var replacement = new List<(string, IasValue)>();
        foreach (var (key, outfit) in parts)
        {
            domains.Add((key.Domain, IasValue.Obj()));
            shapeValues.Add((key.Domain, IasValue.Obj(shapes(outfit)
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => (pair.Key, IasValue.Of(pair.Value.Select(IasValue.Of).ToList()))).ToArray())));
            equipment.Add((key.Domain, IasValue.Obj(
                ("archive", IasValue.Of(outfit.Family)),
                ("equipment", IasValue.Of(key.Equipment)),
                ("sourceArchive", IasValue.Of(key.Archive)))));
            replacement.Add((key.Domain, IasValue.Obj(outfit.Slots
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => (pair.Key, IasValue.Of(pair.Value.Select(value => IasValue.Of(value)).ToList())))
                .ToArray())));
        }
        return IasValue.Obj(
            ("id", IasValue.Of(id)),
            ("name", IasValue.Of(title)),
            ("domains", IasValue.Obj(domains.ToArray())),
            ("shapes", IasValue.Obj(shapeValues.ToArray())),
            ("equipment", IasValue.Obj(equipment.ToArray())),
            ("ordinaryReplacement", IasValue.Of(true)),
            ("replacementCells", IasValue.Obj(replacement.ToArray())));
    }

    private static IasValue RoutesValue(IEnumerable<(string Stock, string Private, string Domain)> routes)
        => IasValue.Obj(routes.OrderBy(route => route.Stock, StringComparer.Ordinal)
            .Select(route => (route.Stock, IasValue.Of([IasValue.Of(route.Private), IasValue.Of(route.Domain)])))
            .ToArray());

    private static IasValue OperationsValue(IEnumerable<Ias2Operation> operations)
        => IasValue.Of(operations.Select(operation => IasValue.Of([
            IasValue.Of(operation.Parent),
            IasValue.Of(operation.ParentRotation.Select(IasValue.Of).ToList()),
            IasValue.Of(operation.JointRotation.Select(IasValue.Of).ToList())])).ToList());

    private static IasValue ProfilesValue(IReadOnlyDictionary<string, IReadOnlyList<Ias2ProfileRow>> profiles)
        => IasValue.Obj(profiles.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => (pair.Key, IasValue.Of(pair.Value.Select(row => row.Basis is null
                ? IasValue.Of([IasValue.Of(row.Node), IasValue.Of(row.Name), IasValue.Of(row.Operation)])
                : IasValue.Of([IasValue.Of(row.Node), IasValue.Of(row.Name), IasValue.Of(0L),
                    IasValue.Of(row.Basis.Select(IasValue.Of).ToList())])).ToList())))
            .ToArray());

    private static (string? Name, string? Author, string? Guid) ReadManifest(string root)
    {
        var path = Path.Combine(root, "manifest.json");
        if (!File.Exists(path)) return (null, null, null);
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
            var item = document.RootElement;
            return (
                item.TryGetProperty("Name", out var name) ? name.GetString() : null,
                item.TryGetProperty("Author", out var author) ? author.GetString() : null,
                item.TryGetProperty("Guid", out var guid) ? guid.GetString() : null);
        }
        catch (System.Text.Json.JsonException)
        {
            return (null, null, null);
        }
    }

    private static string SafeName(string name)
    {
        var invalid = Regex.Replace(name ?? string.Empty, "[\\x00-\\x1f\\x7f<>:\"/\\\\|?*]", "_").Trim().TrimEnd('.');
        return invalid.Length == 0 ? "IAS2_Model" : invalid;
    }
}
