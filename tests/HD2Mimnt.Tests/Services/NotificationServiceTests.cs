using Microsoft.Extensions.Logging;
using HD2Mimnt.Application.Services;

namespace HD2Mimnt.Tests.Services;

public sealed class NotificationServiceTests
{
    [Fact]
    public void Remove_Should_Remove_Notification_From_Service()
    {
        var service = new NotificationService();
        service.ShowInfo("message", "title", durationMs: 0);

        var notification = Assert.Single(service.GetRecentNotifications());
        service.Remove(notification.Id);

        Assert.Empty(service.GetRecentNotifications());
        Assert.Equal(0, service.GetUnreadCount());
    }

    [Fact]
    public async Task TimedNotification_Should_Be_Removed_After_Duration()
    {
        var service = new NotificationService();
        service.ShowInfo("temporary", durationMs: 40);

        await Task.Delay(160);

        Assert.Empty(service.GetRecentNotifications());
    }

    [Fact]
    public void DuplicateMessages_Should_Be_Coalesced_Within_Window()
    {
        var service = new NotificationService();
        service.ShowWarning("same", "warning", durationMs: 0);
        service.ShowWarning("same", "warning", durationMs: 0);

        Assert.Single(service.GetRecentNotifications());
    }

    [Fact]
    public void SuccessAndInfoMessages_WithSameText_ShouldNotBeCoalesced()
    {
        var service = new NotificationService();
        var added = 0;
        service.NotificationAdded += (_, _) => added++;

        service.ShowSuccess("已自动增量部署：新增 0、更新 1、移动 0、删除 0 个文件。", "自动增量部署");
        service.ShowSuccess("已自动增量部署：新增 0、更新 1、移动 0、删除 0 个文件。", "自动增量部署");
        service.ShowInfo("same info", "info");
        service.ShowInfo("same info", "info");

        Assert.Equal(4, added);
        Assert.Equal(4, service.GetRecentNotifications().Count());
    }

    [Fact]
    public void ShowWithNavigation_ShouldExposeTargetAndAction()
    {
        var service = new NotificationService();
        service.ShowWithNavigation(NotificationLevel.Warning, "invalid", "打开设置", NotificationNavigationTarget.Settings);

        var notification = Assert.Single(service.GetRecentNotifications());
        Assert.True(notification.HasAction);
        Assert.Equal(NotificationNavigationTarget.Settings, notification.NavigationTarget);
    }

    /// <summary>通知只有内存面板，重启后丢失；所有级别都写日志，便于核对消息是否实际发出。</summary>
    [Fact]
    public void AllNotifications_Should_Be_Logged()
    {
        var logger = new RecordingLogger();
        var service = new NotificationService(logger);

        service.ShowInfo("info", "i", durationMs: 0);
        service.ShowSuccess("success", "s", durationMs: 0);
        service.ShowWarning("careful", "warn", durationMs: 0);
        service.ShowError("boom", "err", durationMs: 0);

        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("warn：", warning.Message);
        Assert.Contains("careful", warning.Message);
        var error = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("err：", error.Message);
        Assert.Contains("boom", error.Message);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("i：info"));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("s：success"));
    }

    private sealed class RecordingLogger : ILogger<NotificationService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
