using System.IO.Pipes;
using System.Text.Json;
using HD2Mimnt.Core.IPC;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// Named pipe server for plugin host IPC
/// </summary>
internal class PluginHostPipeServer : IDisposable
{
    private readonly NamedPipeServerStream _pipeServer;

    // 帧为“长度 + 载荷”两次写入：UI 线程发命令、监听线程回 AI 响应可能并发，
    // 必须串行化，否则会交错破坏协议。
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    public PluginHostPipeServer(string pipeName)
    {
        _pipeServer = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Message,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    public async Task WaitForConnectionAsync(CancellationToken cancellationToken = default)
    {
        await _pipeServer.WaitForConnectionAsync(cancellationToken);
    }

    public async Task SendMessageAsync<T>(T message, CancellationToken cancellationToken = default) where T : PluginHostMessage
    {
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            await PipeFrame.SendAsync(_pipeServer, JsonSerializer.Serialize(message), cancellationToken);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>读取一帧原始 JSON；返回 null 表示对端关闭。</summary>
    public Task<string?> ReceiveRawAsync(CancellationToken cancellationToken = default)
        => PipeFrame.ReceiveAsync(_pipeServer, cancellationToken);

    public bool IsConnected => _pipeServer.IsConnected;

    public void Dispose()
    {
        _pipeServer?.Dispose();
    }
}
