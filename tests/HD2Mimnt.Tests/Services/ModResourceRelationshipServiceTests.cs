using System.Buffers.Binary;
using System.Text;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Analysis;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Core.Interfaces;
using Moq;

namespace HD2Mimnt.Tests.Services;

public sealed class ModResourceRelationshipServiceTests : IDisposable
{
    private const ulong Unit = ResourceReferenceScanner.UnitTypeId;
    private const ulong Material = ResourceReferenceScanner.MaterialTypeId;
    private const ulong Texture = ResourceReferenceScanner.TextureTypeId;
    private const ulong Lua = ResourceReferenceScanner.LuaTypeId;
    private const ulong RenderConfig = 0x27862fe24795319cUL;
    private const ulong Prefab = 0xab2f78e885f513c6;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"HD2Mimnt-Relationships-{Guid.NewGuid():N}");
    private readonly Profile _profile = new() { Id = Guid.NewGuid(), Name = "测试配置" };
    private readonly List<Mod> _mods = new();
    private readonly ModResourceRelationshipService _service;

    public ModResourceRelationshipServiceTests()
    {
        Directory.CreateDirectory(_root);
        var profiles = new Mock<IProfileRepository>();
        profiles.Setup(repo => repo.GetByIdAsync(_profile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(_profile);
        var mods = new Mock<IModRepository>();
        mods.Setup(repo => repo.GetByIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Guid> ids, CancellationToken _) => _mods.Where(mod => ids.Contains(mod.Id)).ToList());
        mods.Setup(repo => repo.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _mods.ToList());
        _service = new(mods.Object, profiles.Object, new SettingsService(_root));
    }

    private Mod AddMod(string name, bool enabled = true)
    {
        var mod = new Mod
        {
            Id = Guid.NewGuid(), Name = name, Path = Path.Combine(_root, name), BslRole = BslModRole.None,
            BslDetectionVersion = BslModDetector.DetectionVersion
        };
        Directory.CreateDirectory(mod.Path);
        _profile.Mods.Add(new ProfileMod { ModId = mod.Id, Enabled = enabled, Order = _mods.Count });
        _mods.Add(mod);
        return mod;
    }

    private static void WritePatch(string modPath, string name, params (ulong Id, ulong Type, byte[] Data)[] resources)
    {
        var path = Path.Combine(modPath, name);
        const int headerSize = 72 + 32;
        var dataStart = (ulong)(headerSize + resources.Length * 80);
        var offsets = new ulong[resources.Length];
        var cursor = dataStart;
        for (var index = 0; index < resources.Length; index++)
        {
            offsets[index] = cursor;
            cursor += (ulong)resources[index].Data.Length;
        }
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(0xF0000011u);
        writer.Write(1u);
        writer.Write((uint)resources.Length);
        writer.Write(new byte[60]);
        writer.Write(new byte[32]);
        for (var index = 0; index < resources.Length; index++)
        {
            writer.Write(resources[index].Id);
            writer.Write(resources[index].Type);
            writer.Write(offsets[index]);
            writer.Write(new byte[32]);
            writer.Write((uint)resources[index].Data.Length);
            writer.Write(0u);
            writer.Write(0u);
            writer.Write(new byte[12]);
        }
        foreach (var resource in resources) writer.Write(resource.Data);
    }

    private static byte[] BuildUnitData(params ulong[] materialIds)
    {
        const int tableOffset = 0x80;
        var data = new byte[tableOffset + sizeof(int) + materialIds.Length * sizeof(uint) + materialIds.Length * sizeof(ulong)];
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x70), tableOffset);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(tableOffset), materialIds.Length);
        var idsStart = tableOffset + sizeof(int) + materialIds.Length * sizeof(uint);
        for (var index = 0; index < materialIds.Length; index++)
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(idsStart + index * sizeof(ulong)), materialIds[index]);
        return data;
    }

    private static byte[] BuildMaterialData(params ulong[] textureIds) => BuildMaterialDataWithParent(0, textureIds);

    private static byte[] BuildMaterialDataWithParent(ulong parentId, params ulong[] textureIds)
    {
        const int textureTableOffset = 0x88;
        var data = new byte[textureTableOffset + textureIds.Length * sizeof(uint) + textureIds.Length * sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(0x18), parentId);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x40), textureIds.Length);
        var idsStart = textureTableOffset + textureIds.Length * sizeof(uint);
        for (var index = 0; index < textureIds.Length; index++)
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(idsStart + index * sizeof(ulong)), textureIds[index]);
        return data;
    }

    private static byte[] BuildLuaData(string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var data = new byte[8 + bytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)bytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 2);
        bytes.CopyTo(data, 8);
        return data;
    }

    [Fact]
    public async Task Analyze_ShouldResolveUnitMaterialDependencyButIgnoreTextureReferences()
    {
        var model = AddMod("模型模组");
        var material = AddMod("材质包");
        var texture = AddMod("贴图模组");
        const ulong selfMaterial = 0x1111111111111111UL;
        const ulong targetTexture = 0x3333333333333333UL;
        const ulong modelUnit = 0x4444444444444444UL;
        const ulong materialId = 0x5555555555555555UL;
        const ulong textureId = 0x6666666666666666UL;
        WritePatch(model.Path, "aaaaaaaaaaaaaaaa.patch_0",
            (modelUnit, Unit, BuildUnitData(selfMaterial, materialId)),
            (selfMaterial, Material, BuildMaterialData(targetTexture)),
            (targetTexture, Texture, new byte[64]));
        WritePatch(material.Path, "bbbbbbbbbbbbbbbb.patch_0",
            (materialId, Material, BuildMaterialData(textureId)));
        WritePatch(texture.Path, "cccccccccccccccc.patch_0",
            (textureId, Texture, new byte[64]));

        var report = await _service.AnalyzeAsync(model.Id, _profile.Id);
        var dependency = Assert.Single(report.DependsOn);
        Assert.Equal(material.Id, dependency.TargetModId);
        Assert.Equal(1, dependency.ResourceCount);
        Assert.Contains(dependency.Samples, sample => sample.SourceResourceId == modelUnit && sample.TargetResourceId == materialId);

        // 材质→贴图跨模组引用会被原版共享贴图覆盖误判，不作为依赖。
        var materialReport = await _service.AnalyzeAsync(material.Id, _profile.Id);
        Assert.Empty(materialReport.DependsOn);
        var textureReport = await _service.AnalyzeAsync(texture.Id, _profile.Id);
        Assert.Empty(textureReport.DependedBy);
        Assert.Empty(textureReport.DependsOn);
    }

    [Fact]
    public async Task Analyze_ShouldNotInferRenderConfigPrerequisite()
    {
        var shader = AddMod("共享渲染前置");
        var armor = AddMod("护甲模组");
        var material = AddMod("独立材质包");
        const ulong renderConfigId = 0x7777777777777777UL;
        WritePatch(shader.Path, "aaaaaaaaaaaaaaaa.patch_0",
            (renderConfigId, RenderConfig, new byte[64]));
        WritePatch(armor.Path, "bbbbbbbbbbbbbbbb.patch_0",
            (0x8888888888888888UL, Material, BuildMaterialData(0x9999999999999998UL)));
        WritePatch(material.Path, "cccccccccccccccc.patch_0",
            (0x9999999999999999UL, Material, BuildMaterialData(0xaaaaaaaaaaaaaaaaUL)));

        var armorReport = await _service.AnalyzeAsync(armor.Id, _profile.Id);
        Assert.Empty(armorReport.DependsOn);
        var shaderReport = await _service.AnalyzeAsync(shader.Id, _profile.Id);
        Assert.Empty(shaderReport.DependedBy);
        Assert.Empty(shaderReport.DependsOn);
    }

    [Fact]
    public async Task Analyze_ShouldUseEffectiveProviderInProfileScopeAndAllProvidersInLibraryScope()
    {
        var consumer = AddMod("引用模组");
        var early = AddMod("先部署材质");
        var late = AddMod("后部署材质");
        const ulong unitId = 0xbbbbbbbbbbbbbbbbUL;
        const ulong materialId = 0xccccccccccccccccUL;
        WritePatch(consumer.Path, "aaaaaaaaaaaaaaaa.patch_0", (unitId, Unit, BuildUnitData(materialId)));
        WritePatch(early.Path, "dddddddddddddddd.patch_0", (materialId, Material, BuildMaterialData(0x1111111111111111UL)));
        WritePatch(late.Path, "eeeeeeeeeeeeeeee.patch_0", (materialId, Material, BuildMaterialData(0x2222222222222222UL)));

        var profileReport = await _service.AnalyzeAsync(consumer.Id, _profile.Id);
        var effective = Assert.Single(profileReport.DependsOn);
        Assert.Equal(late.Id, effective.TargetModId);

        var libraryReport = await _service.AnalyzeAsync(consumer.Id, null);
        Assert.Equal(2, libraryReport.DependsOn.Count);
        Assert.Contains(libraryReport.DependsOn, link => link.TargetModId == early.Id);
        Assert.Contains(libraryReport.DependsOn, link => link.TargetModId == late.Id);
    }

    [Fact]
    public async Task Analyze_ShouldIgnoreReferenceWhenSourceProvidesTargetEvenIfOverridden()
    {
        var consumer = AddMod("自提供资源模组");
        var overrider = AddMod("后部署覆盖者");
        const ulong unitId = 0x1212121212121212UL;
        const ulong materialId = 0x1313131313131313UL;
        WritePatch(consumer.Path, "aaaaaaaaaaaaaaaa.patch_0",
            (unitId, Unit, BuildUnitData(materialId)),
            (materialId, Material, BuildMaterialData(0x1414141414141414UL)));
        WritePatch(overrider.Path, "bbbbbbbbbbbbbbbb.patch_0",
            (materialId, Material, BuildMaterialData(0x1515151515151515UL)));

        var report = await _service.AnalyzeAsync(consumer.Id, _profile.Id);
        Assert.Empty(report.DependsOn);
        var libraryReport = await _service.AnalyzeAsync(consumer.Id, null);
        Assert.Empty(libraryReport.DependsOn);
    }

    [Fact]
    public async Task Analyze_ShouldIgnoreBareHexLuaDataListsAndKeepModuleNameDependency()
    {
        var armor = AddMod("模型定义模组");
        var dataProvider = AddMod("被数据清单引用的模组");
        var guide = AddMod("引导包");
        const ulong dataMaterialId = 0x1616161616161616UL;
        var moduleName = "mods/example/registry";
        var guideLuaId = BslModDetector.ResourceHash(moduleName);
        // 数据清单中的裸十六进制 ID 不应被当作依赖。
        WritePatch(dataProvider.Path, "aaaaaaaaaaaaaaaa.patch_0",
            (dataMaterialId, Material, BuildMaterialData(0x1818181818181818UL)));
        WritePatch(armor.Path, "bbbbbbbbbbbbbbbb.patch_0",
            (0x1919191919191919UL, Lua, BuildLuaData(
                $"-- HD2CL_MODEL_V1 {{\"materials\":[\"{dataMaterialId:x16}\"]}}\n")),
            (0x1a1a1a1a1a1a1a1aUL, Lua, BuildLuaData(
                $"local registry = require(\"{moduleName}\")\n")));
        WritePatch(guide.Path, "cccccccccccccccc.patch_0",
            (guideLuaId, Lua, BuildLuaData("return {}\n")));

        var report = await _service.AnalyzeAsync(armor.Id, _profile.Id);
        var dependency = Assert.Single(report.DependsOn);
        Assert.Equal(guide.Id, dependency.TargetModId);
        Assert.DoesNotContain(report.DependsOn, link => link.TargetModId == dataProvider.Id);
    }

    [Fact]
    public async Task Analyze_ShouldIgnoreSharedOriginalMaterialsReferencedByMultipleMods()
    {
        var provider = AddMod("共享材质提供者");
        var first = AddMod("角色甲");
        var second = AddMod("角色乙");
        const ulong sharedMaterial = 0x1b1b1b1b1b1b1b1bUL;
        WritePatch(provider.Path, "aaaaaaaaaaaaaaaa.patch_0",
            (sharedMaterial, Material, BuildMaterialData(0x1c1c1c1c1c1c1c1cUL)));
        WritePatch(first.Path, "bbbbbbbbbbbbbbbb.patch_0", (0x1d1d1d1d1d1d1d1dUL, Unit, BuildUnitData(sharedMaterial)));
        WritePatch(second.Path, "cccccccccccccccc.patch_0", (0x1e1e1e1e1e1e1e1eUL, Unit, BuildUnitData(sharedMaterial)));

        Assert.Empty((await _service.AnalyzeAsync(first.Id, _profile.Id)).DependsOn);
        Assert.Empty((await _service.AnalyzeAsync(second.Id, _profile.Id)).DependsOn);
        Assert.Empty((await _service.AnalyzeAsync(first.Id, null)).DependsOn);
    }

    [Fact]
    public async Task Analyze_ShouldIgnoreLuaModuleHashMatchingNonLuaResource()
    {
        const ulong Animation = 0x931e336d7646cc26UL;
        var consumer = AddMod("脚本模组");
        var animationProvider = AddMod("动画模组");
        var moduleProvider = AddMod("模块模组");
        var moduleName = "mods/example/registry";
        var animationName = "shared-animation";
        var animationId = BslModDetector.ResourceHash(animationName);
        var moduleId = BslModDetector.ResourceHash(moduleName);
        WritePatch(animationProvider.Path, "aaaaaaaaaaaaaaaa.patch_0", (animationId, Animation, new byte[64]));
        WritePatch(moduleProvider.Path, "bbbbbbbbbbbbbbbb.patch_0", (moduleId, Lua, BuildLuaData("return {}\n")));
        WritePatch(consumer.Path, "cccccccccccccccc.patch_0",
            (0x1f1f1f1f1f1f1f1fUL, Lua, BuildLuaData(
                $"local anim = \"{animationName}\"\nlocal registry = require(\"{moduleName}\")\n")));

        var report = await _service.AnalyzeAsync(consumer.Id, _profile.Id);
        var dependency = Assert.Single(report.DependsOn);
        Assert.Equal(moduleProvider.Id, dependency.TargetModId);
        Assert.DoesNotContain(report.DependsOn, link => link.TargetModId == animationProvider.Id);
    }

    [Fact]
    public async Task Analyze_ShouldLinkEffectiveRenderConfigPrerequisiteForHd2ClModels()
    {
        var shader = AddMod("渲染前置");
        var model = AddMod("HD2CL 模型");
        var plainModel = AddMod("普通模型");
        const ulong renderConfigId = 0x2a2a2a2a2a2a2a2aUL;
        WritePatch(shader.Path, "aaaaaaaaaaaaaaaa.patch_0", (renderConfigId, RenderConfig, new byte[64]));
        WritePatch(model.Path, "cccccccccccccccc.patch_0",
            (0x2b2b2b2b2b2b2b2bUL, Unit, BuildUnitData(0x2c2c2c2c2c2c2c2cUL)),
            (0x2d2d2d2d2d2d2d2dUL, Lua, BuildLuaData("-- HD2CL_MODEL_V1 {\"materials\":[]}\n")));
        WritePatch(plainModel.Path, "dddddddddddddddd.patch_0",
            (0x2e2e2e2e2e2e2e2eUL, Unit, BuildUnitData(0x2f2f2f2f2f2f2f2fUL)));

        var report = await _service.AnalyzeAsync(model.Id, _profile.Id);
        var shared = Assert.Single(report.DependsOn);
        Assert.Equal(shader.Id, shared.TargetModId);
        Assert.Equal(ModRelationshipKind.SharedRenderConfig, shared.Kind);
        Assert.Equal(renderConfigId, Assert.Single(shared.Samples).TargetResourceId);

        Assert.Empty((await _service.AnalyzeAsync(plainModel.Id, _profile.Id)).DependsOn);
    }

    [Fact]
    public async Task Analyze_ShouldNotAddSharedRenderPrerequisiteForPureIasModel()
    {
        var shader = AddMod("渲染前置");
        var guide = AddMod("IAS 引导包");
        var model = AddMod("黑丝龙娘");
        const ulong renderConfigId = 0x3030303030303030UL;
        var moduleName = "mods/lc/ias_appearance/registry";
        var guideLuaId = BslModDetector.ResourceHash(moduleName);
        WritePatch(shader.Path, "aaaaaaaaaaaaaaaa.patch_0", (renderConfigId, RenderConfig, new byte[64]));
        WritePatch(guide.Path, "bbbbbbbbbbbbbbbb.patch_0", (guideLuaId, Lua, BuildLuaData("return {}\n")));
        WritePatch(model.Path, "cccccccccccccccc.patch_0",
            (0x3131313131313131UL, Unit, BuildUnitData(0x3232323232323232UL)),
            (0x3333333333333333UL, Lua, BuildLuaData($"-- HD2-Addon: mods/ias_port/ias_test\nlocal registry = require(\"{moduleName}\")\n")));

        var report = await _service.AnalyzeAsync(model.Id, _profile.Id);
        var dependency = Assert.Single(report.DependsOn);
        Assert.Equal(guide.Id, dependency.TargetModId);
        Assert.Equal(ModRelationshipKind.Loader, dependency.Kind);
        Assert.DoesNotContain(report.DependsOn, link => link.Kind == ModRelationshipKind.SharedRenderConfig);
        Assert.Empty(report.LoaderChoices);
    }

    [Fact]
    public async Task Analyze_ShouldIgnoreBundledModuleRequireForHd2ClCore()
    {
        var core = AddMod("HD2角色库核心 1.6");
        var guide = AddMod("IAS 引导包");
        var moduleName = "mods/lc/ias_appearance/registry";
        var guideLuaId = BslModDetector.ResourceHash(moduleName);
        WritePatch(guide.Path, "aaaaaaaaaaaaaaaa.patch_0", (guideLuaId, Lua, BuildLuaData("return {}\n")));
        WritePatch(core.Path, "bbbbbbbbbbbbbbbb.patch_0",
            (0x4040404040404040UL, Lua, BuildLuaData(
                $"-- HD2CL_MODULES_V1:+trial\nlocal modules = {{\n  [\"{moduleName}\"] = [=[ return {{}} ]=],\n}}\nlocal registry = require(\"{moduleName}\")\nreturn modules\n")));

        var report = await _service.AnalyzeAsync(core.Id, _profile.Id);
        Assert.Empty(report.DependsOn);
        Assert.Empty(report.LoaderChoices);
        var guideReport = await _service.AnalyzeAsync(guide.Id, _profile.Id);
        Assert.Empty(guideReport.DependedBy);
    }

    [Fact]
    public async Task Analyze_ShouldScanHd2IasComponentModWithoutRootManifest()
    {
        var guide = AddMod("IAS 引导包");
        var component = AddMod("黑丝龙娘");
        component.WorkflowType = "HD2IAS";
        var moduleName = "mods/lc/ias_appearance/registry";
        var guideLuaId = BslModDetector.ResourceHash(moduleName);
        WritePatch(guide.Path, "aaaaaaaaaaaaaaaa.patch_0", (guideLuaId, Lua, BuildLuaData("return {}\n")));
        var componentDir = Path.Combine(component.Path, "components", "0");
        Directory.CreateDirectory(componentDir);
        WritePatch(componentDir, "cccccccccccccccc.patch_0",
            (0x4141414141414141UL, Unit, BuildUnitData(0x4242424242424242UL)),
            (0x4242424242424242UL, Material, BuildMaterialData(0x4343434343434343UL)));
        File.WriteAllText(Path.Combine(component.Path, ".hd2mimnt-options.json"),
            """
            {"schema":1,"options":[{"name":"Model · 黑丝龙娘","include":["components/0"],"defaultEnabled":true}]}
            """);

        var report = await _service.AnalyzeAsync(component.Id, _profile.Id);
        var dependency = Assert.Single(report.DependsOn);
        Assert.Equal(guide.Id, dependency.TargetModId);
        Assert.Equal(ModRelationshipKind.Loader, dependency.Kind);
        Assert.DoesNotContain(report.DependsOn, link => link.Kind == ModRelationshipKind.SharedRenderConfig);
    }

    [Fact]
    public async Task Analyze_ShouldInferRenderConfigForCustomMaterialModelOnly()
    {
        var shader = AddMod("渲染前置");
        var customModel = AddMod("自定义材质模型");
        var templatedModel = AddMod("模板材质模型");
        const ulong renderConfigId = 0x4444444444444444UL;
        WritePatch(shader.Path, "aaaaaaaaaaaaaaaa.patch_0", (renderConfigId, RenderConfig, new byte[64]));
        WritePatch(customModel.Path, "bbbbbbbbbbbbbbbb.patch_0",
            (0x4545454545454545UL, Unit, BuildUnitData(0x4646464646464646UL)),
            (0x4646464646464646UL, Material, BuildMaterialDataWithParent(0, 0x4747474747474747UL)));
        WritePatch(templatedModel.Path, "cccccccccccccccc.patch_0",
            (0x4848484848484848UL, Unit, BuildUnitData(0x4949494949494949UL)),
            (0x4949494949494949UL, Material, BuildMaterialDataWithParent(0xef9b3fc2fc1ba61eUL, 0x4a4a4a4a4a4a4a4aUL)));

        var customReport = await _service.AnalyzeAsync(customModel.Id, _profile.Id);
        var shared = Assert.Single(customReport.DependsOn);
        Assert.Equal(shader.Id, shared.TargetModId);
        Assert.Equal(ModRelationshipKind.SharedRenderConfig, shared.Kind);
        Assert.Empty((await _service.AnalyzeAsync(templatedModel.Id, _profile.Id)).DependsOn);
    }

    [Fact]
    public async Task Analyze_ShouldListAllRenderConfigProvidersInLibraryScope()
    {
        var early = AddMod("先部署渲染前置");
        var late = AddMod("后部署渲染前置");
        var model = AddMod("自定义材质模型");
        const ulong earlyConfig = 0x4b4b4b4b4b4b4b4bUL;
        const ulong lateConfig = 0x4c4c4c4c4c4c4c4cUL;
        WritePatch(early.Path, "aaaaaaaaaaaaaaaa.patch_0", (earlyConfig, RenderConfig, new byte[64]));
        WritePatch(late.Path, "bbbbbbbbbbbbbbbb.patch_0", (lateConfig, RenderConfig, new byte[64]));
        WritePatch(model.Path, "cccccccccccccccc.patch_0",
            (0x4d4d4d4d4d4d4d4dUL, Unit, BuildUnitData(0x4e4e4e4e4e4e4e4eUL)),
            (0x4e4e4e4e4e4e4e4eUL, Material, BuildMaterialDataWithParent(0, 0x4f4f4f4f4f4f4f4fUL)));

        var profileReport = await _service.AnalyzeAsync(model.Id, _profile.Id);
        var effective = Assert.Single(profileReport.DependsOn);
        Assert.Equal(late.Id, effective.TargetModId);

        var libraryReport = await _service.AnalyzeAsync(model.Id, null);
        Assert.Equal(2, libraryReport.DependsOn.Count);
        Assert.Contains(libraryReport.DependsOn, link => link.TargetModId == early.Id);
        Assert.Contains(libraryReport.DependsOn, link => link.TargetModId == late.Id);
        Assert.All(libraryReport.DependsOn, link => Assert.Equal(ModRelationshipKind.SharedRenderConfig, link.Kind));
    }

    [Fact]
    public async Task Analyze_ShouldLinkHd2ClLoaderForPureHd2ClModel()
    {
        var core = AddMod("HD2角色库核心 1.6");
        var model = AddMod("Eku风衣");
        WritePatch(core.Path, "aaaaaaaaaaaaaaaa.patch_0",
            (0xf476df93691895faUL, Lua, BuildLuaData("-- HD2CL_MODULES_V1:+trial\n-- HD2CL_CORE_BOOT_V4: boot\nreturn {}\n")));
        WritePatch(model.Path, "bbbbbbbbbbbbbbbb.patch_0",
            (0x3434343434343434UL, Unit, BuildUnitData(0x3535353535353535UL)),
            (0x3636363636363636UL, Lua, BuildLuaData("-- HD2CL_MODEL_V1 {\"materials\":[]}\n")));

        var report = await _service.AnalyzeAsync(model.Id, _profile.Id);
        var dependency = Assert.Single(report.DependsOn);
        Assert.Equal(core.Id, dependency.TargetModId);
        Assert.Equal(ModRelationshipKind.Loader, dependency.Kind);
        Assert.Empty(report.LoaderChoices);
        var coreReport = await _service.AnalyzeAsync(core.Id, _profile.Id);
        Assert.Contains(coreReport.DependedBy, link => link.TargetModId == model.Id && link.Kind == ModRelationshipKind.Loader);
    }

    [Fact]
    public async Task Analyze_ShouldOfferEitherLoaderForDualFormatModel()
    {
        var core = AddMod("HD2角色库核心 1.6");
        var guide = AddMod("IAS 引导包");
        var model = AddMod("二合一模型");
        var moduleName = "mods/lc/ias_appearance/registry";
        var guideLuaId = BslModDetector.ResourceHash(moduleName);
        WritePatch(core.Path, "aaaaaaaaaaaaaaaa.patch_0",
            (0xf476df93691895faUL, Lua, BuildLuaData("-- HD2CL_MODULES_V1:+trial\nreturn {}\n")));
        WritePatch(guide.Path, "bbbbbbbbbbbbbbbb.patch_0", (guideLuaId, Lua, BuildLuaData("return {}\n")));
        WritePatch(model.Path, "cccccccccccccccc.patch_0",
            (0x3737373737373737UL, Unit, BuildUnitData(0x3838383838383838UL)),
            (0x3939393939393939UL, Lua, BuildLuaData("-- HD2CL_MODEL_V1 {\"materials\":[]}\n")),
            (0x3a3a3a3a3a3a3a3aUL, Lua, BuildLuaData($"-- HD2-Addon: mods/ias_port/ias_test\nlocal registry = require(\"{moduleName}\")\n")));

        var report = await _service.AnalyzeAsync(model.Id, _profile.Id);
        Assert.Empty(report.DependsOn);
        var choice = Assert.Single(report.LoaderChoices);
        Assert.Equal(2, choice.Options.Count);
        Assert.Contains(choice.Options, option => option.ModId == core.Id && option.Role == "HD2CL");
        Assert.Contains(choice.Options, option => option.ModId == guide.Id && option.Role == "IAS");
        var coreReport = await _service.AnalyzeAsync(core.Id, _profile.Id);
        Assert.Contains(coreReport.DependedBy, link => link.TargetModId == model.Id && link.Kind == ModRelationshipKind.LoaderChoice);
        var guideReport = await _service.AnalyzeAsync(guide.Id, _profile.Id);
        Assert.Contains(guideReport.DependedBy, link => link.TargetModId == model.Id && link.Kind == ModRelationshipKind.LoaderChoice);
    }

    [Fact]
    public async Task Analyze_ShouldFallBackToLibraryWhenTargetIsDisabledInProfile()
    {
        var consumer = AddMod("已停用模组", enabled: false);
        var provider = AddMod("材质提供者");
        const ulong unitId = 0xddddddddddddddddUL;
        const ulong materialId = 0xeeeeeeeeeeeeeeeeUL;
        WritePatch(consumer.Path, "aaaaaaaaaaaaaaaa.patch_0", (unitId, Unit, BuildUnitData(materialId)));
        WritePatch(provider.Path, "bbbbbbbbbbbbbbbb.patch_0", (materialId, Material, BuildMaterialData(0xffffffffffffffffUL)));

        var report = await _service.AnalyzeAsync(consumer.Id, _profile.Id);
        var dependency = Assert.Single(report.DependsOn);
        Assert.Equal(provider.Id, dependency.TargetModId);
    }

    [Fact]
    public async Task Analyze_ShouldHonorCancellation()
    {
        var mod = AddMod("取消测试");
        WritePatch(mod.Path, "aaaaaaaaaaaaaaaa.patch_0", (1UL, Prefab, new byte[64]));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.AnalyzeAsync(mod.Id, _profile.Id, cts.Token));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
