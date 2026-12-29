using System.IO.Pipes;
using System.Net.Sockets;
using System.Text.Json;
using HD2Mimnt.Core.IPC;

namespace HD2Mimnt.PluginHost.IPC;

/// <summary>
/// 插件宿主 IPC 客户端：Windows 连接命名管道，Linux 连接主程序挂载进来的 Unix domain socket。
/// </summary>
public class PluginHostPipeClient : IDisposable
{
    private readonly NamedPipeClientStream? _pipeClient;
    private readonly Socket? _socket;
    private readonly string? _socketPath;
    private readonly string _pipeName;
    private Stream? _stream;

    // 帧为“长度 + 载荷”两次写入，并发发送会交错破坏协议；
    // 日志、命令结果、AI 请求都可能来自不同线程，必须串行化。
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly SemaphoreSlim _receiveGate = new(1, 1);

    public PluginHostPipeClient(string pipeName, string? ipcDirectory = null)
    {
        _pipeName = pipeName;
        if (OperatingSystem.IsWindows())
        {
            _pipeClient = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);
            _stream = _pipeClient;
            return;
        }

        var directory = ipcDirectory
                        ?? Environment.GetEnvironmentVariable("HD2MIMNT_IPC_DIR")
                        ?? Path.GetTempPath();
        _socketPath = Path.Combine(directory, pipeName + ".sock");
        _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    }

    public async Task ConnectAsync(int timeoutMilliseconds = 5000, CancellationToken cancellationToken = default)
    {
        using var cts = new CancellationTokenSource(timeoutMilliseconds);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, cancellationToken);

        if (_pipeClient is not null)
        {
            await _pipeClient.ConnectAsync(linkedCts.Token);
            return;
        }

        if (_socket is null || string.IsNullOrEmpty(_socketPath))
        {
            throw new InvalidOperationException($"插件宿主 IPC 客户端未初始化：{_pipeName}");
        }

        await _socket.ConnectAsync(new UnixDomainSocketEndPoint(_socketPath), linkedCts.Token);
        _stream = new NetworkStream(_socket, ownsSocket: true);
    }

    public async Task SendMessageAsync<T>(T message, CancellationToken cancellationToken = default) where T : PluginHostMessage
    {
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            var stream = _stream ?? throw new InvalidOperationException("插件宿主 IPC 尚未连接");
            // 按运行时类型序列化：泛型参数可能是基类 PluginHostMessage，默认会丢掉子类字段
            await PipeFrame.SendAsync(stream, JsonSerializer.Serialize(message, message.GetType()), cancellationToken);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    public async Task<T?> ReceiveMessageAsync<T>(CancellationToken cancellationToken = default) where T : PluginHostMessage
    {
        var json = await ReceiveRawAsync(cancellationToken);
        return json is null ? null : JsonSerializer.Deserialize<T>(json);
    }

    /// <summary>读取一帧原始 JSON；返回 null 表示对端关闭。</summary>
    public async Task<string?> ReceiveRawAsync(CancellationToken cancellationToken = default)
    {
        await _receiveGate.WaitAsync(cancellationToken);
        try
        {
            var stream = _stream ?? throw new InvalidOperationException("插件宿主 IPC 尚未连接");
            return await PipeFrame.ReceiveAsync(stream, cancellationToken);
        }
        finally
        {
            _receiveGate.Release();
        }
    }

    public bool IsConnected => _pipeClient?.IsConnected ?? _stream is not null;

    public void Dispose()
    {
        try { _stream?.Dispose(); } catch { }
        if (_pipeClient is not null && !ReferenceEquals(_stream, _pipeClient))
        {
            try { _pipeClient.Dispose(); } catch { }
        }
        try { _socket?.Dispose(); } catch { }
    }
}
