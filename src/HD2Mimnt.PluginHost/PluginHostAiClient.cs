using HD2Mimnt.Core.IPC;
using HD2Mimnt.PluginHost.IPC;
using HD2Mimnt.PluginSDK;

namespace HD2Mimnt.PluginHost;

/// <summary>
/// 插件侧 AI 客户端：把请求原样转给主程序，只接收模型文本。
///
/// 关键约束：
/// - 宿主进程不持有、不请求、不缓存任何 API Key；
/// - 请求经 <see cref="PluginHostRequestChannel"/> 串行化，因为命令执行期间管道由本客户端独占读取，
///   并发调用会导致响应帧被其它调用取走；
/// - 主程序若判定提示词含密钥，会直接终止本进程，此处表现为连接断开。
/// </summary>
public sealed class PluginHostAiClient : IPluginAiClient
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);

    private readonly PluginHostRequestChannel _channel;
    private readonly string _pluginId;

    public PluginHostAiClient(PluginHostRequestChannel channel, string pluginId)
    {
        _channel = channel;
        _pluginId = pluginId;
    }

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(_channel.IsConnected);

    public async Task<PluginAiResult> CompleteAsync(
        string prompt,
        PluginAiOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return PluginAiResult.Fail("提示词不能为空");
        }

        try
        {
            var requestId = Guid.NewGuid().ToString("N");
            var request = new PluginAiRequest
            {
                Type = nameof(PluginAiRequest),
                PluginId = _pluginId,
                RequestId = requestId,
                Prompt = prompt,
                SystemPrompt = options?.SystemPrompt,
                MaxOutputTokens = options?.MaxOutputTokens
            };

            var response = await _channel.RequestAsync<PluginAiResponse>(
                request, requestId, RequestTimeout, cancellationToken).ConfigureAwait(false);

            if (response is null)
            {
                return PluginAiResult.Fail("与主程序的连接已断开");
            }

            return response.Success
                ? PluginAiResult.Ok(response.Content, response.TokensUsed)
                : PluginAiResult.Fail(response.Error ?? "AI 请求失败");
        }
        catch (OperationCanceledException)
        {
            return PluginAiResult.Fail(cancellationToken.IsCancellationRequested ? "AI 请求已取消" : "AI 请求超时");
        }
        catch (Exception ex)
        {
            return PluginAiResult.Fail($"AI 请求失败：{ex.Message}");
        }
    }
}
