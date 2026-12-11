using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.UI.Services;
using HD2Mimnt.UI.ViewModels;
using Xunit;

namespace HD2Mimnt.Tests.ViewModels;

public class Ias2VariantSelectionTests
{
    [Fact]
    public async Task Resolve_SingleVariant_SkipsPrompt()
    {
        var service = new FakeConversionService([new Ias2Variant("all", "模型", [])]);
        var prompt = new FakePrompt(null);

        var (variant, canceled) = await Ias2VariantSelection.ResolveAsync(service, prompt, Guid.NewGuid());

        Assert.False(canceled);
        Assert.Null(variant);
        Assert.Equal(0, prompt.Calls);
    }

    [Fact]
    public async Task Resolve_MultipleVariants_ReturnsChosen()
    {
        var chosen = new Ias2Variant("all#2", "卡提希娅 · 2K + 穿鞋", ["A", "B"]);
        var service = new FakeConversionService([new Ias2Variant("all#1", "卡提希娅 · 4K + 穿鞋", ["A"]), chosen]);
        var prompt = new FakePrompt(chosen);

        var (variant, canceled) = await Ias2VariantSelection.ResolveAsync(service, prompt, Guid.NewGuid());

        Assert.False(canceled);
        Assert.Same(chosen, variant);
        Assert.Equal(1, prompt.Calls);
    }

    [Fact]
    public async Task Resolve_MultipleVariants_CancelReturnsCanceled()
    {
        var service = new FakeConversionService([new Ias2Variant("a", "A", []), new Ias2Variant("b", "B", [])]);
        var prompt = new FakePrompt(null);

        var (variant, canceled) = await Ias2VariantSelection.ResolveAsync(service, prompt, Guid.NewGuid());

        Assert.True(canceled);
        Assert.Null(variant);
    }

    [Fact]
    public async Task Resolve_MultipleVariants_WithoutPromptThrows()
    {
        var service = new FakeConversionService([new Ias2Variant("a", "A", []), new Ias2Variant("b", "B", [])]);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Ias2VariantSelection.ResolveAsync(service, null, Guid.NewGuid()));
    }

    [Fact]
    public void Check_OrdinaryAllowsConversion()
    {
        var check = Ias2ConversionGuard.Check("黑丝龙娘", new Ias2Inspection(Ias2InputKind.Ordinary, "普通替换。", 2));

        Assert.True(check.CanConvert);
        Assert.False(check.IsError);
    }

    [Fact]
    public void Check_RigPackWithArchiveAllowsConversion()
    {
        var check = Ias2ConversionGuard.Check("Airi",
            new Ias2Inspection(Ias2InputKind.RigPack, "含成品骨骼包。", 1, @"C:\mods\a.hd2irpack.zip"));

        Assert.True(check.CanConvert);
    }

    [Fact]
    public void Check_ReadyReportsInfoWithoutError()
    {
        var check = Ias2ConversionGuard.Check("成品", new Ias2Inspection(Ias2InputKind.Ready, "已经是成品。", 1));

        Assert.False(check.CanConvert);
        Assert.False(check.IsError);
        Assert.Contains("已经是 IAS 2.0 成品", check.Message);
    }

    [Fact]
    public void Check_UnsupportedCarriesDetail()
    {
        var check = Ias2ConversionGuard.Check("纯材质",
            new Ias2Inspection(Ias2InputKind.Unsupported, "包内没有护甲模型 Unit。", 0));

        Assert.False(check.CanConvert);
        Assert.True(check.IsError);
        Assert.Contains("包内没有护甲模型 Unit。", check.Message);
    }

    [Fact]
    public void Check_ModelWithoutRigPackPointsAtToolsPage()
    {
        var check = Ias2ConversionGuard.Check("Airi",
            new Ias2Inspection(Ias2InputKind.Model, "模型使用私有部件编号，需要配套骨骼包才能绑定。", 1));

        Assert.False(check.CanConvert);
        Assert.True(check.IsError);
        Assert.Contains("IAS 2.0 模型转换", check.Message);
    }

    private sealed class FakePrompt(Ias2Variant? result) : IIas2VariantPrompt
    {
        public int Calls { get; private set; }

        public Task<Ias2Variant?> ChooseAsync(IReadOnlyList<Ias2Variant> variants)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }

    private sealed class FakeConversionService(IReadOnlyList<Ias2Variant> variants) : IIas2ConversionService
    {
        public Task<IReadOnlyList<Ias2Candidate>> GetCandidatesAsync(CancellationToken token = default)
            => Task.FromResult<IReadOnlyList<Ias2Candidate>>([]);

        public Task<Ias2Inspection> InspectAsync(Guid modId, CancellationToken token = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<Ias2Variant>> GetVariantsAsync(Guid modId, CancellationToken token = default)
            => Task.FromResult(variants);

        public Task<Ias2ConversionResult> ConvertAsync(Guid modId, IReadOnlyList<string>? componentFolders = null,
            string? productName = null, string? rigPackPath = null, IProgress<string>? progress = null,
            CancellationToken token = default)
            => throw new NotSupportedException();

        public Task<Ias2ExportResult> ExportAsync(Guid modId, string outputDirectory,
            IReadOnlyList<string>? componentFolders = null, string? productName = null, string? rigPackPath = null,
            IProgress<string>? progress = null, CancellationToken token = default)
            => throw new NotSupportedException();
    }
}
