using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.UI.Services;
using HD2Mimnt.UI.ViewModels;
using Xunit;

namespace HD2Mimnt.Tests.ViewModels;

public class Ias2BatchConversionTests
{
    [Fact]
    public async Task Run_SkipsCanceledAndConvertsRest_WithinConcurrencyLimit()
    {
        var service = new FakeConversionService(skipMod: Mod(2));
        var items = Enumerable.Range(1, 4).Select(index => new Ias2BatchConversion.Item(Mod(index), "模组" + index)).ToList();

        var summary = await Ias2BatchConversion.RunAsync(service, new FakePrompt(), items, _ => { });

        Assert.Equal(4, summary.Total);
        Assert.Equal(3, summary.Succeeded);
        Assert.Equal(1, summary.Skipped);
        Assert.Equal(0, summary.Failed);
        Assert.Equal(3, service.Calls);
        Assert.InRange(service.MaxConcurrency, 1, 2);
    }

    [Fact]
    public async Task Run_SkipsModsThatCannotConvert()
    {
        var service = new FakeConversionService(
            unsupportedMod: Mod(1), readyMod: Mod(2), noRigPackMod: Mod(3));
        var items = Enumerable.Range(1, 4).Select(index => new Ias2BatchConversion.Item(Mod(index), "模组" + index)).ToList();
        var reports = new List<string>();

        var summary = await Ias2BatchConversion.RunAsync(service, new FakePrompt(), items, reports.Add);

        Assert.Equal(1, summary.Succeeded);
        Assert.Equal(3, summary.Skipped);
        Assert.Equal(0, summary.Failed);
        Assert.Equal(1, service.Calls);
        Assert.Contains(reports, line => line.Contains("包内没有护甲模型 Unit"));
        Assert.Contains(reports, line => line.Contains("已经是 IAS 2.0 成品"));
        Assert.Contains(reports, line => line.Contains("IAS 2.0 模型转换"));
    }

    [Fact]
    public async Task Run_CountsFailuresAndKeepsGoing()
    {
        var service = new FakeConversionService(failMod: Mod(1));
        var items = Enumerable.Range(1, 3).Select(index => new Ias2BatchConversion.Item(Mod(index), "模组" + index)).ToList();

        var summary = await Ias2BatchConversion.RunAsync(service, new FakePrompt(), items, _ => { });

        Assert.Equal(2, summary.Succeeded);
        Assert.Equal(1, summary.Failed);
        Assert.Contains("失败 1 个", summary.Describe());
    }

    private static Guid Mod(int index) => Guid.Parse($"00000000-0000-0000-0000-{index:D12}");

    private sealed class FakePrompt : IIas2VariantPrompt
    {
        // 只有一个版本时不弹浮窗；返回 null 也不会被调用。
        public Task<Ias2Variant?> ChooseAsync(IReadOnlyList<Ias2Variant> variants) => Task.FromResult<Ias2Variant?>(null);
    }

    private sealed class FakeConversionService(Guid? skipMod = null, Guid? failMod = null,
        Guid? unsupportedMod = null, Guid? readyMod = null, Guid? noRigPackMod = null) : IIas2ConversionService
    {
        private int _active;
        public int Calls { get; private set; }
        public int MaxConcurrency { get; private set; }

        public Task<IReadOnlyList<Ias2Candidate>> GetCandidatesAsync(CancellationToken token = default)
            => Task.FromResult<IReadOnlyList<Ias2Candidate>>([]);

        public Task<Ias2Inspection> InspectAsync(Guid modId, CancellationToken token = default)
            => Task.FromResult(modId == unsupportedMod
                ? new Ias2Inspection(Ias2InputKind.Unsupported, "包内没有护甲模型 Unit。", 0)
                : modId == readyMod
                    ? new Ias2Inspection(Ias2InputKind.Ready, "已经是 IAS 2.0 成品，无需重复转换。", 1)
                    : modId == noRigPackMod
                        ? new Ias2Inspection(Ias2InputKind.Model, "模型使用私有部件编号，需要配套骨骼包才能绑定。", 1)
                        : new Ias2Inspection(Ias2InputKind.Ordinary, "普通护甲替换。", 2));

        public Task<IReadOnlyList<Ias2Variant>> GetVariantsAsync(Guid modId, CancellationToken token = default)
        {
            // 被跳过的模组给出两个版本，模拟用户在选择浮窗里点取消。
            IReadOnlyList<Ias2Variant> variants = modId == skipMod
                ? [new Ias2Variant("a", "A", []), new Ias2Variant("b", "B", [])]
                : [new Ias2Variant("all", "模型", [])];
            return Task.FromResult(variants);
        }

        public async Task<Ias2ConversionResult> ConvertAsync(Guid modId, IReadOnlyList<string>? componentFolders = null,
            string? productName = null, string? rigPackPath = null, IProgress<string>? progress = null,
            CancellationToken token = default)
        {
            Calls++;
            var active = Interlocked.Increment(ref _active);
            MaxConcurrency = Math.Max(MaxConcurrency, active);
            try
            {
                await Task.Delay(30, token);
                if (modId == failMod) throw new InvalidOperationException("模拟失败");
                return new Ias2ConversionResult(modId, productName ?? "模型", null, false);
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public Task<Ias2ExportResult> ExportAsync(Guid modId, string outputDirectory,
            IReadOnlyList<string>? componentFolders = null, string? productName = null, string? rigPackPath = null,
            IProgress<string>? progress = null, CancellationToken token = default)
            => throw new NotSupportedException();
    }
}
