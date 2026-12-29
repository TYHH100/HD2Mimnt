using System.Text.Json;
using HD2Mimnt.Core.IPC;

namespace HD2Mimnt.PluginHost.IPC;

/// <summary>
/// 宿主进程内“请求-响应”通道：AI 与只读数据能力共用同一条管道的读取权。
/// 管道同一时刻只能有一个读取者，否则并发请求会互相取走响应帧；
/// 这里用单一信号量把请求串行化，并按响应类型 + RequestId 匹配，忽略无关帧。
/// </summary>
public sealed class PluginHostRequestChannel
{    private readonly PluginHostPipeClient _pipe;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public PluginHostRequestChannel(PluginHostPipeClient pipe)
    {
        _pipe = pipe;
    }

    public bool IsConnected => _pipe.IsConnected;

    /// <summary>
    /// 发送请求并等待匹配的响应。返回 null 表示连接已断开；
    /// 取消或超时抛出 <see cref="OperationCanceledException"/>（由调用方区分原因）。
    /// </summary>
    public async Task<TResponse?> RequestAsync<TResponse>(
        PluginHostMessage request,
        string requestId,
        TimeSpan timeout,
        CancellationToken cancellationToken)
        where TResponse : PluginHostMessage
    {
        var expectedType = typeof(TResponse).Name;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _pipe.SendMessageAsync(request, cancellationToken).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            while (true)
            {
                var json = await _pipe.ReceiveRawAsync(timeoutCts.Token).ConfigureAwait(false);
                if (json is null)
                {
                    return null;
                }

                if (!Matches(json, expectedType, requestId))
                {
                    continue;
                }

                return JsonSerializer.Deserialize<TResponse>(json);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool Matches(string json, string expectedType, string requestId)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                   && root.TryGetProperty("Type", out var type)
                   && type.ValueKind == JsonValueKind.String
                   && string.Equals(type.GetString(), expectedType, StringComparison.Ordinal)
                   && root.TryGetProperty("RequestId", out var id)
                   && id.ValueKind == JsonValueKind.String
                   && string.Equals(id.GetString(), requestId, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
