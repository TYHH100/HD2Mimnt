using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Enums;

namespace HD2Mimnt.Tests.Services;

public sealed class AutoDeploymentOutcomeTests
{
    [Fact]
    public void Completed_ShouldDescribeCountsAsSuccess()
    {
        var result = Create(new DeploymentResult
        {
            Status = DeploymentStatus.Completed,
            AddedFiles = 0, UpdatedFiles = 1, MovedFiles = 0, RemovedFiles = 0
        }, wasDeployed: true);

        var notice = AutoDeploymentOutcome.Describe(result);

        Assert.NotNull(notice);
        Assert.False(notice!.IsWarning);
        Assert.Equal("已自动增量部署：新增 0、更新 1、移动 0、删除 0 个文件。", notice.Message);
    }

    [Fact]
    public void Failed_ShouldDescribeErrorAsWarning()
    {
        var result = Create(new DeploymentResult
        {
            Status = DeploymentStatus.Failed,
            ErrorMessage = "磁盘已满"
        }, wasDeployed: true);

        var notice = AutoDeploymentOutcome.Describe(result);

        Assert.NotNull(notice);
        Assert.True(notice!.IsWarning);
        Assert.Equal("自动部署未完成：磁盘已满", notice.Message);
    }

    [Fact]
    public void DeployedButSkipped_ShouldWarnNotDeployed()
    {
        var result = Create(null, wasDeployed: true);

        var notice = AutoDeploymentOutcome.Describe(result);

        Assert.NotNull(notice);
        Assert.True(notice!.IsWarning);
        Assert.Contains("未自动部署", notice.Message);
    }

    [Fact]
    public void NotDeployed_ShouldNotNotify()
    {
        Assert.Null(AutoDeploymentOutcome.Describe(Create(null, wasDeployed: false)));
    }

    [Fact]
    public void Publish_ShouldSendSuccessAndWarningNotifications()
    {
        var service = new NotificationService();
        var success = Create(new DeploymentResult
        {
            Status = DeploymentStatus.Completed,
            UpdatedFiles = 1
        }, wasDeployed: true);
        var warning = Create(new DeploymentResult
        {
            Status = DeploymentStatus.Failed,
            ErrorMessage = "失败"
        }, wasDeployed: true);

        AutoDeploymentOutcome.Publish(service, success);
        AutoDeploymentOutcome.Publish(service, warning);

        var notifications = service.GetRecentNotifications().ToList();
        Assert.Equal(2, notifications.Count);
        Assert.Contains(notifications, n => n.Level == NotificationLevel.Success &&
            n.Message == "已自动增量部署：新增 0、更新 1、移动 0、删除 0 个文件。" &&
            n.Title == AutoDeploymentOutcome.NotificationTitle);
        Assert.Contains(notifications, n => n.Level == NotificationLevel.Warning &&
            n.Message == "自动部署未完成：失败");
    }

    [Fact]
    public void ImportResult_ShouldRoundTripDeploymentMessageThroughWorkerJson()
    {
        var original = new ModImportResult(Guid.NewGuid(), true,
            "已自动增量部署：新增 0、更新 1、移动 0、删除 0 个文件。", false);

        var json = System.Text.Json.JsonSerializer.Serialize(new[] { original });
        var parsed = System.Text.Json.JsonSerializer.Deserialize<List<ModImportResult>>(json);

        var item = Assert.Single(parsed!);
        Assert.Equal(original.Id, item.Id);
        Assert.True(item.Updated);
        Assert.Equal(original.DeploymentMessage, item.DeploymentMessage);
        Assert.False(item.DeploymentIsWarning);
    }

    private static ModReplacementResult Create(DeploymentResult? deployment, bool wasDeployed, string? cleanupWarning = null)
        => new(new Mod { Id = Guid.NewGuid(), Name = "test" }, wasDeployed, deployment, cleanupWarning);
}
