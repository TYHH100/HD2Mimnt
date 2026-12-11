using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.UI.Services;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>
/// IAS 2.0 批量转换：先逐个识别能不能转、确认版本（多版本弹浮窗），再并发执行。
/// 单个 Worker 的峰值内存约 1 GB，因此限制同时运行的数量，避免多开把内存打满。
/// </summary>
public static class Ias2BatchConversion
{
    private const int MaxConcurrent = 2;

    public sealed record Item(Guid ModId, string DisplayName);

    public sealed record Summary(int Total, int Succeeded, int Skipped, int Failed)
    {
        public string Describe()
        {
            var head = Failed == 0 && Skipped == 0
                ? $"已生成 {Succeeded} 个 IAS 2.0 模型。"
                : $"IAS 2.0 批量转换：成功 {Succeeded} 个，跳过 {Skipped} 个，失败 {Failed} 个。";
            return head;
        }
    }

    public static async Task<Summary> RunAsync(IIas2ConversionService service, IIas2VariantPrompt? prompt,
        IReadOnlyList<Item> items, Action<string> report, CancellationToken token = default)
    {
        var targets = new List<(Item Item, Ias2Variant? Variant, string? RigPack)>();
        var skipped = 0;
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            Ias2Inspection inspection;
            try
            {
                inspection = await service.InspectAsync(item.ModId, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                skipped++;
                report($"「{item.DisplayName}」无法识别：{ex.Message}");
                continue;
            }
            var check = Ias2ConversionGuard.Check(item.DisplayName, inspection);
            if (!check.CanConvert)
            {
                skipped++;
                report(check.Message);
                continue;
            }
            var (variant, canceled) = await Ias2VariantSelection.ResolveAsync(service, prompt, item.ModId);
            if (canceled)
            {
                skipped++;
                report($"已跳过「{item.DisplayName}」。");
                continue;
            }
            targets.Add((item, variant, inspection.RigPack));
        }

        using var gate = new SemaphoreSlim(Math.Max(1, Math.Min(MaxConcurrent, targets.Count)));
        var failed = 0;
        await Task.WhenAll(targets.Select(async target =>
        {
            await gate.WaitAsync(token);
            try
            {
                var result = await service.ConvertAsync(target.Item.ModId, target.Variant?.Folders,
                    target.Variant?.Name, target.RigPack, token: token);
                report($"已生成「{result.Name}」。");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failed);
                report($"「{target.Item.DisplayName}」转换失败：{ex.Message}");
            }
            finally
            {
                gate.Release();
            }
        }));
        return new Summary(items.Count, targets.Count - failed, skipped, failed);
    }
}
