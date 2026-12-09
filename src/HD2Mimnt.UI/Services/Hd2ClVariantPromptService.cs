using Avalonia.Controls;
using HD2Mimnt.Core.Hd2IAS;

namespace HD2Mimnt.UI.Services;

/// <summary>合集模组存在多个可转换版本时，让用户选择要转换哪一个。</summary>
public interface IHd2ClVariantPrompt
{
    Task<Hd2ClVariant?> ChooseAsync(IReadOnlyList<Hd2ClVariant> variants);
}

public sealed class Hd2ClVariantPromptService : IHd2ClVariantPrompt
{
    private Window? _owner;

    public void SetOwner(Window owner) => _owner = owner;

    public Task<Hd2ClVariant?> ChooseAsync(IReadOnlyList<Hd2ClVariant> variants)
        => VariantPickerDialog.ShowAsync(_owner, "该模组包含多个可转换版本，请选择要转换的一个。", "转换所选版本",
            variants, variant => (variant.Name, string.IsNullOrWhiteSpace(variant.Description)
                ? $"{variant.ComponentFolders.Count} 个组件"
                : $"{variant.Description} · {variant.ComponentFolders.Count} 个组件"));
}
