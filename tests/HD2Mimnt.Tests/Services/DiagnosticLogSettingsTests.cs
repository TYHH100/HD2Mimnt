using HD2Mimnt.Application.Services;
using Microsoft.Extensions.Logging;

namespace HD2Mimnt.Tests.Services;

public sealed class DiagnosticLogSettingsTests
{
    [Fact]
    public async Task Level_ShouldDefaultPersistApplyAndReset()
    {
#if DEBUG
        Assert.Equal(LogLevel.Trace, DiagnosticLogSettings.DefaultLevel);
#else
        Assert.Equal(LogLevel.Warning, DiagnosticLogSettings.DefaultLevel);
#endif
        var root = Path.Combine(Path.GetTempPath(), "HD2Mimnt-LogSettings-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new SettingsService(root);
            var options = new DiagnosticLogSettings();
            options.Attach(settings);
            Assert.Equal(DiagnosticLogSettings.DefaultLevel, options.MinimumLevel);
            // 开发版默认 Trace 放行全部级别；发布版默认 Warning 只放行 Warning 及以上。
            // 断言走内存快照 IsEnabled（即产品 filter 的唯一依据），不依赖裸工厂的 provider 行为。
            Assert.Equal(DiagnosticLogSettings.DefaultLevel <= LogLevel.Trace, options.IsEnabled(LogLevel.Trace));
            Assert.Equal(DiagnosticLogSettings.DefaultLevel <= LogLevel.Debug, options.IsEnabled(LogLevel.Debug));
            Assert.Equal(DiagnosticLogSettings.DefaultLevel <= LogLevel.Information, options.IsEnabled(LogLevel.Information));
            Assert.True(options.IsEnabled(LogLevel.Warning));
            await settings.SetSettingAsync(DiagnosticLogSettings.LevelKey, "Debug");
            Assert.True(options.IsEnabled(LogLevel.Debug));
            var reopened = new DiagnosticLogSettings();
            reopened.Attach(new SettingsService(root));
            Assert.Equal(LogLevel.Debug, reopened.MinimumLevel);
            await settings.SetSettingAsync(DiagnosticLogSettings.LevelKey, "None");
            Assert.False(options.IsEnabled(LogLevel.Critical));
            await settings.ResetCategoryAsync("Diagnostics");
            Assert.Equal(DiagnosticLogSettings.DefaultLevel, options.MinimumLevel);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
