using HD2Mimnt.Core.Entities;

namespace HD2Mimnt.Application.Services;

public partial class ModService
{
    /// <summary>按目录标识符补扫系统标签的结果；Changes 记录每个实际补标模组的名称与新增标签。</summary>
    public sealed record SystemTagRefreshResult(int Scanned, int Updated, IReadOnlyList<string> Changes);

    /// <summary>
    /// 为库中已有模组补扫系统标识符。只追加缺失标签，不删除用户或其它系统已有的标签；
    /// 目录不存在时跳过，保持内容缺失模组的既有身份供原位修复。
    /// </summary>
    public async Task<SystemTagRefreshResult> RefreshSystemTagsAsync(
        CancellationToken cancellationToken = default, bool raiseChanged = true)
    {
        var mods = (await _modRepository.GetAllAsync(cancellationToken)).ToList();
        var changes = new List<string>();
        foreach (var mod in mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(mod.Path) || !Directory.Exists(mod.Path)) continue;

            var detected = ModSystemTagDetector.Detect(mod.Path);
            var missing = detected
                .Where(tag => !mod.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (missing.Count == 0) continue;

            mod.Tags.AddRange(missing);
            mod.ModifiedAt = DateTime.UtcNow;
            await _modRepository.UpdateAsync(mod, cancellationToken);
            changes.Add($"{mod.Name}: {string.Join(" / ", missing)}");
        }

        if (changes.Count > 0 && raiseChanged) RaiseModsChanged();
        return new SystemTagRefreshResult(mods.Count, changes.Count, changes);
    }
}
