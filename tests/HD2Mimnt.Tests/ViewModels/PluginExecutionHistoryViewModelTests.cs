using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.UI.ViewModels;
using Moq;
using Xunit;

namespace HD2Mimnt.Tests.ViewModels;

public class PluginExecutionHistoryViewModelTests
{
    private readonly Mock<IPluginService> _pluginService = new();

    private static PluginExecutionHistory CreateRecord(
        string command = "summarize",
        string status = "Completed",
        DateTime? start = null,
        DateTime? end = null,
        string? result = "摘要结果",
        string? error = null) => new()
    {
        Id = Guid.NewGuid().ToString(),
        PluginId = "plugin1",
        Command = command,
        StartTime = start ?? new DateTime(2026, 12, 27, 9, 30, 0, DateTimeKind.Utc),
        EndTime = end ?? new DateTime(2026, 12, 27, 9, 30, 1, 200, DateTimeKind.Utc),
        Status = status,
        Result = result,
        Error = error
    };

    [Fact]
    public void Initialize_MapsRecordsAndSummary()
    {
        var viewModel = new PluginExecutionHistoryViewModel(_pluginService.Object);

        viewModel.Initialize("plugin1", "AI 摘要示例", new[]
        {
            CreateRecord(),
            CreateRecord(command: "event:mod.imported", result: null),
            CreateRecord(command: "scan", status: "Failed", result: null, error: "找不到模组")
        });

        Assert.Equal("AI 摘要示例", viewModel.PluginName);
        Assert.Equal(3, viewModel.TotalCount);
        Assert.Equal(2, viewModel.SuccessCount);
        Assert.Equal(1, viewModel.FailedCount);
        Assert.False(viewModel.IsEmpty);
        Assert.True(viewModel.HasRecords);
        Assert.Contains("3", viewModel.SummaryText);

        var first = viewModel.Records[0];
        Assert.Equal("summarize", first.CommandDisplay);
        Assert.True(first.IsSuccess);
        Assert.False(first.IsFailed);
        Assert.Equal("成功", first.StatusText);
        Assert.True(first.HasResult);
        Assert.False(first.HasError);
        Assert.Equal("摘要结果", first.Result);
        Assert.Contains("1.2", first.DurationText);

        var eventRecord = viewModel.Records[1];
        Assert.Contains("mod.imported", eventRecord.CommandDisplay);
        Assert.Contains("事件", eventRecord.CommandDisplay);

        var failed = viewModel.Records[2];
        Assert.True(failed.IsFailed);
        Assert.Equal("失败", failed.StatusText);
        Assert.False(failed.HasResult);
        Assert.True(failed.HasError);
        Assert.Equal("找不到模组", failed.Error);
    }

    [Fact]
    public void Initialize_EmptyRecords_SetsEmptyState()
    {
        var viewModel = new PluginExecutionHistoryViewModel(_pluginService.Object);

        viewModel.Initialize("plugin1", "Empty", Array.Empty<PluginExecutionHistory>());

        Assert.True(viewModel.IsEmpty);
        Assert.False(viewModel.HasRecords);
        Assert.Equal(0, viewModel.TotalCount);
    }

    [Fact]
    public void Record_FormatsShortAndMissingDuration()
    {
        var start = new DateTime(2026, 12, 27, 9, 30, 0, DateTimeKind.Utc);
        var shortRecord = new PluginExecutionRecordViewModel(
            CreateRecord(start: start, end: start.AddMilliseconds(450)));
        var runningRecord = new PluginExecutionRecordViewModel(
            new PluginExecutionHistory
            {
                Id = "running", PluginId = "plugin1", Command = "scan",
                StartTime = start, EndTime = null, Status = "Running"
            });

        Assert.Contains("450", shortRecord.DurationText);
        Assert.Contains("毫秒", shortRecord.DurationText);
        Assert.Equal("—", runningRecord.DurationText);
        Assert.Equal("运行中", runningRecord.StatusText);
    }

    [Fact]
    public async Task RefreshAsync_LoadsFirstPageForPlugin()
    {
        var viewModel = new PluginExecutionHistoryViewModel(_pluginService.Object);
        _pluginService
            .Setup(s => s.GetExecutionHistoryAsync("plugin1", PluginExecutionHistoryViewModel.PageSize, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PluginExecutionHistory> { CreateRecord(), CreateRecord(command: "scan") });

        await viewModel.LoadAsync("plugin1", "AI 摘要示例");

        Assert.Equal(2, viewModel.TotalCount);
        Assert.Equal("AI 摘要示例", viewModel.PluginName);
        Assert.False(viewModel.HasMore);
        _pluginService.Verify(s => s.GetExecutionHistoryAsync("plugin1", PluginExecutionHistoryViewModel.PageSize, 0, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RefreshAsync_Failure_SetsStatusMessage()
    {
        var viewModel = new PluginExecutionHistoryViewModel(_pluginService.Object);
        viewModel.Initialize("plugin1", "AI 摘要示例", Array.Empty<PluginExecutionHistory>());
        _pluginService
            .Setup(s => s.GetExecutionHistoryAsync("plugin1", PluginExecutionHistoryViewModel.PageSize, 0, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("数据库不可用"));

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.Contains("数据库不可用", viewModel.StatusMessage);
        Assert.True(viewModel.IsEmpty);
    }

    [Fact]
    public async Task LoadMoreAsync_AppendsNextPageAndUpdatesHasMore()
    {
        var firstPage = Enumerable.Range(0, PluginExecutionHistoryViewModel.PageSize)
            .Select(i => CreateRecord(command: $"cmd{i}"))
            .ToList();
        _pluginService
            .Setup(s => s.GetExecutionHistoryAsync("plugin1", PluginExecutionHistoryViewModel.PageSize, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(firstPage);
        _pluginService
            .Setup(s => s.GetExecutionHistoryAsync("plugin1", PluginExecutionHistoryViewModel.PageSize, firstPage.Count, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PluginExecutionHistory> { CreateRecord(command: "older") });

        var viewModel = new PluginExecutionHistoryViewModel(_pluginService.Object);
        await viewModel.LoadAsync("plugin1", "AI 摘要示例");
        Assert.True(viewModel.HasMore);

        await viewModel.LoadMoreCommand.ExecuteAsync(null);

        Assert.Equal(PluginExecutionHistoryViewModel.PageSize + 1, viewModel.TotalCount);
        Assert.Equal("older", viewModel.Records[^1].Command);
        Assert.False(viewModel.HasMore);
    }

    [Fact]
    public async Task ClearAsync_RequiresSecondClickBeforeClearing()
    {
        _pluginService
            .Setup(s => s.GetExecutionHistoryAsync("plugin1", PluginExecutionHistoryViewModel.PageSize, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PluginExecutionHistory> { CreateRecord(), CreateRecord(command: "scan") });
        _pluginService
            .Setup(s => s.ClearExecutionHistoryAsync("plugin1", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(2);

        var viewModel = new PluginExecutionHistoryViewModel(_pluginService.Object);
        await viewModel.LoadAsync("plugin1", "AI 摘要示例");

        await viewModel.ClearCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsConfirmingClear);
        Assert.Contains("确认清空", viewModel.ClearButtonText);
        _pluginService.Verify(s => s.ClearExecutionHistoryAsync("plugin1", 0, It.IsAny<CancellationToken>()), Times.Never);

        await viewModel.ClearCommand.ExecuteAsync(null);
        Assert.False(viewModel.IsConfirmingClear);
        _pluginService.Verify(s => s.ClearExecutionHistoryAsync("plugin1", 0, It.IsAny<CancellationToken>()), Times.Once);
    }
}
