using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;

namespace HD2Mimnt.UI.Services;

/// <summary>
/// 合集模组转换前的版本选择浮窗。HD2CL 与 IAS 2.0 的版本结构不同（组件目录 vs 补丁组），
/// 但交互一致，这里只保留一份界面代码，由调用方给出名称与说明的取法。
/// </summary>
internal static class VariantPickerDialog
{
    public static async Task<T?> ShowAsync<T>(Window? owner, string message, string primaryButton,
        IReadOnlyList<T> items, Func<T, (string Title, string Detail)> describe) where T : class
    {
        if (owner is null || items.Count == 0) return null;
        var list = new ListBox
        {
            ItemsSource = items,
            SelectedIndex = 0,
            MaxHeight = 320,
            ItemTemplate = new FuncDataTemplate<T>((item, _) => new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock
                    {
                        Text = describe(item).Title,
                        FontWeight = FontWeight.SemiBold,
                        TextWrapping = TextWrapping.Wrap
                    },
                    new TextBlock
                    {
                        Text = describe(item).Detail,
                        FontSize = 11,
                        TextWrapping = TextWrapping.Wrap,
                        Opacity = 0.7
                    }
                }
            }, supportsRecycling: false)
        };
        var content = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                list
            }
        };
        var dialog = new FAContentDialog
        {
            Title = "选择转换版本",
            Content = content,
            PrimaryButtonText = primaryButton,
            CloseButtonText = "取消",
            DefaultButton = FAContentDialogButton.Primary
        };
        return await dialog.ShowAsync(owner) == FAContentDialogResult.Primary
            ? list.SelectedItem as T
            : null;
    }
}
