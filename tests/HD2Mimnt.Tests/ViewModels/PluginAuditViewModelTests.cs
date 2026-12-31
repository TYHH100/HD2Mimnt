using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.UI.ViewModels;
using Moq;
using Xunit;

namespace HD2Mimnt.Tests.ViewModels;

public class PluginAuditViewModelTests
{
    private const string PluginId = "demo.audit.plugin";

    private static List<PluginAuditEntry> CreateEntries()
    {
        var start = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc);
        return new List<PluginAuditEntry>
        {
            new()
            {
                Id = "trace-ui",
                TraceId = "trace-ui",
                PluginId = PluginId,
                Kind = PluginAuditKinds.Ui,
                Action = "page.open",
                Summary = "打开页面 Home",
                Status = PluginAuditStatuses.Success,
                StartedAt = start.AddMinutes(1)
            },
            new()
            {
                Id = "trace-cmd",
                TraceId = "trace-cmd",
                PluginId = PluginId,
                Kind = PluginAuditKinds.Command,
                Action = "greet",
                Summary = "执行命令 greet",
                Status = PluginAuditStatuses.Success,
                StartedAt = start,
                DurationMs = 120,
                DetailJson = "{\"command\":\"greet\",\"origin\":\"api\"}"
            },
            new()
            {
                Id = "child-data",
                TraceId = "trace-cmd",
                ParentId = "trace-cmd",
                PluginId = PluginId,
                Kind = PluginAuditKinds.Data,
                Action = "mods.getInstalledMods",
                Summary = "读取 mods.getInstalledMods",
                Status = PluginAuditStatuses.Success,
                StartedAt = start.AddMilliseconds(10),
                DurationMs = 5
            },
            new()
            {
                Id = "child-ai",
                TraceId = "trace-cmd",
                ParentId = "trace-cmd",
                PluginId = PluginId,
                Kind = PluginAuditKinds.Ai,
                Action = "ai.complete",
                Summary = "调用 AI（消耗 12 tokens）",
                Status = PluginAuditStatuses.Success,
                IsSensitive = true,
                IsRedacted = true,
                StartedAt = start.AddMilliseconds(20),
                DurationMs = 80,
                DetailJson = "{\"promptPreview\":\"***\",\"tokensUsed\":12}"
            }
        };
    }

    [Fact]
    public void Initialize_GroupsEntriesIntoCallChains()
    {
        var viewModel = new PluginAuditViewModel(new Mock<IPluginService>().Object);

        viewModel.Initialize(PluginId, "Demo Plugin", CreateEntries(), PluginAuditIntegrity.Ok(4));

        Assert.Equal(4, viewModel.TotalEntries);
        Assert.Equal(2, viewModel.TraceCount);
        Assert.Equal(1, viewModel.SensitiveCount);
        Assert.Equal(1, viewModel.RedactedCount);
        Assert.True(viewModel.HasRecords);
        Assert.False(viewModel.IsEmpty);
        Assert.Contains("4", viewModel.SummaryText);
        Assert.Contains("2", viewModel.SummaryText);

        // 调用链按根操作时间倒序
        Assert.Equal("page.open", viewModel.Traces[0].Root.Action);
        Assert.False(viewModel.Traces[0].HasChildren);

        var commandTrace = viewModel.Traces[1];
        Assert.Equal("greet", commandTrace.Root.Action);
        Assert.True(commandTrace.HasChildren);
        Assert.Equal(2, commandTrace.Children.Count);
        // 子调用按开始时间升序
        Assert.Equal("mods.getInstalledMods", commandTrace.Children[0].Action);
        Assert.Equal("ai.complete", commandTrace.Children[1].Action);
        Assert.Contains("2", commandTrace.ChildCountText);
    }

    [Fact]
    public void Initialize_FormatsEntryDetailsFlagsAndPrettyJson()
    {
        var viewModel = new PluginAuditViewModel(new Mock<IPluginService>().Object);

        viewModel.Initialize(PluginId, "Demo Plugin", CreateEntries(), PluginAuditIntegrity.Ok(4));

        var aiEntry = viewModel.Traces[1].Children[1];
        Assert.True(aiEntry.IsSensitive);
        Assert.True(aiEntry.IsRedacted);
        Assert.True(aiEntry.IsSuccess);
        Assert.False(aiEntry.IsBadStatus);
        Assert.True(aiEntry.HasDetail);
        Assert.Null(aiEntry.DetailText);
        aiEntry.IsDetailExpanded = true;
        Assert.Contains("\n", aiEntry.DetailText);
        Assert.Contains("tokensUsed", aiEntry.DetailText);
        Assert.Equal("AI", aiEntry.KindText);
        Assert.NotEmpty(aiEntry.StatusText);
        Assert.Contains("80", aiEntry.DurationText);

        var root = viewModel.Traces[1].Root;
        Assert.Contains("120", root.DurationText);
        Assert.Equal(PluginAuditKinds.Command, root.Kind);
    }

    [Fact]
    public void Initialize_IntegrityOk_SetsPassedState()
    {
        var viewModel = new PluginAuditViewModel(new Mock<IPluginService>().Object);

        viewModel.Initialize(PluginId, "Demo Plugin", CreateEntries(), PluginAuditIntegrity.Ok(4));

        Assert.True(viewModel.IsIntegrityOk);
        Assert.False(viewModel.IsIntegrityBroken);
        Assert.True(viewModel.HasIntegrityMessage);
        Assert.Contains("4", viewModel.IntegrityText);
    }

    [Fact]
    public void Initialize_IntegrityBroken_SetsFailedState()
    {
        var viewModel = new PluginAuditViewModel(new Mock<IPluginService>().Object);

        viewModel.Initialize(
            PluginId,
            "Demo Plugin",
            CreateEntries(),
            PluginAuditIntegrity.Broken(4, 2, "审计记录内容与哈希不一致"));

        Assert.False(viewModel.IsIntegrityOk);
        Assert.True(viewModel.IsIntegrityBroken);
        Assert.Contains("审计记录内容与哈希不一致", viewModel.IntegrityText);
    }

    [Fact]
    public async Task RefreshAsync_LoadsFirstPageAndIntegrity()
    {
        var service = new Mock<IPluginService>();
        service.Setup(s => s.GetAuditEntriesAsync(PluginId, PluginAuditViewModel.PageSize, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateEntries());
        service.Setup(s => s.VerifyAuditIntegrityAsync(PluginId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PluginAuditIntegrity.Ok(4));

        var viewModel = new PluginAuditViewModel(service.Object);
        await viewModel.LoadAsync(PluginId, "Demo Plugin");

        Assert.False(viewModel.IsLoading);
        Assert.Equal(4, viewModel.TotalEntries);
        Assert.Equal(2, viewModel.TraceCount);
        Assert.True(viewModel.IsIntegrityOk);
        Assert.False(viewModel.HasMore);
        Assert.Empty(viewModel.StatusMessage);
        service.Verify(s => s.GetAuditEntriesAsync(PluginId, PluginAuditViewModel.PageSize, 0, It.IsAny<CancellationToken>()), Times.Once);
        service.Verify(s => s.VerifyAuditIntegrityAsync(PluginId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RefreshAsync_Failure_SetsStatusMessage()
    {
        var service = new Mock<IPluginService>();
        service.Setup(s => s.GetAuditEntriesAsync(PluginId, PluginAuditViewModel.PageSize, 0, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("db locked"));

        var viewModel = new PluginAuditViewModel(service.Object);
        await viewModel.LoadAsync(PluginId, "Demo Plugin");

        Assert.Contains("db locked", viewModel.StatusMessage);
        Assert.True(viewModel.IsEmpty);
    }

    [Fact]
    public async Task LoadMoreAsync_AppendsNextPageAndUpdatesHasMore()
    {
        var service = new Mock<IPluginService>();
        var firstPage = CreateEntries();
        service.Setup(s => s.GetAuditEntriesAsync(PluginId, PluginAuditViewModel.PageSize, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(firstPage);
        service.Setup(s => s.GetAuditEntriesAsync(PluginId, PluginAuditViewModel.PageSize, firstPage.Count, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PluginAuditEntry>
            {
                new()
                {
                    Id = "trace-next", TraceId = "trace-next", PluginId = PluginId,
                    Kind = PluginAuditKinds.Command, Action = "next", Summary = "下一页",
                    Status = PluginAuditStatuses.Success,
                    StartedAt = new DateTime(2026, 1, 1, 8, 2, 0, DateTimeKind.Utc)
                }
            });
        service.Setup(s => s.VerifyAuditIntegrityAsync(PluginId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PluginAuditIntegrity.Ok(5));

        var viewModel = new PluginAuditViewModel(service.Object);
        await viewModel.LoadAsync(PluginId, "Demo Plugin");
        Assert.True(viewModel.HasMore);

        await viewModel.LoadMoreCommand.ExecuteAsync(null);

        Assert.Equal(5, viewModel.TotalEntries);
        Assert.Equal(3, viewModel.TraceCount);
        Assert.False(viewModel.HasMore);
        service.Verify(s => s.GetAuditEntriesAsync(PluginId, PluginAuditViewModel.PageSize, firstPage.Count, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ClearAsync_RequiresSecondClickBeforeClearing()
    {
        var service = new Mock<IPluginService>();
        service.Setup(s => s.GetAuditEntriesAsync(PluginId, PluginAuditViewModel.PageSize, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateEntries());
        service.Setup(s => s.VerifyAuditIntegrityAsync(PluginId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PluginAuditIntegrity.Ok(4));
        service.Setup(s => s.ClearAuditEntriesAsync(PluginId, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(4);

        var viewModel = new PluginAuditViewModel(service.Object);
        await viewModel.LoadAsync(PluginId, "Demo Plugin");

        await viewModel.ClearCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsConfirmingClear);
        Assert.Contains("确认清空", viewModel.ClearButtonText);
        service.Verify(s => s.ClearAuditEntriesAsync(PluginId, 0, It.IsAny<CancellationToken>()), Times.Never);

        await viewModel.ClearCommand.ExecuteAsync(null);
        Assert.False(viewModel.IsConfirmingClear);
        service.Verify(s => s.ClearAuditEntriesAsync(PluginId, 0, It.IsAny<CancellationToken>()), Times.Once);
    }
}
