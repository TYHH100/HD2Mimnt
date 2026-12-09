using Avalonia.Controls;
using HD2Mimnt.Core.Hd2IAS;

namespace HD2Mimnt.UI.Services;

/// <summary>IAS 2.0 合集模组存在多个可转换版本时，让用户选择要转换哪一个。</summary>
public interface IIas2VariantPrompt
{
    Task<Ias2Variant?> ChooseAsync(IReadOnlyList<Ias2Variant> variants);
}

public sealed class Ias2VariantPromptService : IIas2VariantPrompt
{
    private Window? _owner;

    public void SetOwner(Window owner) => _owner = owner;

    public Task<Ias2Variant?> ChooseAsync(IReadOnlyList<Ias2Variant> variants)
        => VariantPickerDialog.ShowAsync(_owner, "该模组包含多个可转换版本，请选择要转换的一个。", "转换所选版本",
            variants, variant => (variant.Name, $"{variant.Folders.Count} 个组件"));
}
