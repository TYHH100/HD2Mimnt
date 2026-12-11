using System.Text.Json;

namespace HD2Mimnt.Core.IPC;

/// <summary>
/// 主程序与插件宿主进程之间的管道消息。协议以 <see cref="Type"/> 字符串区分消息类型，
/// 字段名由两端共享的这一定义保证一致；修改字段只改这里，不要再在 Application / PluginHost 各留一份。
/// </summary>
public abstract class PluginHostMessage
{
    public string Type { get; set; } = string.Empty;

    /// <summary>插件标识，取自 manifest.Id（反向域名或 GUID 均可）。</summary>
    public string PluginId { get; set; } = string.Empty;

    /// <summary>读取判别字段 <see cref="Type"/>；JSON 非法或缺少该字段时返回 null。</summary>
    public static string? ReadType(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty(nameof(Type), out var type)
                   && type.ValueKind == JsonValueKind.String
                ? type.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>解析宿主发给主程序的消息（命令结果、错误、日志、AI 请求）；类型未知或 JSON 损坏时返回 null。</summary>
    public static PluginHostMessage? ParseFromHost(string json) => Safely(() => ReadType(json) switch
    {
        nameof(PluginCompletedResponse) => JsonSerializer.Deserialize<PluginCompletedResponse>(json),
        nameof(PluginErrorResponse) => JsonSerializer.Deserialize<PluginErrorResponse>(json),
        nameof(PluginLogMessage) => JsonSerializer.Deserialize<PluginLogMessage>(json),
        nameof(PluginAiRequest) => JsonSerializer.Deserialize<PluginAiRequest>(json),
        _ => null,
    });

    /// <summary>解析主程序发给宿主的消息（加载、执行命令、AI 响应）；类型未知或 JSON 损坏时返回 null。</summary>
    public static PluginHostMessage? ParseFromManager(string json) => Safely(() => ReadType(json) switch
    {
        nameof(LoadPluginCommand) => JsonSerializer.Deserialize<LoadPluginCommand>(json),
        nameof(ExecutePluginCommand) => JsonSerializer.Deserialize<ExecutePluginCommand>(json),
        nameof(PluginAiResponse) => JsonSerializer.Deserialize<PluginAiResponse>(json),
        _ => null,
    });

    /// <summary>判别字段合法但正文损坏时按未知消息处理，不能让调用方把宿主误判为崩溃。</summary>
    private static PluginHostMessage? Safely(Func<PluginHostMessage?> parse)
    {
        try
        {
            return parse();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>主程序 → 宿主：加载并初始化插件。</summary>
public class LoadPluginCommand : PluginHostMessage
{
    public LoadPluginCommand() => Type = nameof(LoadPluginCommand);

    public string PluginPath { get; set; } = string.Empty;
    public string ManifestPath { get; set; } = string.Empty;
    public Dictionary<string, string> Arguments { get; set; } = new();
    /// <summary>宿主生命周期内的权限快照，由宿主本地判定，避免执行期间再向主程序发起权限请求。</summary>
    public string PermissionMode { get; set; } = string.Empty;
    public List<string> GrantedPermissions { get; set; } = new();
}

/// <summary>主程序 → 宿主：执行一条已声明的命令。</summary>
public class ExecutePluginCommand : PluginHostMessage
{
    public ExecutePluginCommand() => Type = nameof(ExecutePluginCommand);

    public string MethodName { get; set; } = string.Empty;
    public string? ArgumentsJson { get; set; }
}

/// <summary>宿主 → 主程序：命令结果（加载完成与命令执行共用）。</summary>
public class PluginCompletedResponse : PluginHostMessage
{
    public PluginCompletedResponse() => Type = nameof(PluginCompletedResponse);

    public bool Success { get; set; }
    public string? ResultJson { get; set; }

    /// <summary>声明式界面更新的 JSON（PluginUiUpdate），由主程序渲染；不含任何 UI 对象。</summary>
    public string? UiJson { get; set; }

    /// <summary>WebView2 等富界面命令的结构化 JSON 结果。</summary>
    public string? DataJson { get; set; }

    public List<string>? Errors { get; set; }
}

/// <summary>宿主 → 主程序：未捕获异常。</summary>
public class PluginErrorResponse : PluginHostMessage
{
    public PluginErrorResponse() => Type = nameof(PluginErrorResponse);

    public string ErrorMessage { get; set; } = string.Empty;
    public string? StackTrace { get; set; }
}

/// <summary>宿主 → 主程序：插件日志。</summary>
public class PluginLogMessage : PluginHostMessage
{
    public PluginLogMessage() => Type = nameof(PluginLogMessage);

    public string Level { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? Exception { get; set; }
}

/// <summary>宿主 → 主程序：插件发起的 AI 请求（宿主进程内不存在任何密钥材料）。</summary>
public class PluginAiRequest : PluginHostMessage
{
    public PluginAiRequest() => Type = nameof(PluginAiRequest);

    public string RequestId { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public string? SystemPrompt { get; set; }
    public int? MaxOutputTokens { get; set; }
}

/// <summary>主程序 → 宿主：AI 请求的响应，只回传模型文本，不含请求细节或凭据。</summary>
public class PluginAiResponse : PluginHostMessage
{
    public PluginAiResponse() => Type = nameof(PluginAiResponse);

    public string RequestId { get; set; } = string.Empty;
    public bool Success { get; set; }
    public string Content { get; set; } = string.Empty;
    public string? Error { get; set; }
    public int TokensUsed { get; set; }
}
