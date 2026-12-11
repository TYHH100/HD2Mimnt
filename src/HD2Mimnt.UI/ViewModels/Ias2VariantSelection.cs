using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.UI.Services;

namespace HD2Mimnt.UI.ViewModels;

/// <summary>IAS 2.0 合集模组转换前统一解析目标版本：单个版本直接返回，多个版本交给浮窗选择。</summary>
public static class Ias2VariantSelection
{
    public static async Task<(Ias2Variant? Variant, bool Canceled)> ResolveAsync(
        IIas2ConversionService service, IIas2VariantPrompt? prompt, Guid modId)
    {
        var variants = await service.GetVariantsAsync(modId);
        if (variants.Count <= 1) return (null, false);
        if (prompt is null) throw new InvalidOperationException("该模组包含多个版本，但当前界面无法选择转换目标。");
        var chosen = await prompt.ChooseAsync(variants);
        return chosen is null ? (null, true) : (chosen, false);
    }
}

/// <summary>转换前置判断的结论：能不能转、给用户看什么、用哪一级通知。</summary>
public readonly record struct Ias2ConversionCheck(bool CanConvert, string Message = "", bool IsError = false);

/// <summary>
/// 右键菜单与工具栏共用的转换前置判断：识别结果不能直接转换时，把原因和下一步说清楚。
/// 只做判断不弹通知，方便单独验证。
/// </summary>
public static class Ias2ConversionGuard
{
    public static Ias2ConversionCheck Check(string name, Ias2Inspection inspection)
    {
        switch (inspection.Kind)
        {
            case Ias2InputKind.Ready:
                return new Ias2ConversionCheck(false, $"「{name}」已经是 IAS 2.0 成品，无需重复转换。");
            case Ias2InputKind.Unsupported:
                return new Ias2ConversionCheck(false, $"「{name}」无法转换：{inspection.Detail}", IsError: true);
            case Ias2InputKind.Model or Ias2InputKind.RigPack when inspection.RigPack is null:
                return new Ias2ConversionCheck(false,
                    $"「{name}」{inspection.Detail}请到「工具 → IAS 2.0 模型转换」为该模组指定骨骼包后再转换。",
                    IsError: true);
            default:
                return new Ias2ConversionCheck(true);
        }
    }
}
