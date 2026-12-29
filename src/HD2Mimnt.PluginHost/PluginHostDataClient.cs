using System.Text.Json;
using HD2Mimnt.Core.IPC;
using HD2Mimnt.PluginHost.IPC;

namespace HD2Mimnt.PluginHost;

/// <summary>主程序拒绝或无法完成能力请求时抛出；宿主侧客户端把它转成异常交给插件。</summary>
public sealed class PluginDataException : Exception
{
    public PluginDataException(string message) : base(message)
    {
    }
}

/// <summary>
/// 插件侧只读数据客户端：把模组/部署/归档查询转给主程序代理执行。
/// 宿主进程不直接访问数据库、配置或游戏目录，也拿不到任何宿主文件路径。
/// </summary>
public sealed class PluginHostDataClient
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly PluginHostRequestChannel _channel;
    private readonly string _pluginId;

    public PluginHostDataClient(PluginHostRequestChannel channel, string pluginId)
    {
        _channel = channel;
        _pluginId = pluginId;
    }

    public async Task<string?> RequestAsync(
        string capability,
        string operation,
        object? payload = null,
        CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var request = new PluginDataRequest
        {
            Type = nameof(PluginDataRequest),
            PluginId = _pluginId,
            RequestId = requestId,
            Capability = capability,
            Operation = operation,
            PayloadJson = payload is null ? null : JsonSerializer.Serialize(payload, PluginDataJson.Options)
        };

        PluginDataResponse? response;
        try
        {
            response = await _channel.RequestAsync<PluginDataResponse>(
                request, requestId, RequestTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new PluginDataException(cancellationToken.IsCancellationRequested ? "数据请求已取消" : "数据请求超时");
        }

        if (response is null)
        {
            throw new PluginDataException("与主程序的连接已断开");
        }

        if (!response.Success)
        {
            throw new PluginDataException(response.Error ?? "主程序拒绝了数据请求");
        }

        return response.ResultJson;
    }

    public async Task<T?> RequestAsync<T>(
        string capability,
        string operation,
        object? payload = null,
        CancellationToken cancellationToken = default)
        where T : class
    {
        var json = await RequestAsync(capability, operation, payload, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        return JsonSerializer.Deserialize<T>(json, PluginDataJson.Options);
    }
}
