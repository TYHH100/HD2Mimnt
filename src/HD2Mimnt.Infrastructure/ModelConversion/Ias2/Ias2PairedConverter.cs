using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.Core.ModelConversion;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>
/// 模型补丁 + IAS 成品骨骼包 → IAS 2.0 模型模组。对应上游 convert.prepare：
/// 按 .isolation.ini 的装备路由私有化 Unit、用 rigbin 骨表补 Bones、
/// 生成重定向 profiles/operations 与 F4 自由部件树，最后写出标准 HD2MM ZIP。
/// </summary>
public static class Ias2PairedConverter
{
    private const ulong PackageType = IasResourceTypes.Package;
    private const ulong UnitType = IasResourceTypes.Unit;
    private const ulong BonesType = IasResourceTypes.Bones;
    private const ulong MaterialType = IasResourceTypes.Material;
    private const ulong TextureType = IasResourceTypes.Texture;

    public static Task<Ias2ArtifactResult> BuildAsync(Ias2ConvertRequest request, IProgress<Ias2BuildProgress>? progress,
        CancellationToken token)
        => Task.Run(() => Build(request, progress, token), token);

    private static Ias2ArtifactResult Build(Ias2ConvertRequest request, IProgress<Ias2BuildProgress>? progress,
        CancellationToken token)
    {
        var notes = new List<string>();
        progress?.Report(new(5, "校验 IAS 成品骨骼包"));
        using var pack = Ias2RigPack.Open(request.RigPackPath
            ?? throw new InvalidOperationException("配对路线需要 IAS 成品骨骼包。"), token);
        progress?.Report(new(10, "扫描模型补丁"));
        // 配色模组的差异目录不能一起扫：同槽位的多份补丁会被判成冲突。先按清单切出共享模型目录，
        // 差异目录留到后面单独打成成品内的互斥选项。
        var options = Ias2OptionBranches.Resolve(request, token);
        using var source = Ias2Source.Open(request.ModPath, options?.SharedFolders ?? request.Components, token);
        notes.AddRange(source.Notes);
        var arcs = pack.Equipment.Values.Select(item => item.Archive).ToHashSet(StringComparer.Ordinal);
        var units = new Dictionary<string, IasResource>(StringComparer.Ordinal);
        var packages = new Dictionary<string, IasResource>(StringComparer.Ordinal);
        var records = new Dictionary<(ulong Type, ulong Id), IasResource>();
        var sources = new List<MaterialSource>();
        var locations = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var origins = new Dictionary<(ulong Type, ulong Id), List<MaterialSource>>();
        var common = new HashSet<(ulong Type, ulong Id)>();
        Collect(source, arcs, units, packages, records, sources, locations, origins, common, notes, token,
            allowLayered: options is not null);

        if (units.Count == 0)
            throw new InvalidOperationException("此包没有护甲模型 Unit，无法生成 IAS 2.0 模型。");
        var groups = source.Groups.Select(group => group.Archive).ToHashSet(StringComparer.Ordinal);
        var missing = arcs.Except(groups, StringComparer.Ordinal).ToList();
        if (missing.Count > 0)
            throw new InvalidDataException("模型包与 IAS 目标装备不匹配，缺少归档：" + string.Join(", ", missing));

        progress?.Report(new(20, "规划补丁布局"));
        var plan = PlanLayout(source, sources, arcs);
        var meta = ReadManifest(source.Root);
        var name = string.IsNullOrWhiteSpace(meta.Name) ? request.Name : meta.Name;
        var author = string.IsNullOrWhiteSpace(request.Author)
            ? meta.Author ?? pack.Author() ?? string.Empty
            : request.Author;
        var identity = string.IsNullOrWhiteSpace(pack.MetaId) ? meta.Guid ?? Digest(units, packages) : pack.MetaId!;
        var guid = Ias2Identity.Uuid5(Ias2Identity.UrlNamespace, "hd2/ias/" + identity);
        var mid = "ias_" + Ias2Identity.Hex(guid);
        var entry = "mods/ias_port/" + mid;

        progress?.Report(new(30, "私有化 Unit 与 Bones"));
        var known = new Dictionary<uint, string>(Ias2Catalog.Bones);
        foreach (var rows in pack.Rigs.Values)
        foreach (var row in rows)
            known[IasHash.Murmur32(row.Name)] = row.Name;

        var privateIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var dependencies = new Dictionary<string, HashSet<(ulong Type, ulong Id)>>(StringComparer.Ordinal);
        var staticUnits = new List<string>();
        foreach (var (key, resource) in units.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var uid = ulong.Parse(key, System.Globalization.NumberStyles.HexNumber);
            var alias = IasHash.Murmur64($"{entry}/{UnitType:x16}/{key}");
            var bonesId = IasHash.Murmur64($"{entry}/{BonesType:x16}/{key}");
            if (resource.Stream.Length > 0)
                throw new InvalidDataException("该装备 Unit 使用流式网格，当前版本暂不支持：" + key);
            var rows = pack.Rigs.TryGetValue(key, out var table) ? table : [];
            var local = (byte[])resource.Toc.Clone();
            var boneBody = Ias2Identity.MakeBones(local, rows.Select(row => (row.Name, row.Slot)).ToList(), uid, known);
            BinaryPrimitives.WriteUInt64LittleEndian(local.AsSpan(8), bonesId);
            Put(records, (BonesType, bonesId), new IasResource(boneBody, [], []));
            Put(records, (UnitType, alias), new IasResource(local, resource.Gpu, resource.Stream));
            privateIds[key] = $"{alias:x16}";
            if (rows.Count == 0) staticUnits.Add($"{alias:x16}");
            foreach (var arc in locations.GetValueOrDefault(key) ?? [])
            {
                if (!arcs.Contains(arc)) continue;
                if (!dependencies.TryGetValue(arc, out var deps)) dependencies[arc] = deps = [];
                deps.Add((UnitType, alias));
                deps.Add((BonesType, bonesId));
            }
        }

        progress?.Report(new(40, "打包配色选项"));
        (ulong Alias, ulong BonesId)? Identity(string key, byte[] toc)
        {
            if (!units.ContainsKey(key)) return null;
            return (IasHash.Murmur64($"{entry}/{UnitType:x16}/{key}"),
                IasHash.Murmur64($"{entry}/{BonesType:x16}/{key}"));
        }
        var art = options is null ? null : Ias2OptionBranches.Build(request.ModPath, options, Identity, notes, token);

        progress?.Report(new(45, "还原隔离路由"));
        var appearance = Ias2Appearance.Read(pack, privateIds, pack.Equipment, token);
        var unknownRefs = appearance.References.Where(reference => !privateIds.ContainsKey(reference)).ToList();
        if (unknownRefs.Count > 0)
            throw new InvalidDataException("差分配置引用了缺失部件：" + string.Join(", ", unknownRefs));

        progress?.Report(new(60, "编译骨架重定向"));
        var bindingSources = FindBindings(pack, privateIds, locations, token);
        var bindings = bindingSources.Select(item => item.PrivateId).ToHashSet(StringComparer.Ordinal);
        var compilation = bindings.Count == 0
            ? new Ias2RigCompilation(new Dictionary<string, IReadOnlyList<Ias2ProfileRow>>(StringComparer.Ordinal), [])
            : Ias2RigRetarget.Compile(pack, privateIds, bindings, key =>
                records[(UnitType, ulong.Parse(key, System.Globalization.NumberStyles.HexNumber))].Toc, token);

        progress?.Report(new(65, "编译物理与衣物姿态配置"));
        var profiles = CompileProfiles(pack, bindingSources, records, token);
        var profileRuntime = Ias2ProfileCompiler.MinimumRuntime(profiles);
        if (profiles.Count > 0)
            notes.Add($"已为 {profiles.Count} 个部件编译物理/衣物姿态配置，成品需要 IAS {profileRuntime} 或更新版本。");

        var cover = BuildCover(pack, notes);
        string? previewId = null;
        if (cover is not null)
        {
            var id = IasHash.Murmur64(entry + "/preview");
            var key = (TextureType, id);
            if (records.ContainsKey(key))
                throw new InvalidDataException("模型已占用生成封面的保留贴图 ID：" + $"{id:x16}");
            Put(records, key, new IasResource(cover.TextureToc, [], cover.TextureStream));
            foreach (var arc in arcs)
            {
                if (!dependencies.TryGetValue(arc, out var deps)) dependencies[arc] = deps = [];
                deps.Add(key);
            }
            previewId = $"{id:x16}";
        }

        progress?.Report(new(70, "生成外观入口"));
        var title = Ias2Identity.PatchTitle(name);
        var version = RequiredVersion(arcs, profileRuntime);
        var model = ModelValue(mid, title, pack.Equipment, appearance, previewId, author);
        var script = Ias2Descriptor.RenderOwner(entry, author, version, model, RoutesValue(appearance.Routes),
            OperationsValue(compilation.Operations), ProfilesValue(compilation.Profiles),
            IasValue.Obj(("hosts", IasValue.Obj()), ("owner", IasValue.Obj())));
        var luaBytes = Ias2Descriptor.Wrap(script, title, author, version);
        var luaId = IasHash.Murmur64(entry);
        var payload = new byte[8 + luaBytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, (uint)luaBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), 2);
        luaBytes.CopyTo(payload, 8);
        Put(records, (IasResourceTypes.Lua, luaId), new IasResource(payload, [], [], [0, 0, 16, 16]));
        foreach (var arc in arcs)
        {
            if (!dependencies.TryGetValue(arc, out var deps)) dependencies[arc] = deps = [];
            deps.Add((IasResourceTypes.Lua, luaId));
        }

        // profile.Unit 是私有 alias，locations 的键是原始 Unit ID；用反查表换算，
        // 否则模块 LUA 永远登记不进装备 PACKAGE 依赖表（上游 deps[arc].add((LUA, hash64(path)))）。
        var originalByPrivate = privateIds.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            var profileId = IasHash.Murmur64(profile.Path);
            var text = Encoding.UTF8.GetBytes(profile.Source);
            var body = new byte[8 + text.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(body, (uint)text.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), 2);
            text.CopyTo(body, 8);
            Put(records, (IasResourceTypes.Lua, profileId), new IasResource(body, [], [], [0, 0, 16, 16]));
            foreach (var arc in locations.GetValueOrDefault(originalByPrivate[profile.Unit]) ?? [])
            {
                if (!arcs.Contains(arc)) continue;
                if (!dependencies.TryGetValue(arc, out var deps)) dependencies[arc] = deps = [];
                deps.Add((IasResourceTypes.Lua, profileId));
            }
        }

        progress?.Report(new(80, "重写装备 package 依赖"));
        var supplied = records.Keys.ToHashSet();
        var game = new IasGameData(request.GameDataRoot);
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
            var deps = authored.Concat(dependencies.GetValueOrDefault(arc) ?? []).ToHashSet();
            // 非装备归档里的资源（主归档的共用网格、材质、渲染配置）对每个装备归档都算依赖。
            deps.UnionWith(common);
            ExpandDependencies(deps, records, origins);
            Put(records, (PackageType, packageId),
                new IasResource(Ias2Identity.WritePairs(stockPackage.Toc, deps), [], []));
        }

        progress?.Report(new(90, request.PackageAsZip ? "写出模型 ZIP" : "写出模型文件夹"));
        // 卡片图优先用源模组自己那张；骨骼包没有自带 icon 时，退回封面贴图导出的预览。
        var card = Ias2Preview.Resolve(source.Root, request.ThumbnailPath)
                   ?? (cover?.Preview is { Length: > 0 } bytes ? new Ias2Preview("preview.png", bytes) : null);
        var manifest = ManifestValue(name, guid, author, arcs, profileRuntime, card?.Name, art);
        var outputName = SafeName(name);
        Directory.CreateDirectory(request.OutputDirectory);
        var outputPath = Path.Combine(request.OutputDirectory,
            request.PackageAsZip ? outputName + ".zip" : outputName);
        WriteOutput(outputPath, request.PackageAsZip, manifest, plan, sources, records, card, request.ModPath, art, token);
        Verify(outputPath, request.PackageAsZip, plan, luaId, art, token);
        if (staticUnits.Count > 0)
            notes.Add($"{staticUnits.Count} 个部件没有 rigbin 骨表，按静态模型处理。");
        progress?.Report(new(100, "转换完成"));
        return new Ias2ArtifactResult(outputName, outputPath, notes);
    }

    /// <summary>
    /// 上游 <c>check_dependencies</c> 的依赖闭包：按 Unit 自己的材质表补齐材质，再沿材质父链
    /// 与贴图表补全。<paramref name="origins"/> 只登记作者自带的材质/贴图，原版绑定保持不动。
    /// </summary>
    private static void ExpandDependencies(HashSet<(ulong Type, ulong Id)> requested,
        IReadOnlyDictionary<(ulong Type, ulong Id), IasResource> records,
        IReadOnlyDictionary<(ulong Type, ulong Id), List<MaterialSource>> origins)
        => Ias2MaterialPatches.ExpandDependencies(requested, records, key =>
            origins.TryGetValue(key, out var list)
                ? list.OrderByDescending(item => item.Group.Slot).First().Materials[key].Toc
                : null);

    /// <summary>绑定部件的物理/姿态资源定位结果；<c>Physics</c>/<c>Pose</c> 为空表示该侧没有配置。</summary>
    private sealed record Ias2BindingSource(string Unit, string PrivateId, IReadOnlyList<Ias2RigRow> Rows,
        string? Physics, string? Pose);

    /// <summary>
    /// 上游 make_binding：部件带物理或姿态资源时才算需要重定向的绑定部件。
    /// 资源查找按上游顺序：先找 <c>.&lt;uid&gt;.hd2phys</c>，只有一条都没有时才回退到
    /// <c>.canonical.hd2phys</c>——两者不会混在一起当候选。
    /// </summary>
    private static IReadOnlyList<Ias2BindingSource> FindBindings(Ias2RigPack pack,
        IReadOnlyDictionary<string, string> privateIds, IReadOnlyDictionary<string, HashSet<string>> locations,
        CancellationToken token)
    {
        var result = new List<Ias2BindingSource>();
        foreach (var (uid, privateId) in privateIds.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (!pack.Rigs.TryGetValue(uid, out var rows) || rows.Count == 0) continue;
            var files = Members(pack, locations.GetValueOrDefault(uid));
            var names = rows.Select(row => row.Name).ToHashSet(StringComparer.Ordinal);
            var physics = Locate(files, uid, "hd2phys");
            if (physics is not null && !Ias2Binding.PhysicsDrivesBones(pack.Read(physics), names)) physics = null;
            var pose = Locate(files, uid, "hd2pose");
            if (pose is not null && !Ias2Binding.PoseDrivesBones(pack.Read(pose), pack.Rigs, names)) pose = null;
            if (physics is null && pose is null) continue;
            result.Add(new Ias2BindingSource(uid, privateId, rows, physics, pose));
        }
        return result;
    }

    /// <summary>该部件所在归档拥有的成员；隐式骨骼包没有归属信息时退回全量成员。</summary>
    private static IReadOnlySet<string> Members(Ias2RigPack pack, IEnumerable<string>? archives)
    {
        foreach (var archive in (archives ?? []).Order(StringComparer.Ordinal))
            if (pack.Owned.TryGetValue(archive, out var owned)) return owned;
        return pack.Names.ToHashSet(StringComparer.Ordinal);
    }

    private static string? Locate(IReadOnlySet<string> files, string uid, string extension)
    {
        var exact = files.Where(name => name.EndsWith("." + uid + "." + extension, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (exact.Count == 0)
            exact = files.Where(name => name.EndsWith(".canonical." + extension, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 1)
            throw new InvalidDataException($"{uid} 有多个候选 {extension}：" + string.Join(", ", exact.Order(StringComparer.Ordinal)));
        return exact.Count == 1 ? exact[0] : null;
    }

    /// <summary>上游 cover()：骨骼包自带的 icon.png 转成 F4 封面；失败只记备注，不阻断转换。</summary>
    private static Ias2CoverTexture? BuildCover(Ias2RigPack pack, List<string> notes)
    {
        var member = Ias2Cover.Names.FirstOrDefault(pack.Contains)
                     ?? pack.Names.FirstOrDefault(name =>
                         Ias2Cover.Names.Contains(name, StringComparer.OrdinalIgnoreCase));
        if (member is null) return null;
        try
        {
            return Ias2Cover.Build(member, pack.Read(member));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            notes.Add($"封面 {member} 无法转换为 F4 贴图，已跳过：{error.Message}");
            return null;
        }
    }

    /// <summary>
    /// 上游 compile_models：按私有 Unit 逐个编译物理链与衣物姿态，产出
    /// <c>mods/lc/ias_patch_physics/profiles/v1/&lt;unit&gt;</c> 模块。
    /// </summary>
    private static IReadOnlyList<Ias2CompiledProfile> CompileProfiles(Ias2RigPack pack,
        IReadOnlyList<Ias2BindingSource> sources, IReadOnlyDictionary<(ulong Type, ulong Id), IasResource> records,
        CancellationToken token)
    {
        var compiled = new List<Ias2CompiledProfile>();
        foreach (var item in sources)
        {
            token.ThrowIfCancellationRequested();
            var physics = item.Physics is null ? null : Ias2Physics.Parse(pack.Read(item.Physics));
            var rules = item.Pose is null
                ? new Dictionary<string, Ias2PoseRule>(StringComparer.Ordinal)
                : Ias2PoseRules.Read(pack.Read(item.Pose), pack.Rigs);
            var sourceRows = physics is not null && pack.Rigs.TryGetValue(physics.UnitId, out var table) ? table : null;
            var unit = records[(UnitType, ulong.Parse(item.PrivateId, System.Globalization.NumberStyles.HexNumber))].Toc;
            var profile = Ias2ProfileCompiler.Compile(item.PrivateId, unit, item.Rows, physics,
                rules.Count == 0 ? null : rules, sourceRows);
            if (profile is not null) compiled.Add(profile);
        }
        return compiled;
    }

    /// <summary>成品里的一套配色选项：规划、已打包的分支与清单要写的图片路径。</summary>

    /// <summary>
    /// 上游 <c>armor_groups</c> + <c>MaterialPatches.read_group</c>：装备归档里同一目录下的多个
    /// Patch 槽位是同一套模型的互斥选项，Unit 行按槽位合并成一个版本——只允许"纯材质覆盖"的差异，
    /// 其余情况才报冲突。材质与贴图按槽位分别成为独立成员，跨归档出现不同内容才算真冲突。
    /// </summary>
    /// <param name="allowLayered">
    /// 调用方已按模组清单切分出「同一选项内共存」的目录集合（配色规划），此时不同目录是同一套外观的
    /// 叠加层而非互斥分支，按扫描顺序合并即可。
    /// </param>
    private static void Collect(Ias2Source source, IReadOnlySet<string> arcs, Dictionary<string, IasResource> units,
        Dictionary<string, IasResource> packages, Dictionary<(ulong Type, ulong Id), IasResource> records,
        List<MaterialSource> sources, Dictionary<string, HashSet<string>> locations,
        Dictionary<(ulong Type, ulong Id), List<MaterialSource>> origins, HashSet<(ulong Type, ulong Id)> common,
        List<string> notes, CancellationToken token, bool allowLayered = false)
    {
        foreach (var bucket in source.Groups.GroupBy(group => group.Archive).OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var groups = bucket.OrderBy(group => group.Slot).ToList();
            var armor = arcs.Contains(bucket.Key);
            var directories = groups.Select(group => Path.GetDirectoryName(group.MainName) ?? string.Empty)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count();
            // 同一目录下的多个槽位是同一份模型的叠加（游戏按槽位顺序加载，高槽位覆盖低槽位）；
            // 分散在不同目录时，已按清单切分的共存集合仍视为叠加，没有清单信息才算互斥外观选项。
            var merge = armor && groups.Count > 1 && (allowLayered || directories == 1);
            var merged = new Dictionary<(ulong Type, ulong Id), (IasResource Resource, int Slot, string Name)>();
            var overridden = 0;
            foreach (var group in groups)
            {
                token.ThrowIfCancellationRequested();
                // 独立渲染配置：整份三件套原样拷贝到成品，不进任何依赖表。必须在资源类型校验之前判定，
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
                        if (!armor)
                        {
                            if (!string.Equals(bucket.Key, Ias2Identify.MainArchive, StringComparison.Ordinal))
                                throw new InvalidDataException("IAS 与模型包包含不同装备，额外模型归档：" + bucket.Key);
                            Put(records, key, resource);
                            common.Add(key);
                            continue;
                        }
                        if (!merge)
                        {
                            if (groups.Count > 1)
                                throw new InvalidDataException(
                                    $"模型部件 {key.Id:x16} 在 {groups[0].MainName} 等 {groups.Count} 个槽位里有多份不同版本，" +
                                    "请只选择其中一个外观选项后转换。");
                            RegisterUnit(units, locations, group.Archive, key, resource);
                            continue;
                        }
                        if (merged.TryGetValue(key, out var prior) && !Same(prior.Resource, resource))
                        {
                            if (prior.Slot >= group.Slot) continue;
                            if (!Ias2MaterialPatches.IsMaterialOverlay(prior.Resource, resource,
                                    materials.Keys.Where(item => item.Type == MaterialType).Select(item => item.Id).ToHashSet()))
                                overridden++;
                        }
                        merged[key] = (resource, group.Slot, group.MainName);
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
                    // 上游把作者自带的 bones 资源原样带进补丁并登记依赖；私有骨骼另外生成。
                    kept[key] = resource;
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
                }
                foreach (var (key, resource) in kept)
                {
                    Put(records, key, resource);
                    if (!armor) common.Add(key);
                }
            }
            foreach (var (key, item) in merged)
                RegisterUnit(units, locations, bucket.Key, key, item.Resource);
            if (overridden > 0)
                notes.Add($"{bucket.Key} 有 {overridden} 个部件在多个补丁槽位里存在不同版本，" +
                          "已按游戏加载顺序取最高槽位的版本。");
        }

        static ulong Parse(string archive) => ulong.Parse(archive, System.Globalization.NumberStyles.HexNumber);
    }

    private static void RegisterUnit(Dictionary<string, IasResource> units,
        Dictionary<string, HashSet<string>> locations, string archive, (ulong Type, ulong Id) key, IasResource resource)
    {
        var uid = $"{key.Id:x16}";
        if (units.TryGetValue(uid, out var existing) && !Same(existing, resource))
            throw new InvalidDataException("模型包含相互冲突的资源或多套互斥选项：" + uid);
        units[uid] = resource;
        if (!locations.TryGetValue(uid, out var set)) locations[uid] = set = new HashSet<string>(StringComparer.Ordinal);
        set.Add(archive);
    }

    private sealed record MaterialSource(Ias2Group Group, IReadOnlyDictionary<(ulong, ulong), IasResource> Materials,
        IReadOnlySet<(ulong, ulong)> ModelKeys);

    private sealed record Layout(string CoreStem, Dictionary<string, Dictionary<string, string>> Members,
        IReadOnlyList<MaterialSource> Protected);

    private static Layout PlanLayout(Ias2Source source, IReadOnlyList<MaterialSource> sources, IReadOnlySet<string> arcs)
    {
        var protectedSlots = new Dictionary<(string Archive, int Slot), MaterialSource>();
        foreach (var item in sources.OrderBy(item => item.Group.MainName, StringComparer.Ordinal))
        {
            if (item.Materials.Count == 0 && item.ModelKeys.Count > 0) continue;
            var slot = (item.Group.Archive, item.Group.Slot);
            if (protectedSlots.TryGetValue(slot, out var prior) && prior != item)
            {
                var same = prior.Group.Toc.AsSpan().SequenceEqual(item.Group.Toc)
                           && PayloadEquals(prior.Group.Stream, item.Group.Stream)
                           && PayloadEquals(prior.Group.Gpu, item.Group.Gpu);
                if (!same)
                    throw new InvalidDataException(
                        $"展平后 Patch 槽位冲突（{item.Group.Archive} / {item.Group.Slot}）：{prior.Group.MainName} / {item.Group.MainName}");
            }
            protectedSlots[slot] = item;
        }
        var core = FreeStem(Ias2Identify.MainArchive, protectedSlots, boot: true);
        var members = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var item in protectedSlots.Values)
        {
            var extensions = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (extension, path) in new[]
                     {
                         ("", item.Group.MainName), (".stream", item.Group.StreamName),
                         (".gpu_resources", item.Group.GpuName)
                     })
            {
                if (path is null) continue;
                extensions[extension] = "Addon/" + Path.GetFileName(path);
            }
            members[item.Group.MainName] = extensions;
        }
        return new Layout(core, members, protectedSlots.Values.ToList());
    }

    private static string FreeStem(string archive,
        IReadOnlyDictionary<(string Archive, int Slot), MaterialSource> occupied, bool boot = false)
    {
        var holes = 0;
        for (var slot = 0; slot < 4096; slot++)
        {
            var name = $"Addon/{archive}.patch_{slot}";
            if (!occupied.TryGetValue((archive, slot), out var item)) return name;
            if (!boot) continue;
            holes = string.Equals(Path.GetFileName(item.Group.MainName), name["Addon/".Length..],
                StringComparison.OrdinalIgnoreCase) ? 0 : holes + 1;
            if (holes == 64) break;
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
                IasArchive.WriteTo(item.Materials.ToDictionary(pair => pair.Key, pair => pair.Value), toc, gpu, stream, token);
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
        // 上游 layers.write 的收尾：已经写进独立材质 Patch 的资源不再重复塞进主补丁。
        var owned = plan.Protected.SelectMany(item => item.Materials.Keys).ToHashSet();
        var core = owned.Count == 0
            ? records
            : records.Where(pair => !owned.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value);
        IasArchive.WriteTo(core, coreToc, coreGpu, coreStream, token);
        output.Write(plan.CoreStem, coreToc.ToArray(), token);
        output.Write(plan.CoreStem + ".gpu_resources", coreGpu.ToArray(), token);
        output.Write(plan.CoreStem + ".stream", coreStream.ToArray(), token);
        // 配色分支放在 Material/1/N：清单里只有选中的那一项会展开，其余不参与部署。
        Ias2OptionBranches.Write(output, modPath, art, token);
    }

    private static void Verify(string path, bool asZip, Layout plan, ulong luaId, Ias2OptionsArtifact? art,
        CancellationToken token)
    {
        using var output = Ias2Output.Open(path, asZip);
        if (output.Read("manifest.json") is null)
            throw new InvalidDataException("成品缺少 manifest.json。");
        var main = output.Read(plan.CoreStem)
                   ?? throw new InvalidDataException("成品缺少模型主补丁。");
        var rows = IasArchive.ReadRows(main);
        if (!rows.ContainsKey((IasResourceTypes.Lua, luaId)))
            throw new InvalidDataException("成品缺少模型入口 Lua。");
        Ias2OptionBranches.Verify(output, art);
        token.ThrowIfCancellationRequested();
    }

    private static IasValue ManifestValue(string name, Guid guid, string author, IReadOnlySet<string> arcs,
        string? profileRuntime, string? icon, Ias2OptionsArtifact? art)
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
        var minimum = LowestRuntime(arcs, profileRuntime);
        if (minimum is not null)
            entries.Add(("Description", IasValue.Of($"请配合 IAS 2.0 解算前置 {minimum} 或更新版本使用。")));
        return IasValue.Obj(entries.ToArray());
    }

    /// <summary>清单描述用的下限：装备目录与物理/姿态配置取较高者，两者都没有时返回 null。</summary>
    private static string? LowestRuntime(IReadOnlySet<string> archives, string? profileRuntime)
    {
        var catalog = MinimumRuntime(archives);
        if (profileRuntime is null) return catalog;
        if (catalog is null) return profileRuntime;
        return VersionKey(catalog).CompareTo(VersionKey(profileRuntime)) >= 0 ? catalog : profileRuntime;
    }

    /// <summary>成品要求的最低 IAS 版本：装备目录下限与物理/姿态配置下限取较高者。</summary>
    private static string RequiredVersion(IReadOnlySet<string> archives, string? profileRuntime)
    {
        var versions = new List<string>();
        if (MinimumRuntime(archives) is { } catalog) versions.Add(catalog);
        if (profileRuntime is not null) versions.Add(profileRuntime);
        return versions.Count == 0 ? "RC3.7.20" : versions.MaxBy(VersionKey)!;
    }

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

    private static string Digest(IReadOnlyDictionary<string, IasResource> units,
        IReadOnlyDictionary<string, IasResource> packages)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (var (key, value) in units.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.ASCII.GetBytes("unit:" + key + ":"));
            hash.AppendData(value.Toc);
        }
        foreach (var (key, value) in packages.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.ASCII.GetBytes("package:" + key + ":"));
            hash.AppendData(value.Toc);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static IasValue ModelValue(string id, string title,
        IReadOnlyDictionary<string, (string Archive, string Equipment)> equipment, Ias2AppearanceResult appearance,
        string? previewTexture, string author)
    {
        var domains = new List<(string, IasValue)>();
        var shapes = new List<(string, IasValue)>();
        var items = new List<(string, IasValue)>();
        foreach (var (domain, selection) in equipment.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            // 上游 model['domains']：每个装备域的可切换自由部件树，游戏 F4 菜单据此出选项。
            // 此前写死空表，导致 Ias2Appearance 解析出的 free_parts 配置没有进 descriptor。
            domains.Add((domain, PartsValue(appearance.Domains.GetValueOrDefault(domain) ?? [])));
            shapes.Add((domain, IasValue.Obj(Shapes(domain, selection, appearance.Routes))));
            var family = Ias2Catalog.Families.GetValueOrDefault(selection.Archive, selection.Archive);
            var fields = new List<(string, IasValue)>
            {
                ("archive", IasValue.Of(family)),
                ("equipment", IasValue.Of(selection.Equipment))
            };
            if (family != selection.Archive) fields.Add(("sourceArchive", IasValue.Of(selection.Archive)));
            items.Add((domain, IasValue.Obj(fields.ToArray())));
        }
        var entries = new List<(string, IasValue)>
        {
            ("id", IasValue.Of(id)),
            ("name", IasValue.Of(title)),
            ("domains", IasValue.Obj(domains.ToArray())),
            ("shapes", IasValue.Obj(shapes.ToArray())),
            ("equipment", IasValue.Obj(items.ToArray()))
        };
        if (!string.IsNullOrWhiteSpace(author)) entries.Add(("author", IasValue.Of(author)));
        if (previewTexture is not null) entries.Add(("preview_texture", IasValue.Of(previewTexture)));
        return IasValue.Obj(entries.ToArray());
    }

    /// <summary>
    /// 上游 <c>model['domains'][domain]</c>：自由部件数组，每个部件带选项，
    /// 选项的 <c>routes</c> 把原版部件指到私有部件。渲染时键按码点排序，与上游 <c>lua()</c> 一致。
    /// </summary>
    private static IasValue PartsValue(IReadOnlyList<Ias2DomainPart> parts)
    {
        IasValue RoutesObj(IReadOnlyDictionary<string, string> routes)
            => IasValue.Obj(routes
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => (pair.Key, IasValue.Of(pair.Value)))
                .ToArray());

        IasValue OptionObj(Ias2DomainOption option)
            => IasValue.Obj(
                ("id", IasValue.Of(option.Id)),
                ("label", IasValue.Of(option.Label)),
                ("routes", RoutesObj(option.Routes)));

        IasValue PartObj(Ias2DomainPart part)
            => IasValue.Obj(
                ("id", IasValue.Of(part.Id)),
                ("label", IasValue.Of(part.Label)),
                ("default", IasValue.Of(part.Default)),
                ("options", IasValue.Of(part.Options.Select(OptionObj).ToList())));

        return IasValue.Of(parts.Select(PartObj).ToList());
    }

    /// <summary>上游 model_shapes：按选中的装备键取原版配方，只保留有隔离路由的部件。</summary>
    private static (string, IasValue)[] Shapes(string domain,
        (string Archive, string Equipment) selection,
        IReadOnlyDictionary<string, (string Private, string Domain)> routes)
    {
        var shapes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var contract in Ias2Catalog.Contracts)
        {
            if (contract.Archive != selection.Archive) continue;
            foreach (var recipe in contract.Recipes)
            {
                var recipeDomain = recipe.Domain == "helmet" ? "head" : "body";
                if (recipeDomain != domain || recipe.Key != selection.Equipment) continue;
                var keys = recipe.Parts.Select(part => part.Resource).ToList();
                if (keys.Count != keys.Distinct(StringComparer.Ordinal).Count()) continue;
                var selected = keys.Where(key => routes.TryGetValue(key, out var route) && route.Domain == domain).ToList();
                if (selected.Count == 0)
                    throw new InvalidDataException($"原版装备 {selection.Archive}/{selection.Equipment} 的体型 {recipe.Shape} 没有隔离路由。");
                var shape = recipe.Shape.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (shapes.TryGetValue(shape, out var existing) && !existing.SequenceEqual(selected, StringComparer.Ordinal))
                    throw new InvalidDataException($"原版装备 {selection.Archive} 的体型 {shape} 路由不唯一。");
                shapes[shape] = selected;
            }
        }
        if (shapes.Count == 0)
            throw new InvalidDataException($"装备目录缺少所选装备：{selection.Archive}/{selection.Equipment}");
        return shapes.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => (pair.Key, IasValue.Of(pair.Value.Select(IasValue.Of).ToList())))
            .ToArray();
    }

    private static IasValue RoutesValue(IReadOnlyDictionary<string, (string Private, string Domain)> routes)
        => IasValue.Obj(routes.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => (pair.Key, IasValue.Of([IasValue.Of(pair.Value.Private), IasValue.Of(pair.Value.Domain)])))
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

    private static byte[] ReadPayload(IasPayload payload, CancellationToken token)
    {
        using var stream = new MemoryStream();
        payload.WriteTo(stream, token);
        return stream.ToArray();
    }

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
