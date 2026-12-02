using CommunityToolkit.Mvvm.Input;
using HD2Mimnt.Application.Services;

namespace HD2Mimnt.UI.ViewModels;

public partial class LibraryViewModel
{
    public TextureDownscaleViewModel? TextureDownscale { get; }

    /// <summary>纹理降采样属实验功能，默认关闭；右键菜单与命令都以此为准。</summary>
    public bool IsTextureDownscaleEnabled =>
        _settingsService?.GetSetting(SettingKeys.TextureDownscaleEnabled, false) == true;

    [RelayCommand]
    private Task DownscaleTexturesAsync(ModItemViewModel? mod)
    {
        // 菜单已按开关过滤；这里兜底，避免开关关闭后残留的入口仍能改写模组文件。
        if (mod is null || TextureDownscale is null || !IsTextureDownscaleEnabled) return Task.CompletedTask;
        return TextureDownscale.OpenAsync(mod.Id);
    }
}
