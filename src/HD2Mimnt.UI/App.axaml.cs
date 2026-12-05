using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using HD2Mimnt.Application.Services;
using HD2Mimnt.UI.Services;

namespace HD2Mimnt.UI;

public partial class App : Avalonia.Application
{
    public static IServiceProvider? ServiceProvider { get; private set; }
    private RuntimeMetricsWriter? _runtimeMetricsWriter;
    private static WindowIcon? _appIcon;
    private StorageSettingsService? _startupStorage;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _ = InitializeDesktopAsync(desktop);
        }
        base.OnFrameworkInitializationCompleted();
    }

    internal static WindowIcon? TryGetAppIcon()
    {
        if (_appIcon == null)
        {
            try
            {
                using var stream = AssetLoader.Open(new Uri("avares://HD2Mimnt.UI/Assets/app.ico"));
                _appIcon = new WindowIcon(stream);
            }
            catch
            {
                // 资产缺失时不阻塞启动
            }
        }

        return _appIcon;
    }
}
