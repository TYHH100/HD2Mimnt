using HD2Mimnt.Core.Enums;

namespace HD2Mimnt.Application.Services;

/// <summary>模组更新后自动增量部署的用户可见结果。</summary>
public sealed record AutoDeploymentNotice(string Message, bool IsWarning);

/// <summary>
/// 统一模组更新/导入/切换版本后自动增量部署的结果文案与通知发布，
/// 避免各入口分别拼接导致有的路径只写日志或对话框而不发通知。
/// </summary>
public static class AutoDeploymentOutcome
{
    public const string NotificationTitle = "自动增量部署";

    /// <summary>
    /// 返回应提示的结果；未部署该模组且无清理警告时返回 null（无需提示）。
    /// </summary>
    public static AutoDeploymentNotice? Describe(ModReplacementResult result)
    {
        string? message;
        var isWarning = false;
        if (result.Deployment is { } deployment)
        {
            switch (deployment.Status)
            {
                case DeploymentStatus.Completed:
                    message = $"已自动增量部署：新增 {deployment.AddedFiles}、更新 {deployment.UpdatedFiles}、移动 {deployment.MovedFiles}、删除 {deployment.RemovedFiles} 个文件。";
                    break;
                case DeploymentStatus.Cancelled:
                    message = "自动部署已取消，可稍后重试部署。";
                    isWarning = true;
                    break;
                default:
                    message = $"自动部署未完成：{deployment.ErrorMessage ?? deployment.Message}";
                    isWarning = true;
                    break;
            }
        }
        else if (result.WasDeployed)
        {
            message = "当前生效部署或游戏目录未就绪，未自动部署。";
            isWarning = true;
        }
        else
        {
            message = null;
        }

        if (!string.IsNullOrWhiteSpace(result.CleanupWarning))
        {
            message = string.IsNullOrWhiteSpace(message) ? result.CleanupWarning : message + result.CleanupWarning;
            isWarning = true;
        }

        return string.IsNullOrWhiteSpace(message) ? null : new AutoDeploymentNotice(message, isWarning);
    }

    /// <summary>把自动增量部署结果发送到通知面板；无结果时什么也不做。</summary>
    public static void Publish(NotificationService? notifications, ModReplacementResult result, string? title = null)
    {
        if (notifications == null || Describe(result) is not { } notice) return;
        if (notice.IsWarning) notifications.ShowWarning(notice.Message, title ?? NotificationTitle);
        else notifications.ShowSuccess(notice.Message, title ?? NotificationTitle);
    }
}
