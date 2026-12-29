using HD2Mimnt.Core.Analysis;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.Resources;

namespace HD2Mimnt.Application.Services;

/// <summary>模组间一条资源引用样例：源模组的资源引用了目标模组提供的资源。</summary>
public sealed record ModResourceReferenceSample(
    ulong SourceTypeId, ulong SourceResourceId, ulong TargetResourceId, ResourceReferenceKind Kind)
{
    public string SourceTypeName => ResourceTypeCatalog.GetDisplayName(SourceTypeId);
    public string Description => $"{SourceTypeName} 0x{SourceResourceId:X16} → 0x{TargetResourceId:X16}";
}

/// <summary>模组间关系的判定来源。</summary>
public enum ModRelationshipKind
{
    /// <summary>直接资源引用：模型 → 材质、Lua 模块 → 引导包/模块。</summary>
    ResourceReference = 0,
    /// <summary>共享渲染前置：HD2CL/自定义材质模型按配置生效的全局渲染配置推定。</summary>
    SharedRenderConfig = 1,
    /// <summary>加载器：模型或组件依赖对应运行时的引导包/核心。</summary>
    Loader = 2,
    /// <summary>二选一加载器：同时支持 IAS 2.0 与 HD2CL 的模型任选其一。</summary>
    LoaderChoice = 3
}

/// <summary>二选一加载器候选：加载器模组及其角色（HD2CL / IAS）。</summary>
public sealed record ModLoaderOption(Guid ModId, string ModName, string Role);

/// <summary>二选一加载器关系：模型同时支持 IAS 2.0 与 HD2CL 时，安装任一加载器即可。</summary>
public sealed record ModLoaderChoice(IReadOnlyList<ModLoaderOption> Options);

/// <summary>本模组与另一个模组之间的引用关系（按目标模组聚合）。</summary>
public sealed record ModRelationship(
    Guid TargetModId, string TargetModName, int ResourceCount, IReadOnlyList<ModResourceReferenceSample> Samples,
    ModRelationshipKind Kind = ModRelationshipKind.ResourceReference);

/// <summary>单个模组的资源引用关系分析结果。</summary>
public sealed class ModRelationshipReport
{
    public Guid ModId { get; init; }
    /// <summary>本模组引用了这些模组提供的资源。</summary>
    public IReadOnlyList<ModRelationship> DependsOn { get; init; } = [];
    /// <summary>这些模组引用了本模组提供的资源。</summary>
    public IReadOnlyList<ModRelationship> DependedBy { get; init; } = [];
    public int ScannedModCount { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    /// <summary>同时支持 IAS 2.0 与 HD2CL 的模型：加载器二选一。</summary>
    public IReadOnlyList<ModLoaderChoice> LoaderChoices { get; init; } = [];
    public bool IsEmpty => DependsOn.Count == 0 && DependedBy.Count == 0 && LoaderChoices.Count == 0;
}

/// <summary>
/// 更深层的资源引用关系分析：收集配置或全库模组的补丁资源，读取资源主数据解析引用边，
/// 只把明确的依赖来源（Unit → 材质、Lua require 模块）聚合为模组依赖。
/// 运行时（加载器）与模型格式依据资源提供与格式声明判定，不按模组名称猜测：
/// 提供 IAS 注册表模块（mods/lc/ias_appearance/registry）的模组是 IAS 运行时，
/// 提供 HD2CL 运行时模块或 HD2CL 引导模块的模组是 HD2CL 运行时；
/// HD2CL 模型（HD2CL_MODEL_V1）需要 HD2CL 运行时，IAS 2.0 / HD2IAS 组件需要 IAS 运行时，
/// 两者都支持时二选一。Lua require 的模块若由源模组自身内嵌实现（加载器兼容层），不计为外部依赖。
/// 共享渲染前置按内容推定：HD2CL 模型或全部材质为无父模板自定义材质的模型需要全局 render_config；
/// 纯 render_config 覆盖模组是提供者，配置范围取生效者，库范围列出全部提供者。
/// 只读补丁文件，不修改模组；补丁引用结果按文件戳与候选资源集合缓存。
/// </summary>
public sealed class ModResourceRelationshipService
{
    private const int MaxReferenceCacheEntries = 4096;
    private const int MaxSamplesPerRelationship = 3;
    private const int MaxWarnings = 20;

    private readonly IModRepository _modRepository;
    private readonly IProfileRepository _profileRepository;
    private readonly SettingsService? _settingsService;
    private readonly ModContentIndexService? _indexService;
    private readonly PatchResourceIndexCache _indexCache = new();
    private readonly Dictionary<string, CachedReferences> _referenceCache = new(StringComparer.Ordinal);
    private readonly object _cacheGate = new();

    private static readonly ulong IasRegistryModuleId = BslModDetector.ResourceHash("mods/lc/ias_appearance/registry");
    private static readonly ulong Hd2ClProfilesModuleId = BslModDetector.ResourceHash("mods/hd2qm/runtime/ias/profiles");

    private sealed record ScannedResource(ulong TypeId, ulong ResourceId, string PatchPath, ulong DataOffset, uint DataSize);
    private readonly record struct ModFeatures(
        bool IsHd2ClModel, bool IsHd2ClRuntime, bool IsIasRuntime, bool SupportsIas, bool HasHd2IasComponent);

    private sealed class ModSource(Mod mod, int order, IReadOnlyList<ScannedResource> resources, ModFeatures features,
        bool hasUnits, bool hasMaterials, bool allMaterialsCustom, bool providesRenderConfig)
    {
        public Mod Mod { get; } = mod;
        public int Order { get; } = order;
        public IReadOnlyList<ScannedResource> Resources { get; } = resources;
        public ModFeatures Features { get; } = features;
        public bool HasUnits { get; } = hasUnits;
        public bool HasMaterials { get; } = hasMaterials;
        public bool AllMaterialsCustom { get; } = allMaterialsCustom;
        public bool ProvidesRenderConfig { get; } = providesRenderConfig;
        public HashSet<string> BundledModules { get; } = new(StringComparer.Ordinal);
    }

    private sealed record CachedReferences(long Length, DateTime ModifiedUtc, string CandidateFingerprint,
        IReadOnlyList<ResourceReferenceEdge> References, IReadOnlyList<string> BundledModules);

    private sealed class RelationshipBuilder
    {
        public HashSet<ulong> Targets { get; } = [];
        public List<ModResourceReferenceSample> Samples { get; } = [];
        public ModRelationshipKind Kind { get; set; } = ModRelationshipKind.ResourceReference;
        public bool HasLuaReference { get; set; }
    }

    public ModResourceRelationshipService(IModRepository modRepository, IProfileRepository profileRepository,
        SettingsService? settingsService = null, ModContentIndexService? indexService = null)
    {
        _modRepository = modRepository;
        _profileRepository = profileRepository;
        _settingsService = settingsService;
        _indexService = indexService;
    }

    /// <summary>模组文件被导入、更新、修复或删除后调用，清空补丁引用缓存并标记统一索引重检。</summary>
    public void Invalidate()
    {
        lock (_cacheGate) _referenceCache.Clear();
        if (_settingsService?.IsResourceRelationshipsEnabled == true) _indexService?.Invalidate();
    }

    /// <summary>
    /// 分析单个模组与其它模组之间的资源引用关系。<paramref name="profileId"/> 非空且目标模组在该配置中启用时，
    /// 按配置启用成员和部署顺序解析（多个提供者取最终生效者）；否则按全库模组解析（列出所有提供者）。
    /// </summary>
    public async Task<ModRelationshipReport> AnalyzeAsync(Guid modId, Guid? profileId = null,
        CancellationToken cancellationToken = default)
    {
        var (scope, useEffectiveProvider) = await ResolveScopeAsync(modId, profileId, cancellationToken);
        var index = _settingsService?.IsResourceRelationshipsEnabled == true ? _indexService : null;
        return await Task.Run(
            () => AnalyzeCoreAsync(modId, scope, useEffectiveProvider, index, cancellationToken), cancellationToken);
    }

    private async Task<(List<(Mod Mod, string? OptionsJson, int Order)> Scope, bool UseEffectiveProvider)>
        ResolveScopeAsync(Guid modId, Guid? profileId, CancellationToken cancellationToken)
    {
        if (profileId is { } id)
        {
            var profile = await _profileRepository.GetByIdAsync(id, cancellationToken);
            if (profile != null)
            {
                var modsById = (await _modRepository.GetByIdsAsync(profile.Mods.Select(item => item.ModId), cancellationToken))
                    .ToDictionary(mod => mod.Id);
                foreach (var mod in modsById.Values)
                    await BslProfilePolicy.EnsureDetectedAsync(mod, _modRepository, cancellationToken);
                var savedDirection = _settingsService == null ? DeploymentOrder.TopToBottom.ToString()
                    : await _settingsService.GetSettingAsync(SettingKeys.DefaultDeploymentOrder, DeploymentOrder.TopToBottom.ToString());
                var sequence = BslProfilePolicy.DeploymentSequence(profile, modsById,
                    savedDirection == DeploymentOrder.BottomToTop.ToString() ? DeploymentOrder.BottomToTop : DeploymentOrder.TopToBottom,
                    _settingsService?.IsLoaderOrderLocked() ?? false);
                if (sequence.Any(item => item.ModId == modId))
                {
                    var scope = new List<(Mod, string?, int)>(sequence.Count);
                    for (var position = 0; position < sequence.Count; position++)
                        if (modsById.TryGetValue(sequence[position].ModId, out var mod))
                            scope.Add((mod, sequence[position].OptionsJson, position));
                    return (scope, true);
                }
            }
        }

        var all = await _modRepository.GetAllAsync(cancellationToken);
        var libraryScope = new List<(Mod, string?, int)>();
        var order = 0;
        foreach (var mod in all.OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase).ThenBy(mod => mod.Id))
            libraryScope.Add((mod, null, order++));
        return (libraryScope, false);
    }

    private async Task<ModRelationshipReport> AnalyzeCoreAsync(Guid modId,
        IReadOnlyList<(Mod Mod, string? OptionsJson, int Order)> scope, bool useEffectiveProvider,
        ModContentIndexService? index, CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        void Warn(string message)
        {
            if (warnings.Count < MaxWarnings) warnings.Add(message);
        }

        var sources = new List<ModSource>();
        var providersByResource = new Dictionary<ulong, List<(Guid ModId, int Order)>>();
        foreach (var (mod, optionsJson, order) in scope)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(mod.Path))
            {
                Warn($"{mod.Name}：模组目录不可访问");
                continue;
            }

            List<PatchDeploymentPlanner.FileEntry> files;
            try
            {
                // HD2IAS 组件包没有根 manifest，部署选项来自管理器生成的 .hd2mimnt-options.json；
                // 未回填清单的库条目直接按该文件构建清单，才能扫描 components/* 下的补丁。
                var manifest = mod.Manifest ?? BuildManifestFromOptions(mod, cancellationToken);
                var selection = ProfileModOptionResolver.ResolveDeployPlan(manifest,
                    ProfileModOptionResolver.ResolveEffective(manifest, optionsJson));
                if (selection.Scope == OptionDeployScope.InvalidSelection)
                    throw new InvalidDataException("模组选项无效");
                files = PatchDeploymentPlanner.BuildFiles(
                    PatchDeploymentPlanner.CollectSelectedFiles(mod, optionsJson, cancellationToken, manifest),
                    new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Warn($"{mod.Name}：{ex.Message}");
                continue;
            }

            var resources = new List<ScannedResource>();
            var materialParents = new Dictionary<ulong, ulong>();
            foreach (var file in files.Where(file => file.SourcePath != null
                         && PatchDeploymentPlanner.TryParseTarget(file.FileName, out _, out _, out var suffix) && suffix.Length == 0))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    IReadOnlyList<PatchResourceEntry> entries;
                    if (index is not null)
                    {
                        var relative = Path.GetRelativePath(mod.Path, file.SourcePath!)
                            .Replace('\\', '/').ToLowerInvariant();
                        entries = (await index.ReadPatchResourcesAsync(
                            mod.Id, relative, file.SourcePath!, cancellationToken)).Entries;
                    }
                    else
                    {
                        entries = _indexCache.Read(file.SourcePath!, cancellationToken, out _);
                    }
                    foreach (var entry in entries)
                        resources.Add(new ScannedResource(entry.TypeId, entry.ResourceId, file.SourcePath!,
                            entry.DataOffset, entry.DataSize));
                    var materialEntries = entries.Where(entry => entry.TypeId == ResourceReferenceScanner.MaterialTypeId)
                        .Select(entry => new PatchResourceEntry(entry.ResourceId, entry.TypeId, entry.DataSize, 0, 0, null)
                        {
                            DataOffset = entry.DataOffset
                        }).ToArray();
                    if (materialEntries.Length > 0)
                    {
                        foreach (var pair in ResourceReferenceScanner.ReadMaterialParentIds(
                                     file.SourcePath!, materialEntries, cancellationToken))
                            materialParents[pair.Key] = pair.Value;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    Warn($"{mod.Name} · {Path.GetFileName(file.SourcePath!)}：{ex.Message}");
                }
            }
            if (resources.Count == 0) continue;

            var hasUnits = resources.Any(resource => resource.TypeId == ResourceReferenceScanner.UnitTypeId);
            var hasMaterials = resources.Any(resource => resource.TypeId == ResourceReferenceScanner.MaterialTypeId);
            // 父材质 ID 0 表示材质不继承任何原版着色器模板，属于自定义材质；这类模型按自定义渲染通道处理。
            var allMaterialsCustom = hasMaterials && materialParents.Count > 0
                && materialParents.Values.All(parent => parent == 0);
            var providesRenderConfig = resources.Any(resource => resource.TypeId == ResourceReferenceScanner.RenderConfigTypeId);
            var source = new ModSource(mod, order, resources, ReadFeatures(mod, resources, Warn, cancellationToken),
                hasUnits, hasMaterials, allMaterialsCustom, providesRenderConfig);
            sources.Add(source);
            foreach (var resource in resources)
            {
                if (!providersByResource.TryGetValue(resource.ResourceId, out var providers))
                    providersByResource[resource.ResourceId] = providers = [];
                if (!providers.Any(provider => provider.ModId == mod.Id))
                    providers.Add((mod.Id, order));
            }
        }

        if (providersByResource.Count == 0)
            return new ModRelationshipReport { ModId = modId, ScannedModCount = 0, Warnings = warnings };

        // Lua 模块名哈希只应匹配 Lua 类型资源（模块名 → Lua 脚本 ID）；若匹配到动画/材质等
        // 资源 ID（例如动画名恰好与共享前置脚本里的名称同哈希），会把覆盖原版资源的模组误判为依赖。
        var luaIds = sources.SelectMany(source => source.Resources)
            .Where(resource => resource.TypeId == ResourceReferenceScanner.LuaTypeId)
            .Select(resource => resource.ResourceId)
            .Distinct()
            .ToArray();
        var matcher = new ResourceIdMatcher(luaIds);
        var fingerprint = ComputeCandidateFingerprint(luaIds);
        var collected = new List<(ModSource Source, ResourceReferenceEdge Reference)>();
        var materialRefSources = new Dictionary<ulong, HashSet<Guid>>();
        var iasLuaReferenced = new HashSet<Guid>();
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var patch in source.Resources.GroupBy(resource => resource.PatchPath, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyList<ResourceReferenceEdge> references;
                try
                {
                    references = GetReferences(patch.Key, patch.ToArray(), matcher, fingerprint,
                        source.BundledModules, cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    Warn($"{source.Mod.Name} · {Path.GetFileName(patch.Key)}：{ex.Message}");
                    continue;
                }
                foreach (var reference in references)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // 只有 Unit → 材质与 Lua 引用能表达真实依赖；材质→贴图和通用 ID 扫描会被
                    // 多个模组覆盖同一原版贴图/资源时误判为依赖。
                    if (reference.Kind is not (ResourceReferenceKind.Material or ResourceReferenceKind.Lua)) continue;
                    // require 的模块由源模组自身内嵌实现（如加载器兼容层）时不是外部依赖。
                    if (reference.Kind == ResourceReferenceKind.Lua
                        && reference.LuaModule is { } module && source.BundledModules.Contains(module)) continue;
                    if (reference.Kind == ResourceReferenceKind.Lua
                        && reference.TargetResourceId == IasRegistryModuleId) iasLuaReferenced.Add(source.Mod.Id);
                    if (reference.Kind == ResourceReferenceKind.Material)
                    {
                        if (!materialRefSources.TryGetValue(reference.TargetResourceId, out var refSources))
                            materialRefSources[reference.TargetResourceId] = refSources = [];
                        refSources.Add(source.Mod.Id);
                    }
                    collected.Add((source, reference));
                }
            }
        }

        // 提供者聚合：一个模组的材质被多个不同源模组引用时，它是共享原版材质覆盖者/全局前置
        // （如隐藏护甲、通用材质包），不是某个模型的专属材质包依赖。
        var providerMaterialSources = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var (source, reference) in collected)
        {
            if (reference.Kind != ResourceReferenceKind.Material) continue;
            if (!providersByResource.TryGetValue(reference.TargetResourceId, out var providers)) continue;
            foreach (var provider in providers)
            {
                if (provider.ModId == source.Mod.Id) continue;
                if (!providerMaterialSources.TryGetValue(provider.ModId, out var sourceSet))
                    providerMaterialSources[provider.ModId] = sourceSet = [];
                sourceSet.Add(source.Mod.Id);
            }
        }

        var links = new Dictionary<Guid, Dictionary<Guid, RelationshipBuilder>>();
        foreach (var (source, reference) in collected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 被多个不同模组的 Unit 共同引用的材质属于原版共享材质，被任意模组覆盖都不代表依赖。
            if (reference.Kind == ResourceReferenceKind.Material
                && materialRefSources.TryGetValue(reference.TargetResourceId, out var refSources)
                && refSources.Count > 1) continue;
            if (!providersByResource.TryGetValue(reference.TargetResourceId, out var providers)) continue;
            // 源模组自身也提供目标资源时属于自引用/覆盖关系，不算跨模组依赖。
            if (providers.Any(provider => provider.ModId == source.Mod.Id)) continue;
            if (useEffectiveProvider)
            {
                var effective = providers[0];
                foreach (var provider in providers)
                    if (provider.Order > effective.Order) effective = provider;
                if (reference.Kind == ResourceReferenceKind.Material
                    && providerMaterialSources.TryGetValue(effective.ModId, out var sourceSet)
                    && sourceSet.Count > 1) continue;
                AddLink(links, source.Mod.Id, effective.ModId, reference);
            }
            else
            {
                foreach (var provider in providers)
                {
                    if (reference.Kind == ResourceReferenceKind.Material
                        && providerMaterialSources.TryGetValue(provider.ModId, out var sourceSet)
                        && sourceSet.Count > 1) continue;
                    AddLink(links, source.Mod.Id, provider.ModId, reference);
                }
            }
        }

        // 运行时/加载器：按提供的运行时模块识别提供者，按模型格式/组件类型识别消费者。
        // HD2CL 模型（HD2CL_MODEL_V1）需要 HD2CL 运行时；IAS 2.0 格式（hd2_dual_formats.ias2、
        // HD2-Addon 脚本）与 HD2IAS 组件需要 IAS 运行时；两者都支持时二选一。
        var hd2ClProviders = sources.Where(source => source.Features.IsHd2ClRuntime).OrderBy(source => source.Order).ToArray();
        var iasProviders = sources.Where(source => source.Features.IsIasRuntime).OrderBy(source => source.Order).ToArray();
        var loaderChoices = new List<ModLoaderChoice>();
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source.Features.IsHd2ClRuntime || source.Features.IsIasRuntime) continue;
            var needsHd2Cl = source.Features.IsHd2ClModel;
            var needsIas = source.Features.SupportsIas || source.Features.HasHd2IasComponent
                || iasLuaReferenced.Contains(source.Mod.Id);
            if (!needsHd2Cl && !needsIas) continue;

            var options = new List<(ModSource Mod, string Role)>();
            void AddRole(ModSource[] providers, string role)
            {
                var candidates = providers.Where(provider => provider.Mod.Id != source.Mod.Id).ToArray();
                if (candidates.Length == 0) return;
                if (useEffectiveProvider) options.Add((candidates[^1], role));
                else foreach (var candidate in candidates) options.Add((candidate, role));
            }
            if (needsHd2Cl) AddRole(hd2ClProviders, "HD2CL");
            if (needsIas) AddRole(iasProviders, "IAS");
            if (options.Count == 0) continue;

            if (!links.TryGetValue(source.Mod.Id, out var sourceTargets))
                links[source.Mod.Id] = sourceTargets = [];
            // 加载器依赖由本逻辑统一表达：移除指向候选加载器的普通 Lua 依赖，避免同时显示普通依赖与二选一。
            foreach (var option in options) sourceTargets.Remove(option.Mod.Mod.Id);
            var sampleSource = source.Resources.FirstOrDefault(resource => resource.TypeId == ResourceReferenceScanner.UnitTypeId)
                ?? source.Resources.FirstOrDefault(resource => resource.TypeId == ResourceReferenceScanner.LuaTypeId);
            if (sampleSource is null) continue;
            if (options.Count >= 2)
            {
                // 二选一组只挂在当前分析的模型自身；其他模组的二选一关系通过 LoaderChoice 链接体现在被依赖列表。
                if (source.Mod.Id == modId)
                    loaderChoices.Add(new ModLoaderChoice(options
                        .Select(option => new ModLoaderOption(option.Mod.Mod.Id, option.Mod.Mod.Name, option.Role)).ToArray()));
                foreach (var option in options)
                {
                    if (!sourceTargets.TryGetValue(option.Mod.Mod.Id, out var builder))
                        sourceTargets[option.Mod.Mod.Id] = builder = new RelationshipBuilder { Kind = ModRelationshipKind.LoaderChoice };
                    var targetId = LoaderTargetResourceId(option.Mod, option.Role);
                    builder.Targets.Add(targetId);
                    if (builder.Samples.Count < MaxSamplesPerRelationship)
                        builder.Samples.Add(new ModResourceReferenceSample(sampleSource.TypeId, sampleSource.ResourceId, targetId,
                            ResourceReferenceKind.Embedded));
                }
            }
            else
            {
                var option = options[0];
                if (!sourceTargets.TryGetValue(option.Mod.Mod.Id, out var builder))
                    sourceTargets[option.Mod.Mod.Id] = builder = new RelationshipBuilder { Kind = ModRelationshipKind.Loader };
                var targetId = LoaderTargetResourceId(option.Mod, option.Role);
                builder.Targets.Add(targetId);
                if (builder.Samples.Count < MaxSamplesPerRelationship)
                    builder.Samples.Add(new ModResourceReferenceSample(sampleSource.TypeId, sampleSource.ResourceId, targetId,
                        ResourceReferenceKind.Embedded));
            }
        }

        // 共享渲染前置：HD2CL 模型或全部材质为无父模板自定义材质的模型需要全局 render_config；
        // 纯 render_config 覆盖模组是提供者。配置范围取部署顺序最后者，库范围列出全部提供者。
        // 运行时提供者本身不依赖渲染前置；HD2IAS 组件模组（原生绑定）不推定着色器前置。
        var pureRenderConfigProviders = sources
            .Where(source => source.ProvidesRenderConfig && !source.HasUnits && !source.HasMaterials)
            .OrderBy(source => source.Order)
            .ToArray();
        var renderConfigTargets = new List<ModSource>();
        if (useEffectiveProvider)
        {
            if (pureRenderConfigProviders.Length > 0) renderConfigTargets.Add(pureRenderConfigProviders[^1]);
        }
        else
        {
            renderConfigTargets.AddRange(pureRenderConfigProviders);
        }
        if (renderConfigTargets.Count > 0)
        {
            foreach (var source in sources)
            {
                if (source.Features.IsHd2ClRuntime || source.Features.IsIasRuntime) continue;
                if (source.ProvidesRenderConfig) continue;
                var requiresRenderConfig = source.Features.IsHd2ClModel
                    || (source.HasUnits && source.AllMaterialsCustom && !source.Features.HasHd2IasComponent);
                if (!requiresRenderConfig) continue;
                var unit = source.Resources.FirstOrDefault(resource => resource.TypeId == ResourceReferenceScanner.UnitTypeId);
                if (unit is null) continue;
                foreach (var provider in renderConfigTargets)
                {
                    if (provider.Mod.Id == source.Mod.Id) continue;
                    if (!links.TryGetValue(source.Mod.Id, out var targets)) links[source.Mod.Id] = targets = [];
                    if (!targets.TryGetValue(provider.Mod.Id, out var builder))
                        targets[provider.Mod.Id] = builder = new RelationshipBuilder { Kind = ModRelationshipKind.SharedRenderConfig };
                    var renderConfig = provider.Resources.First(resource => resource.TypeId == ResourceReferenceScanner.RenderConfigTypeId);
                    builder.Targets.Add(renderConfig.ResourceId);
                    if (builder.Samples.Count < MaxSamplesPerRelationship)
                        builder.Samples.Add(new ModResourceReferenceSample(unit.TypeId, unit.ResourceId,
                            renderConfig.ResourceId, ResourceReferenceKind.Embedded));
                }
            }
        }

        var names = scope.ToDictionary(item => item.Mod.Id, item => item.Mod.Name);
        string NameOf(Guid id) => names.TryGetValue(id, out var name) ? name : id.ToString();

        ModRelationship[] BuildFrom(Guid from) => links.TryGetValue(from, out var targets)
            ? targets.Where(pair => pair.Value.Kind != ModRelationshipKind.LoaderChoice)
                .Select(pair => new ModRelationship(pair.Key, NameOf(pair.Key), pair.Value.Targets.Count,
                    pair.Value.Samples.Take(MaxSamplesPerRelationship).ToArray(), pair.Value.Kind))
                .OrderBy(link => link.Kind)
                .ThenByDescending(link => link.ResourceCount)
                .ThenBy(link => link.TargetModName, StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [];

        var dependedBy = links.Where(pair => pair.Key != modId && pair.Value.ContainsKey(modId))
            .Select(pair =>
            {
                var builder = pair.Value[modId];
                return new ModRelationship(pair.Key, NameOf(pair.Key), builder.Targets.Count,
                    builder.Samples.Take(MaxSamplesPerRelationship).ToArray(), builder.Kind);
            })
            .OrderBy(link => link.Kind)
            .ThenByDescending(link => link.ResourceCount)
            .ThenBy(link => link.TargetModName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new ModRelationshipReport
        {
            ModId = modId,
            DependsOn = BuildFrom(modId),
            DependedBy = dependedBy,
            LoaderChoices = loaderChoices,
            ScannedModCount = sources.Count,
            Warnings = warnings
        };
    }

    private static ModManifest? BuildManifestFromOptions(Mod mod, CancellationToken cancellationToken)
    {
        var options = Hd2IrIntegrationService.ReadOptionsAsync(mod, cancellationToken).GetAwaiter().GetResult();
        if (options == null) return null;
        return new ModManifest
        {
            Name = mod.Name, Version = options.Version ?? mod.Version,
            Description = options.Description ?? mod.Description, Author = options.Author ?? mod.Author,
            ManifestVersion = ManifestVersion.V1, IconPath = options.IconPath,
            Options = options.Options, OptionGroups = options.OptionGroups
        };
    }

    private static void AddLink(Dictionary<Guid, Dictionary<Guid, RelationshipBuilder>> links,
        Guid sourceModId, Guid targetModId, ResourceReferenceEdge reference)
    {
        if (sourceModId == targetModId) return;
        if (!links.TryGetValue(sourceModId, out var targets))
            links[sourceModId] = targets = [];
        if (!targets.TryGetValue(targetModId, out var builder))
            targets[targetModId] = builder = new RelationshipBuilder();
        if (reference.Kind == ResourceReferenceKind.Lua) builder.HasLuaReference = true;
        builder.Targets.Add(reference.TargetResourceId);
        if (builder.Samples.Count < MaxSamplesPerRelationship)
            builder.Samples.Add(new ModResourceReferenceSample(
                reference.SourceTypeId, reference.SourceResourceId, reference.TargetResourceId, reference.Kind));
    }

    private IReadOnlyList<ResourceReferenceEdge> GetReferences(string patchPath, IReadOnlyList<ScannedResource> resources,
        ResourceIdMatcher matcher, string fingerprint, ISet<string> bundledModules, CancellationToken cancellationToken)
    {
        var info = new FileInfo(patchPath);
        if (!info.Exists) throw new FileNotFoundException("补丁文件不存在", patchPath);
        lock (_cacheGate)
        {
            if (_referenceCache.TryGetValue(patchPath, out var cached)
                && cached.Length == info.Length && cached.ModifiedUtc == info.LastWriteTimeUtc
                && cached.CandidateFingerprint == fingerprint)
            {
                foreach (var module in cached.BundledModules) bundledModules.Add(module);
                return cached.References;
            }
        }

        var entries = resources.Select(resource => new PatchResourceEntry(
            resource.ResourceId, resource.TypeId, resource.DataSize, 0, 0, null)
        {
            DataOffset = resource.DataOffset
        }).ToArray();
        var patchBundled = new HashSet<string>(StringComparer.Ordinal);
        var references = ResourceReferenceScanner.ScanPatchFile(patchPath, entries, matcher, patchBundled, cancellationToken);
        foreach (var module in patchBundled) bundledModules.Add(module);
        var bundledList = patchBundled.ToArray();
        lock (_cacheGate)
        {
            if (_referenceCache.Count >= MaxReferenceCacheEntries) _referenceCache.Clear();
            _referenceCache[patchPath] = new(info.Length, info.LastWriteTimeUtc, fingerprint, references, bundledList);
        }
        return references;
    }

    private static ulong LoaderTargetResourceId(ModSource loader, string role)
    {
        if (role == "IAS") return IasRegistryModuleId;
        if (loader.Resources.Any(resource => resource.TypeId == ResourceReferenceScanner.LuaTypeId
                && resource.ResourceId == Hd2ClProfilesModuleId))
            return Hd2ClProfilesModuleId;
        return loader.Resources.FirstOrDefault(resource => resource.TypeId == ResourceReferenceScanner.LuaTypeId
                   && resource.ResourceId == Hd2ClBootResourceId)?.ResourceId
               ?? loader.Resources.FirstOrDefault(resource => resource.TypeId == ResourceReferenceScanner.LuaTypeId)?.ResourceId
               ?? 0;
    }

    private const ulong Hd2ClBootResourceId = 0xf476df93691895faUL;

    private static ModFeatures ReadFeatures(Mod mod, IReadOnlyList<ScannedResource> resources,
        Action<string> warn, CancellationToken cancellationToken)
    {
        var isHd2ClModel = false;
        var isHd2ClRuntime = resources.Any(resource => resource.TypeId == ResourceReferenceScanner.LuaTypeId
            && resource.ResourceId == Hd2ClProfilesModuleId);
        var isIasRuntime = resources.Any(resource => resource.TypeId == ResourceReferenceScanner.LuaTypeId
            && resource.ResourceId == IasRegistryModuleId);
        var supportsIas = false;
        var hasHd2IasComponent = string.Equals(mod.WorkflowType, "HD2IAS", StringComparison.OrdinalIgnoreCase)
            || mod.Tags.Any(tag => string.Equals(tag, "HD2IAS", StringComparison.OrdinalIgnoreCase))
            || HasHd2IasComponentMetadata(mod.Path);
        try
        {
            var tags = ModSystemTagDetector.Detect(mod.Path);
            if (tags.Any(tag => string.Equals(tag, "IAS2", StringComparison.OrdinalIgnoreCase))) supportsIas = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        foreach (var patch in resources.GroupBy(resource => resource.PatchPath, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var luaEntries = patch.Where(resource => resource.TypeId == ResourceReferenceScanner.LuaTypeId)
                .Select(resource => new PatchResourceEntry(resource.ResourceId, resource.TypeId, resource.DataSize, 0, 0, null)
                {
                    DataOffset = resource.DataOffset
                }).ToArray();
            if (luaEntries.Length == 0) continue;
            try
            {
                var prefixes = ResourceReferenceScanner.ReadLuaBodyPrefixes(patch.Key, luaEntries, 4096, cancellationToken);
                foreach (var text in prefixes.Values)
                {
                    var trimmed = text.TrimStart();
                    if (trimmed.StartsWith("-- HD2CL_MODEL_V1", StringComparison.Ordinal)) isHd2ClModel = true;
                    if (trimmed.StartsWith("-- HD2CL_MODULES_V1", StringComparison.Ordinal)
                        || trimmed.StartsWith("-- HD2CL_CORE_BOOT", StringComparison.Ordinal)) isHd2ClRuntime = true;
                    if (trimmed.StartsWith("-- HD2-Addon:", StringComparison.Ordinal)) supportsIas = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                warn($"{mod.Name} · {Path.GetFileName(patch.Key)}：{ex.Message}");
            }
        }
        return new ModFeatures(isHd2ClModel, isHd2ClRuntime, isIasRuntime, supportsIas, hasHd2IasComponent);
    }

    private static bool HasHd2IasComponentMetadata(string modPath)
    {
        try
        {
            var metadata = Path.Combine(modPath, ".hd2mimnt-hd2ir.json");
            if (!File.Exists(metadata)) return false;
            return File.ReadAllText(metadata).Contains("hd2ias", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string ComputeCandidateFingerprint(IEnumerable<ulong> ids)
    {
        var sorted = ids.ToArray();
        Array.Sort(sorted);
        var hash = 14695981039346656037UL;
        foreach (var id in sorted)
        {
            hash ^= id;
            hash *= 1099511628211UL;
        }
        return $"{sorted.Length:x8}:{hash:x16}";
    }
}
