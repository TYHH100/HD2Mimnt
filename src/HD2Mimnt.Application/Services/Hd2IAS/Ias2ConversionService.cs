using System.Text.Json;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.Core.Interfaces;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// IAS 2.0 模型转换：扫描/识别留在主程序，读取补丁、重定向与打包交给 Worker 独立进程。
/// 成品是普通 HD2MM 模型 ZIP，导入库后自动打 IAS2 标记。
/// </summary>
public sealed class Ias2ConversionService : IIas2ConversionService
{
    private readonly IIas2Converter _converter;
    private readonly ModService _mods;
    private readonly ProfileService _profiles;
    private readonly SettingsService _settings;
    private readonly TaskService _tasks;
    private readonly IHd2ClVariantPlanner _variants;

    public Ias2ConversionService(IIas2Converter converter, ModService mods, ProfileService profiles,
        SettingsService settings, TaskService tasks, IHd2ClVariantPlanner variants)
    {
        _converter = converter;
        _mods = mods;
        _profiles = profiles;
        _settings = settings;
        _tasks = tasks;
        _variants = variants;
    }

    public async Task<IReadOnlyList<Ias2Candidate>> GetCandidatesAsync(CancellationToken token = default)
    {
        var mods = (await _mods.GetAllModsAsync(token)).ToList();
        return await Task.Run(() =>
        {
            var result = new List<Ias2Candidate>();
            foreach (var mod in mods)
            {
                token.ThrowIfCancellationRequested();
                if (!Directory.Exists(mod.Path)) continue;
                var inspection = _converter.Inspect(mod.Path, token);
                if (inspection.Kind == Ias2InputKind.Unsupported) continue;
                result.Add(new Ias2Candidate(mod.Id, mod.Name, mod.Path, inspection.Kind,
                    inspection.Detail, inspection.Groups, inspection.RigPack));
            }
            return (IReadOnlyList<Ias2Candidate>)result;
        }, token);
    }

    public async Task<Ias2Inspection> InspectAsync(Guid modId, CancellationToken token = default)
    {
        var mod = await _mods.GetModByIdAsync(modId, token)
                  ?? throw new InvalidOperationException("模组不存在：" + modId);
        if (!Directory.Exists(mod.Path)) throw new InvalidOperationException("模组目录不存在：" + mod.Path);
        return await Task.Run(() => _converter.Inspect(mod.Path, token), token);
    }

    public async Task<IReadOnlyList<Ias2Variant>> GetVariantsAsync(Guid modId, CancellationToken token = default)
    {
        var mod = await _mods.GetModByIdAsync(modId, token)
                  ?? throw new InvalidOperationException("模组不存在：" + modId);
        if (!Directory.Exists(mod.Path)) throw new InvalidOperationException("模组目录不存在：" + mod.Path);
        return await Task.Run(() => (IReadOnlyList<Ias2Variant>)_variants.PlanExclusive(mod.Path)
            .Select(plan => new Ias2Variant(plan.Id, VariantTitle(mod.Name, plan.Name), plan.Folders)).ToList(), token);
    }

    /// <summary>
    /// 版本名以模组名为准。补丁规划只能拿到组件目录名（<c>components/0</c> → <c>0</c>、
    /// <c>LuaExtracted</c> → <c>LuaExtracted</c>），直接当产品名会得到「0 Patch」。
    /// 互斥外观选项的标签（<c> · 戴口球</c>）保留，方便在列表里区分版本。
    /// </summary>
    internal static string VariantTitle(string modName, string planName)
    {
        if (string.IsNullOrWhiteSpace(modName)) return planName;
        var name = modName.Trim();
        if (planName.StartsWith(name, StringComparison.Ordinal)) return planName;
        var index = planName.IndexOf(" · ", StringComparison.Ordinal);
        return index < 0 ? name : name + planName[index..];
    }

    public async Task<Ias2ConversionResult> ConvertAsync(Guid modId, IReadOnlyList<string>? componentFolders = null,
        string? productName = null, string? rigPackPath = null, IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        var mod = await PrepareAsync(modId, componentFolders, token);
        var work = CreateWorkDirectory();
        var output = Path.Combine(work, "package");
        try
        {
            var artifact = await BuildAsync(mod, componentFolders, productName, rigPackPath, output,
                packageAsZip: false, progress, token);
            progress?.Report("导入管理器库…");
            var imported = await _mods.ImportModAsync(artifact.OutputPath, token);
            await _mods.AddTagAsync(imported, Ias2ProductTag.Value, token);
            Guid? profileId = null;
            var sourceDisabled = false;
            var current = await _profiles.GetActiveProfileAsync(token);
            if (current is not null)
            {
                profileId = current.Id;
                await _profiles.AddModToProfileAsync(current.Id, imported, token);
                await _profiles.SetModEnabledAsync(current.Id, imported, true, token);
                await _profiles.SetModEnabledAsync(current.Id, mod.Id, false, token);
                sourceDisabled = true;
            }
            progress?.Report(current is null
                ? "已导入模组库（当前没有配置文件，未禁用源模组）"
                : "已导入、加入当前配置并禁用源模组");
            return new Ias2ConversionResult(imported, artifact.Name, profileId, sourceDisabled, artifact.Notes);
        }
        finally
        {
            DeleteWorkDirectory(work);
        }
    }

    public async Task<Ias2ExportResult> ExportAsync(Guid modId, string outputDirectory,
        IReadOnlyList<string>? componentFolders = null, string? productName = null, string? rigPackPath = null,
        IProgress<string>? progress = null, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
            throw new ArgumentException("请选择导出目录。", nameof(outputDirectory));
        var mod = await PrepareAsync(modId, componentFolders, token);
        var work = CreateWorkDirectory();
        var output = Path.Combine(work, "package");
        try
        {
            var artifact = await BuildAsync(mod, componentFolders, productName, rigPackPath, output,
                packageAsZip: true, progress, token);
            Directory.CreateDirectory(outputDirectory);
            var name = artifact.Name.EndsWith('▲') ? artifact.Name : artifact.Name + "▲";
            var target = Path.Combine(outputDirectory, name + ".zip");
            File.Copy(artifact.OutputPath, target, overwrite: true);
            progress?.Report("已导出压缩包：" + target);
            return new Ias2ExportResult(name, target, artifact.Notes);
        }
        finally
        {
            DeleteWorkDirectory(work);
        }
    }

    private async Task<Mod> PrepareAsync(Guid modId, IReadOnlyList<string>? componentFolders, CancellationToken token)
    {
        var mod = await _mods.GetModByIdAsync(modId, token)
                  ?? throw new InvalidOperationException("模组不存在：" + modId);
        if (!Directory.Exists(mod.Path)) throw new InvalidOperationException("模组目录不存在：" + mod.Path);
        if (string.IsNullOrWhiteSpace(_settings.GetEffectiveGamePath()))
            throw new InvalidOperationException("未检测到游戏安装目录，无法读取原版装备与骨架。");
        if (componentFolders is { Count: 0 })
            throw new InvalidOperationException("当前模组选项没有选中任何文件，无法转换。");
        return mod;
    }

    /// <param name="packageAsZip">
    /// 直接入库时为 false：成品写成文件夹，省掉压缩再解压这一趟；导出压缩包时才打包。
    /// </param>
    private async Task<Ias2ArtifactResult> BuildAsync(Mod mod, IReadOnlyList<string>? components,
        string? productName, string? rigPackPath, string output, bool packageAsZip,
        IProgress<string>? progress, CancellationToken token)
    {
        var gameRoot = _settings.GetEffectiveGamePath()
                       ?? throw new InvalidOperationException("未检测到游戏安装目录，无法读取原版装备与骨架。");
        var dataRoot = Path.Combine(gameRoot, "data");
        var pack = rigPackPath ?? _converter.Inspect(mod.Path, token).RigPack;
        var arguments = new Dictionary<string, string>
        {
            ["ModPath"] = mod.Path,
            ["Name"] = productName ?? mod.Name,
            ["Author"] = mod.Author ?? string.Empty,
            ["GameDataRoot"] = Directory.Exists(dataRoot) ? dataRoot : gameRoot,
            ["OutputDirectory"] = output,
            ["PackageAsZip"] = packageAsZip ? "true" : "false"
        };
        if (pack is not null) arguments["RigPackPath"] = pack;
        if (components is { Count: > 0 }) arguments["Components"] = string.Join('|', components);
        // 卡片图跟着成品走：转换后原模组会被禁用，成品没有图会让用户以为内容丢了。
        if (ResolveThumbnail(mod) is { } thumbnail) arguments["ThumbnailPath"] = thumbnail;
        var outcome = await _tasks.RunProcessTaskAsync(
            $"转换「{productName ?? mod.Name}」为 IAS 2.0 模型",
            "Ias2Conversion",
            arguments,
            new ProgressBridge(progress),
            cancellationToken: token);
        if (outcome.Task?.Status is HD2Mimnt.Core.Entities.TaskStatus.Cancelled
            or HD2Mimnt.Core.Entities.TaskStatus.ForceTerminated)
            throw new OperationCanceledException(token);
        if (outcome.Task?.Status != HD2Mimnt.Core.Entities.TaskStatus.Completed || string.IsNullOrEmpty(outcome.Data))
            throw new InvalidOperationException(outcome.Task?.Errors.FirstOrDefault()
                ?? outcome.Task?.Message ?? "IAS 2.0 转换失败。");
        return JsonSerializer.Deserialize<Ias2ArtifactResult>(outcome.Data)
               ?? throw new InvalidOperationException("IAS 2.0 转换结果无效。");
    }

    /// <summary>管理器记录的卡片图；库里存的是相对路径时按模组目录补全。</summary>
    private static string? ResolveThumbnail(Mod mod)
    {
        var path = mod.ThumbnailPath;
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (!Path.IsPathRooted(path)) path = Path.Combine(mod.Path, path);
        return File.Exists(path) ? path : null;
    }

    private static string CreateWorkDirectory()
    {
        var work = Path.Combine(Path.GetTempPath(), "HD2Mimnt-IAS2", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        return work;
    }

    private static void DeleteWorkDirectory(string work)
    {
        try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class ProgressBridge(IProgress<string>? target) : IProgress<TaskProgress>
    {
        public void Report(TaskProgress value)
        {
            if (target is null || string.IsNullOrWhiteSpace(value.Stage)) return;
            try { target.Report(value.Stage); } catch { }
        }
    }
}
