using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.UI.ViewModels;
using HD2Mimnt.UI.Views;
using Moq;
using Xunit;

namespace HD2Mimnt.UITests;

/// <summary>
/// 插件运行记录窗口冒烟测试：确认 XAML 能正常加载、记录模板可渲染，
/// 且空状态与记录列表不会同时显示。
/// </summary>
public class PluginExecutionHistoryDialogTests
{
    [AvaloniaFact]
    public void Dialog_WithRecords_RendersListAndSummary()
    {
        var service = new Mock<IPluginService>();
        var viewModel = new PluginExecutionHistoryViewModel(service.Object);
        viewModel.Initialize("plugin1", "AI 摘要示例", new[]
        {
            new PluginExecutionHistory
            {
                Id = "h1", PluginId = "plugin1", Command = "summarize", Status = "Completed",
                StartTime = new DateTime(2026, 12, 27, 9, 30, 0, DateTimeKind.Utc),
                EndTime = new DateTime(2026, 12, 27, 9, 30, 1, DateTimeKind.Utc),
                Result = "这是 AI 摘要的返回内容"
            },
            new PluginExecutionHistory
            {
                Id = "h2", PluginId = "plugin1", Command = "event:mod.imported", Status = "Failed",
                StartTime = new DateTime(2026, 12, 27, 9, 31, 0, DateTimeKind.Utc),
                Error = "脚本执行失败"
            }
        });

        var dialog = new PluginExecutionHistoryDialog { DataContext = viewModel };
        try
        {
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            dialog.UpdateLayout();

            Assert.True(dialog.IsVisible);
            Assert.True(viewModel.HasRecords);
            Assert.False(viewModel.IsEmpty);
        }
        finally
        {
            dialog.DataContext = null;
            dialog.Close();
        }
    }

    [AvaloniaFact]
    public void Dialog_WithoutRecords_ShowsEmptyState()
    {
        var service = new Mock<IPluginService>();
        var viewModel = new PluginExecutionHistoryViewModel(service.Object);
        viewModel.Initialize("plugin1", "Empty Plugin", Array.Empty<PluginExecutionHistory>());

        var dialog = new PluginExecutionHistoryDialog { DataContext = viewModel };
        try
        {
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            dialog.UpdateLayout();

            Assert.True(viewModel.IsEmpty);
            Assert.False(viewModel.HasRecords);
        }
        finally
        {
            dialog.DataContext = null;
            dialog.Close();
        }
    }
}
