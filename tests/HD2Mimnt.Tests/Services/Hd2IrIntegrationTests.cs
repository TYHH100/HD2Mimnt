using System.IO.Compression;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;
using HD2Mimnt.Infrastructure.Data;
using HD2Mimnt.Infrastructure.Deployment;
using HD2Mimnt.Infrastructure.Repositories;
using HD2Mimnt.Infrastructure.Archive;

namespace HD2Mimnt.Tests.Services;

public sealed class Hd2IrIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hd2mimnt-hd2ir-test-{Guid.NewGuid():N}");
    private readonly HD2MimntDbContext _db;
    private readonly ModRepository _mods;
    private readonly ProfileRepository _profiles;
    private readonly DeploymentRepository _deployments;
    private readonly ModImportService _import;
    private readonly DeploymentService _deployment;
    private readonly RecordingCompanion _companion = new();

    public Hd2IrIntegrationTests()
    {
        Directory.CreateDirectory(_root);
        _db = new(Path.Combine(_root, "test.db"));
        _db.InitializeDatabaseAsync().GetAwaiter().GetResult();
        _mods = new(_db); _profiles = new(_db); _deployments = new(_db);
        _import = new(_mods, Path.Combine(_root, "library"), new SharpCompressArchiveExtractor(), tempDirectory: Path.Combine(_root, "temp"));
        _deployment = new(_profiles, _mods, _deployments, [new CopyDeploymentMethod()],
            iasCompanionProvider: () => _companion);
    }

    [Fact]
    public async Task NestedImport_SourceRemoved_ProfileSelectionDeploysAndCleansBothTargets()
    {
        var source = CreateNestedPackage();
        Hd2IrImportPreview? preview = null;
        var id = await _import.ImportModAsync(source, confirmHd2Ir: (value, _) => { preview = value; return Task.CompletedTask; });
        Assert.NotNull(preview);
        Assert.Equal(2, preview.Components.Count);
        File.Delete(source);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "temp")));
        var mod = (await _mods.GetByIdAsync(id))!;
        Assert.Equal("HD2IAS", mod.WorkflowType);
        Assert.Equal(2, mod.Manifest!.Options!.Count);
        var game = Path.Combine(_root, "game"); Directory.CreateDirectory(game);
        var full = await CreateProfile(id, [true, true]);
        var rigOnly = await CreateProfile(id, [true, false]);
        var patchOnly = await CreateProfile(id, [false, true]);
        var native = Path.Combine(game, "bin", "HD2IndependentRig", "hero.rigbin");
        var patch = Path.Combine(game, "data", "0123456789abcdef.patch_0");

        // IAS 模型组件的 native 文件改由 IAS 系统页面独立部署，配置文件只部署 data 补丁。
        Assert.Equal(DeploymentStatus.Completed, (await Deploy(full, game)).Status);
        Assert.False(File.Exists(native));
        Assert.Equal("patch", await File.ReadAllTextAsync(patch));
        var records = (await _deployment.GetLatestDeploymentsAsync()).ToList();
        var files = (await _deployment.GetDeploymentFilesAsync(Assert.Single(records).Id)).ToList();
        Assert.DoesNotContain(files, file => file.TargetPath == native);
        // 纯 rig 选择的配置没有任何游戏内文件：静默跳过并清理已部署补丁。
        Assert.Equal(DeploymentStatus.Completed, (await Deploy(rigOnly, game)).Status);
        Assert.False(File.Exists(native)); Assert.False(File.Exists(patch));
        Assert.Equal(DeploymentStatus.Completed, (await Deploy(patchOnly, game)).Status);
        Assert.False(File.Exists(native)); Assert.True(File.Exists(patch));
        await _deployment.PreDeploymentCleanupAsync();
        Assert.False(File.Exists(patch));
        Assert.Empty(await _deployment.GetLatestDeploymentsAsync());
    }

    [Fact]
    public async Task ImportSameNestedPackageTwice_RejectsDuplicateDespiteGeneratedMetadataIds()
    {
        var source = CreateNestedPackage();
        await _import.ImportModAsync(source, confirmHd2Ir: (_, _) => Task.CompletedTask);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _import.ImportModAsync(source, confirmHd2Ir: (_, _) => Task.CompletedTask));
        Assert.Single(await _mods.GetAllAsync());
        Assert.Single(Directory.GetDirectories(Path.Combine(_root, "library")));
    }

    [Fact]
    public async Task CancelDuringConfirmation_LeavesNoModOrTemporaryFiles()
    {
        var source = CreateNestedPackage();
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _import.ImportModAsync(source, cancellation.Token,
            confirmHd2Ir: (_, _) => { cancellation.Cancel(); return Task.CompletedTask; }));
        Assert.Empty(await _mods.GetAllAsync());
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "library")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "temp")));
    }

    [Fact]
    public async Task NativeTargetAlreadyExists_ProfileDeployLeavesExternalFileUntouched()
    {
        var source = CreateNestedPackage();
        var id = await _import.ImportModAsync(source, confirmHd2Ir: (_, _) => Task.CompletedTask);
        var profile = await CreateProfile(id, [true, true]);
        var game = Path.Combine(_root, "game");
        var native = Path.Combine(game, "bin", "HD2IndependentRig", "hero.rigbin");
        Directory.CreateDirectory(Path.GetDirectoryName(native)!);
        await File.WriteAllTextAsync(native, "external");
        // native 目标不再属于配置文件部署：外部文件保持原样，补丁正常部署。
        var result = await Deploy(profile, game);
        Assert.Equal(DeploymentStatus.Completed, result.Status);
        Assert.Equal("external", await File.ReadAllTextAsync(native));
        Assert.True(File.Exists(Path.Combine(game, "data", "0123456789abcdef.patch_0")));
    }

    [Fact]
    public async Task StandardHd2IrPack_ImportsWithoutConfirmation()
    {
        var directory = Path.Combine(_root, "rig");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "hero.rigbin"), "rig");
        var archive = Path.Combine(_root, "Hero.hd2irpack.zip");
        ZipFile.CreateFromDirectory(directory, archive);
        var id = await _import.ImportModAsync(archive);
        var mod = (await _mods.GetByIdAsync(id))!;
        Assert.Equal("Hero", mod.Name);
        Assert.Equal("HD2IAS", mod.WorkflowType);
        Assert.Single(mod.Manifest!.Options!);
        Assert.Single(mod.Manifest.OptionGroups!);
    }

    [Fact]
    public async Task ExistingManifest_PreservesOriginalJsonAndOnlyDeploysSelectedVariant()
    {
        var source = Path.Combine(_root, "with-options");
        Directory.CreateDirectory(Path.Combine(source, "bin", "HD2IndependentRig"));
        Directory.CreateDirectory(Path.Combine(source, "A")); Directory.CreateDirectory(Path.Combine(source, "B"));
        await File.WriteAllTextAsync(Path.Combine(source, "bin", "HD2IndependentRig", "hero.rigbin"), "rig");
        await File.WriteAllTextAsync(Path.Combine(source, "A", "0123456789abcdef.patch_0"), "A");
        await File.WriteAllTextAsync(Path.Combine(source, "B", "0123456789abcdef.patch_0"), "B");
        const string json = """{"Version":1,"Name":"Original","IconPath":"cover.png","Options":[{"Name":"Variant","SubOptions":[{"Name":"A","Include":["A"],"Image":"cover.png"},{"Name":"B","Include":["B"]}]}]}""";
        await File.WriteAllTextAsync(Path.Combine(source, "manifest.json"), json);
        await File.WriteAllBytesAsync(Path.Combine(source, "cover.png"), [1, 2, 3]);
        var id = await _import.ImportModAsync(source, confirmHd2Ir: (_, _) => Task.CompletedTask);
        var mod = (await _mods.GetByIdAsync(id))!;
        // 最外层名称是导入的文件夹名，内层作者清单名称只作为组件标题。
        Assert.Equal("with-options", mod.Name);
        Assert.Contains("with-options", await File.ReadAllTextAsync(Path.Combine(mod.Path, ".hd2mimnt-hd2ir.json")));
        Assert.Equal(json, await File.ReadAllTextAsync(Path.Combine(mod.Path, "components", "1", "manifest.json")));
        Assert.True(File.Exists(Path.Combine(mod.Path, mod.Manifest!.IconPath!)));
        Assert.StartsWith("preview/", mod.Manifest.IconPath!);
        Assert.Equal(2, mod.Manifest.OptionGroups!.Count);
        Assert.All(mod.Manifest.Options!, option => Assert.False(string.IsNullOrWhiteSpace(option.GroupId)));
        Assert.True(File.Exists(Path.Combine(mod.Path, ".hd2mimnt-options.json")));
        Assert.True(File.Exists(Path.Combine(mod.Path, mod.Manifest.Options![1].SubOptions![0].Image!)));
        var profile = await CreateProfile(id, [true, true]);
        var stored = (await _profiles.GetByIdAsync(profile))!;
        stored.Mods[0].OptionsJson = new ProfileModOptionsState { OptionToggles = [true, true], OptionSelections = [0, 1] }.ToJson();
        await _profiles.UpdateAsync(stored);
        var game = Path.Combine(_root, "game"); Directory.CreateDirectory(game);
        Assert.Equal(DeploymentStatus.Completed, (await Deploy(profile, game)).Status);
        Assert.Equal("B", await File.ReadAllTextAsync(Path.Combine(game, "data", "0123456789abcdef.patch_0")));
        Assert.False(File.Exists(Path.Combine(game, "data", "0123456789abcdef.patch_1")));
    }

    [Fact]
    public async Task NestedModelOptions_UseOuterNameAndCoverAndStoreGroupsInOwnJson()
    {
        // 外层文件夹名 + 根级预览图；模型压缩包内自带清单、选项、子选项与图片。
        var source = Path.Combine(_root, "Armor Pack");
        Directory.CreateDirectory(Path.Combine(source, "bin", "HD2IndependentRig"));
        await File.WriteAllTextAsync(Path.Combine(source, "bin", "HD2IndependentRig", "hero.rigbin"), "rig");
        await File.WriteAllBytesAsync(Path.Combine(source, "cover.png"), [9, 8, 7]);
        var model = Path.Combine(_root, "model-source");
        Directory.CreateDirectory(Path.Combine(model, "A")); Directory.CreateDirectory(Path.Combine(model, "B"));
        await File.WriteAllTextAsync(Path.Combine(model, "A", "0123456789abcdef.patch_0"), "A");
        await File.WriteAllTextAsync(Path.Combine(model, "B", "0123456789abcdef.patch_0"), "B");
        const string json = """{"Version":1,"Name":"Inner Model","IconPath":"inner.png","Options":[{"Name":"Variant","SubOptions":[{"Name":"A","Include":["A"]},{"Name":"B","Include":["B"]}]}]}""";
        await File.WriteAllTextAsync(Path.Combine(model, "manifest.json"), json);
        await File.WriteAllBytesAsync(Path.Combine(model, "inner.png"), [1]);
        ZipFile.CreateFromDirectory(model, Path.Combine(source, "model.zip"));

        var id = await _import.ImportModAsync(source, confirmHd2Ir: (_, _) => Task.CompletedTask);
        var mod = (await _mods.GetByIdAsync(id))!;
        Assert.Equal("Armor Pack", mod.Name);
        var iconPath = mod.Manifest!.IconPath!;
        Assert.StartsWith("preview/", iconPath);
        Assert.True(iconPath.EndsWith("cover.png", StringComparison.OrdinalIgnoreCase), $"actual={iconPath}");
        Assert.True(File.Exists(Path.Combine(mod.Path, iconPath)));
        // 一级组件分组：系统组件 + 模型；模型组带作者选项/子选项。
        Assert.Equal(2, mod.Manifest.OptionGroups!.Count);
        var modelGroup = Assert.Single(mod.Manifest.OptionGroups, group => group.Name.Contains("Inner Model"));
        var modelOptions = mod.Manifest.Options!.Where(option => option.GroupId == modelGroup.Id).ToList();
        var variant = Assert.Single(modelOptions);
        Assert.Equal(2, variant.SubOptions!.Count);
        // 作者清单原字节保留，生成的选项树保存到管理器自有 JSON。
        Assert.Equal(json, await File.ReadAllTextAsync(Path.Combine(mod.Path, "components", "1", "manifest.json")));
        var optionsJson = await File.ReadAllTextAsync(Path.Combine(mod.Path, ".hd2mimnt-options.json"));
        Assert.Contains("optionGroups", optionsJson);
        Assert.Contains("Inner Model", optionsJson);
    }


    [Fact]
    public async Task UpdatePackage_IsNotImportedAsCharacterMod()
    {
        var source = Path.Combine(_root, "update");
        Directory.CreateDirectory(Path.Combine(source, "bin", "HD2IndependentRig"));
        await File.WriteAllTextAsync(Path.Combine(source, "bin", "HD2IndependentRig", "runtime.lua"), "runtime");
        await File.WriteAllTextAsync(Path.Combine(source, "update_notes.json"), "{}");
        await Assert.ThrowsAsync<InvalidDataException>(() => _import.ImportModAsync(source));
        Assert.Empty(await _mods.GetAllAsync());
    }

    [Fact]
    public async Task AuthorMetadataFile_IsKeptInLibraryButNotDeployed()
    {
        var source = Path.Combine(_root, "author-pack");
        var rig = Path.Combine(source, "bin", "HD2IndependentRig");
        Directory.CreateDirectory(rig);
        await File.WriteAllTextAsync(Path.Combine(rig, "hero.rigbin"), "rig");
        await File.WriteAllTextAsync(Path.Combine(rig, "hero.hd2author"), "author");
        await File.WriteAllTextAsync(Path.Combine(source, "0123456789abcdef.patch_0"), "patch");
        var id = await _import.ImportModAsync(source, confirmHd2Ir: (_, _) => Task.CompletedTask);
        var mod = (await _mods.GetByIdAsync(id))!;
        // 作者元数据仍随组件保存在库内，只是不作为运行时文件部署。
        Assert.Single(Directory.EnumerateFiles(mod.Path, "hero.hd2author", SearchOption.AllDirectories));
        var profile = await CreateProfile(id, [true, true]);
        var game = Path.Combine(_root, "game"); Directory.CreateDirectory(game);
        Assert.Equal(DeploymentStatus.Completed, (await Deploy(profile, game)).Status);
        Assert.False(File.Exists(Path.Combine(game, "bin", "HD2IndependentRig", "hero.rigbin")));
        Assert.False(File.Exists(Path.Combine(game, "bin", "HD2IndependentRig", "hero.hd2author")));
        Assert.True(File.Exists(Path.Combine(game, "data", "0123456789abcdef.patch_0")));
        var record = Assert.Single((await _deployment.GetLatestDeploymentsAsync()).ToList());
        var recordFiles = (await _deployment.GetDeploymentFilesAsync(record.Id)).ToList();
        Assert.DoesNotContain(recordFiles,
            file => file.TargetPath.EndsWith(".hd2author", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(recordFiles, file => file.TargetPath.Contains("HD2IndependentRig"));
    }

    [Fact]
    public async Task ProfileDeploy_DoesNotWriteIasNativeFiles()
    {
        // IAS 模型组件不再随部署写 rig：armor 配套由 IasCompanionService 生成，部署只落 data 补丁。
        var source = CreateNestedPackage();
        var id = await _import.ImportModAsync(source, confirmHd2Ir: (_, _) => Task.CompletedTask);
        var profile = await CreateProfile(id, [true, true]);
        var game = Path.Combine(_root, "game"); Directory.CreateDirectory(game);
        var rigRoot = Path.Combine(_root, "ias", "HD2IntegratedArmorSystem", "Runtime", "rt-1", "armor", "rig");
        Directory.CreateDirectory(rigRoot);

        Assert.Equal(DeploymentStatus.Completed,
            (await _deployment.DeployProfileAsync(profile, DeploymentMethod.Copy, DeploymentOrder.TopToBottom, game)).Status);
        Assert.True(File.Exists(Path.Combine(game, "data", "0123456789abcdef.patch_0")));
        Assert.False(File.Exists(Path.Combine(game, "bin", "HD2IndependentRig", "hero.rigbin")));
        Assert.Empty(Directory.EnumerateFiles(rigRoot));

        // 部署记录只含 data 补丁；重复部署按最新状态增量跳过。
        var record = Assert.Single((await _deployment.GetLatestDeploymentsAsync()).ToList());
        var files = (await _deployment.GetDeploymentFilesAsync(record.Id)).ToList();
        Assert.DoesNotContain(files, file => file.TargetPath.Contains("HD2IndependentRig"));
        Assert.Equal(DeploymentStatus.Completed,
            (await _deployment.DeployProfileAsync(profile, DeploymentMethod.Copy, DeploymentOrder.TopToBottom, game)).Status);
        Assert.True(File.Exists(Path.Combine(game, "data", "0123456789abcdef.patch_0")));
    }

    [Fact]
    public async Task LegacyNativeRecord_IsCleanedOnNextProfileDeploy()
    {
        // 旧版本曾把 IAS 模型 native 文件部署进游戏 bin；新行为下重新部署应把残留清理掉。
        var source = CreateNestedPackage();
        var id = await _import.ImportModAsync(source, confirmHd2Ir: (_, _) => Task.CompletedTask);
        var profile = await CreateProfile(id, [true, true]);
        var game = Path.Combine(_root, "game"); Directory.CreateDirectory(game);
        var native = Path.Combine(game, "bin", "HD2IndependentRig", "hero.rigbin");
        Directory.CreateDirectory(Path.GetDirectoryName(native)!);
        await File.WriteAllTextAsync(native, "legacy");
        var record = new DeploymentRecord
        {
            Id = Guid.NewGuid(), SessionId = Guid.NewGuid(), ProfileId = profile, ModId = id,
            Workflow = "HD2IAS", DeploymentMethod = "Copy", StartTime = DateTime.UtcNow, Status = "Completed",
            GamePath = game, DeploymentOrder = "TopToBottom", AppliedAt = DateTime.UtcNow,
            OptionsSnapshotJson = new ProfileModOptionsState { OptionToggles = [true, true] }.ToJson()
        };
        record.Files.Add(new DeploymentFile
        {
            Id = Guid.NewGuid(), DeploymentId = record.Id, ModId = id,
            SourcePath = Path.Combine(_root, "library", "src"), TargetPath = native, Method = "Copy",
            GamePath = game, SourceKey = "native:bin/HD2IndependentRig/hero.rigbin"
        });
        await _deployments.AddAsync(record);

        Assert.Equal(DeploymentStatus.Completed, (await Deploy(profile, game)).Status);
        Assert.False(File.Exists(native));
        Assert.True(File.Exists(Path.Combine(game, "data", "0123456789abcdef.patch_0")));
        var latest = Assert.Single((await _deployment.GetLatestDeploymentsAsync()).ToList());
        Assert.DoesNotContain((await _deployment.GetDeploymentFilesAsync(latest.Id)).ToList(),
            file => file.TargetPath == native);
    }

    [Fact]
    public async Task Cleanup_RegeneratesIasCompanionOnlyWhenIasDeploymentsExist()
    {
        var source = CreateNestedPackage();
        var id = await _import.ImportModAsync(source, confirmHd2Ir: (_, _) => Task.CompletedTask);
        var profile = await CreateProfile(id, [true, true]);
        var game = Path.Combine(_root, "game"); Directory.CreateDirectory(game);
        Assert.Equal(DeploymentStatus.Completed, (await Deploy(profile, game)).Status);
        Assert.Equal(1, _companion.Regenerations.Count);

        // 清理部署删掉的是游戏内补丁；上游 armor 配套必须跟着同步一次，否则 rig 留旧内容。
        await _deployment.PreDeploymentCleanupAsync();
        Assert.Equal(2, _companion.Regenerations.Count);
        Assert.Empty(await _deployment.GetLatestDeploymentsAsync());

        // 部署记录已清空、没有 IAS 部署时不再无谓生成，即使 IAS 系统仍可用。
        await _deployment.PreDeploymentCleanupAsync();
        Assert.Equal(2, _companion.Regenerations.Count);
    }

    [Fact]
    public async Task Cleanup_WithoutIasDeployments_DoesNotRegenerateCompanion()
    {
        // 非 IAS 模组部署不会产生 armor 配套；清理时即使已配置 IAS 系统也不应触发生成流程。
        var source = Path.Combine(_root, "plain-mod"); Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "0123456789abcdef.patch_0"), "patch");
        var id = await _import.ImportModAsync(source);
        var profile = await CreateProfile(id, []);
        var game = Path.Combine(_root, "game"); Directory.CreateDirectory(game);
        Assert.Equal(DeploymentStatus.Completed, (await Deploy(profile, game)).Status);
        Assert.Empty(_companion.Regenerations);

        await _deployment.PreDeploymentCleanupAsync();
        Assert.Empty(_companion.Regenerations);
        Assert.Empty(await _deployment.GetLatestDeploymentsAsync());
    }

    [Fact]
    public async Task IasModRemovedFromDeployment_RegeneratesCompanion()
    {
        var source = CreateNestedPackage();
        var id = await _import.ImportModAsync(source, confirmHd2Ir: (_, _) => Task.CompletedTask);
        var profile = await CreateProfile(id, [true, true]);
        var game = Path.Combine(_root, "game"); Directory.CreateDirectory(game);
        Assert.Equal(DeploymentStatus.Completed, (await Deploy(profile, game)).Status);
        Assert.Equal(1, _companion.Regenerations.Count);

        // 取消勾选后计划里已无 IAS 模组，但“当前已部署的 IAS 集合”变了，仍要重生成配套清掉 rig。
        var stored = (await _profiles.GetByIdAsync(profile))!;
        stored.Mods[0].Enabled = false;
        await _profiles.UpdateAsync(stored);
        Assert.Equal(DeploymentStatus.Completed, (await Deploy(profile, game)).Status);
        Assert.Equal(2, _companion.Regenerations.Count);

        // 与 IAS 无关的再次部署不重复生成。
        Assert.Equal(DeploymentStatus.Completed, (await Deploy(profile, game)).Status);
        Assert.Equal(2, _companion.Regenerations.Count);
    }

    private sealed class RecordingCompanion : HD2Mimnt.Core.Interfaces.IIasCompanionService
    {
        public List<string?> Regenerations { get; } = [];
        public bool RuntimeResolved { get; set; } = true;

        public Task<HD2Mimnt.Core.Hd2IAS.IasCompanionStatus> GetStatusAsync(CancellationToken token = default)
            => Task.FromResult(new HD2Mimnt.Core.Hd2IAS.IasCompanionStatus(
                RuntimeResolved, RuntimeResolved, null, null));

        public Task<HD2Mimnt.Core.Hd2IAS.IasCompanionResult> RegenerateAsync(string? gamePath,
            IProgress<string>? progress = null, CancellationToken token = default)
        {
            Regenerations.Add(gamePath);
            return Task.FromResult(new HD2Mimnt.Core.Hd2IAS.IasCompanionResult(0, 0, 0, string.Empty));
        }
    }

    private string CreateNestedPackage()
    {
        var rig = Path.Combine(_root, "rig-source", "bin", "HD2IndependentRig");
        Directory.CreateDirectory(rig);
        File.WriteAllText(Path.Combine(rig, "hero.rigbin"), "rig");
        var resources = Path.Combine(_root, "resources-source"); Directory.CreateDirectory(resources);
        File.WriteAllText(Path.Combine(resources, "0123456789abcdef.patch_9"), "patch");
        var outer = Path.Combine(_root, "outer"); Directory.CreateDirectory(outer);
        ZipFile.CreateFromDirectory(Path.Combine(_root, "rig-source"), Path.Combine(outer, "Hero.hd2irpack.zip"));
        var inner = Path.Combine(_root, "inner"); Directory.CreateDirectory(inner);
        ZipFile.CreateFromDirectory(resources, Path.Combine(inner, "Hero-model.zip"));
        ZipFile.CreateFromDirectory(inner, Path.Combine(outer, "Resources.zip"));
        var source = Path.Combine(_root, "Hero.zip"); ZipFile.CreateFromDirectory(outer, source);
        return source;
    }

    private async Task<Guid> CreateProfile(Guid modId, List<bool> toggles)
    {
        var profile = new Profile { Id = Guid.NewGuid(), Name = $"test-{Guid.NewGuid():N}", CreatedAt = DateTime.UtcNow, ModifiedAt = DateTime.UtcNow };
        profile.Mods.Add(new ProfileMod { ProfileId = profile.Id, ModId = modId, Enabled = true,
            OptionsJson = new ProfileModOptionsState { OptionToggles = toggles }.ToJson() });
        await _profiles.AddAsync(profile);
        return profile.Id;
    }

    private Task<DeploymentResult> Deploy(Guid profile, string game)
        => _deployment.DeployProfileAsync(profile, DeploymentMethod.Copy, DeploymentOrder.TopToBottom, game);

    public void Dispose()
    {
        _db.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }
}
