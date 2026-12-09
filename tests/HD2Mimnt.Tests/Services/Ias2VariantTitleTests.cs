using HD2Mimnt.Application.Services;

namespace HD2Mimnt.Tests.Services;

/// <summary>
/// IAS 2.0 产品名必须沿用源模组名。补丁规划只能拿到组件目录名（<c>components/0</c> → <c>0</c>），
/// 直接当产品名会变成「0 Patch」。
/// </summary>
public sealed class Ias2VariantTitleTests
{
    [Theory]
    [InlineData("黑丝龙娘 Airi", "0", "黑丝龙娘 Airi")]
    [InlineData("黑丝龙娘 Airi", "LuaExtracted", "黑丝龙娘 Airi")]
    [InlineData("黑丝龙娘 Airi", "base", "黑丝龙娘 Airi")]
    public void ComponentFolderName_IsReplacedByModName(string modName, string planName, string expected)
        => Assert.Equal(expected, Ias2ConversionService.VariantTitle(modName, planName));

    [Theory]
    [InlineData("ICHIGO简化版", "ICHIGO简化版 · 戴口球", "ICHIGO简化版 · 戴口球")]
    [InlineData("黑丝龙娘 Airi", "0 · 2K + 穿鞋", "黑丝龙娘 Airi · 2K + 穿鞋")]
    [InlineData("黑丝龙娘 Airi", "base · 黑灰色", "黑丝龙娘 Airi · 黑灰色")]
    public void ExclusiveLabel_IsKept(string modName, string planName, string expected)
        => Assert.Equal(expected, Ias2ConversionService.VariantTitle(modName, planName));

    [Fact]
    public void MissingModName_FallsBackToPlanName()
        => Assert.Equal("0", Ias2ConversionService.VariantTitle("  ", "0"));
}
