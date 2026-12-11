using CommunityToolkit.Mvvm.ComponentModel;
using HD2Mimnt.Application.Services;

namespace HD2Mimnt.UI.ViewModels;

public partial class McpSupportViewModel : ObservableObject
{
    private readonly McpSupportService _service;

    public McpSupportViewModel(McpSupportService service)
    {
        _service = service;
        IsAvailable = service.IsAvailable;
        ToolCount = service.ToolCount;
        ConfirmationToolCount = service.ConfirmationToolCount;
    }

    public string ServerPath => _service.AgentExecutablePath;
    public string ConfigurationJson => _service.ConfigurationJson;
    public bool IsAvailable { get; }
    public int ToolCount { get; }
    public int ConfirmationToolCount { get; }

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public void NotifyConfigurationCopied() => StatusMessage = "MCP 配置已复制";
    public void NotifyCopyFailed(string error) => StatusMessage = $"复制失败：{error}";
}
