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
/// 插件操作审计窗口冒烟测试：确认 XAML 能正常加载、调用链模板可渲染，
/// 且空状态与记录列表不会同时显示。
/// </summary>
public class PluginAuditDialogTests
{
    [AvaloniaFact]
    public void Dialog_WithCallChain_RendersTracesAndIntegrity()
    {
        var service = new Mock<IPluginService>();
        var viewModel = new PluginAuditViewModel(service.Object);
        var start = new DateTime(2026, 12, 27, 9, 30, 0, DateTimeKind.Utc);
        viewModel.Initialize("plugin1", "AI 摘要示例", new[]
        {
            new PluginAuditEntry
            {
                Id = "t1", TraceId = "t1", PluginId = "plugin1", Kind = PluginAuditKinds.Ui,
                Action = "greet", Summary = "界面操作 btnRun 调用命令 greet", Status = PluginAuditStatuses.Success,
                StartedAt = start, DurationMs = 45, DetailJson = "{\"command\":\"greet\"}"
            },
            new PluginAuditEntry
            {
                Id = "c1", TraceId = "t1", ParentId = "t1", PluginId = "plugin1", Kind = PluginAuditKinds.Ai,
                Action = "ai.complete", Summary = "调用 AI（消耗 12 tokens）", Status = PluginAuditStatuses.Success,
                IsSensitive = true, IsRedacted = true, StartedAt = start.AddMilliseconds(10), DurationMs = 30,
                DetailJson = "{\"promptPreview\":\"***\"}"
            }
        }, PluginAuditIntegrity.Ok(2));

        var dialog = new PluginAuditDialog { DataContext = viewModel };
        try
        {
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            dialog.UpdateLayout();

            Assert.True(dialog.IsVisible);
            Assert.True(viewModel.HasRecords);
            Assert.Single(viewModel.Traces);
            Assert.Single(viewModel.Traces[0].Children);
            Assert.True(viewModel.IsIntegrityOk);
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
        var viewModel = new PluginAuditViewModel(service.Object);
        viewModel.Initialize("plugin1", "Empty Plugin", Array.Empty<PluginAuditEntry>(), PluginAuditIntegrity.Ok(0));

        var dialog = new PluginAuditDialog { DataContext = viewModel };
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
