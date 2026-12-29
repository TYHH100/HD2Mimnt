using System.IO.Pipes;
using System.Net.Sockets;
using System.Text.Json;
using HD2Mimnt.Core.IPC;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// 插件宿主 IPC 服务端：Windows 使用命名管道（可带 AppContainer 安全描述符），
/// Linux 使用 Unix domain socket（bubblewrap 内通过挂载的 IPC 目录访问）。
/// </summary>
internal class PluginHostPipeServer : IDisposable
{
    private readonly NamedPipeServerStream? _pipeServer;
    private readonly Socket? _socket;
    private readonly string? _socketPath;
    private Stream? _activeStream;

    // 帧为“长度 + 载荷”两次写入：UI 线程发命令、监听线程回 AI 响应可能并发，
    // 必须串行化，否则会交错破坏协议。
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    public PluginHostPipeServer(string pipeName, PipeSecurity? pipeSecurity = null, string? ipcDirectory = null)
    {
        if (OperatingSystem.IsWindows())
        {
            _pipeServer = pipeSecurity is not null
                ? NamedPipeServerStreamAcl.Create(
                    pipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Message,
                    PipeOptions.Asynchronous,
                    4096,
                    4096,
                    pipeSecurity,
                    HandleInheritability.None,
                    (PipeAccessRights)0)
                : new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Message,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            _activeStream = _pipeServer;
            return;
        }

        var directory = string.IsNullOrWhiteSpace(ipcDirectory) ? Path.GetTempPath() : ipcDirectory;
        Directory.CreateDirectory(directory);
        _socketPath = Path.Combine(directory, pipeName + ".sock");
        try
        {
            if (File.Exists(_socketPath)) File.Delete(_socketPath);
        }
        catch (IOException)
        {
        }

        _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _socket.Bind(new UnixDomainSocketEndPoint(_socketPath));
        _socket.Listen(1);
    }

    public async Task WaitForConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (_pipeServer is not null)
        {
            await _pipeServer.WaitForConnectionAsync(cancellationToken);
            return;
        }

        if (_socket is null)
        {
            throw new InvalidOperationException("插件宿主 IPC 服务端未初始化");
        }

        var accepted = await _socket.AcceptAsync(cancellationToken);
        _activeStream = new NetworkStream(accepted, ownsSocket: true);
    }

    public async Task SendMessageAsync<T>(T message, CancellationToken cancellationToken = default) where T : PluginHostMessage
    {
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            var stream = _activeStream ?? throw new InvalidOperationException("插件宿主 IPC 尚未连接");
            // 按运行时类型序列化：泛型参数可能是基类 PluginHostMessage，默认会丢掉子类字段
            await PipeFrame.SendAsync(stream, JsonSerializer.Serialize(message, message.GetType()), cancellationToken);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>读取一帧原始 JSON；返回 null 表示对端关闭。</summary>
    public Task<string?> ReceiveRawAsync(CancellationToken cancellationToken = default)
    {
        var stream = _activeStream ?? throw new InvalidOperationException("插件宿主 IPC 尚未连接");
        return PipeFrame.ReceiveAsync(stream, cancellationToken);
    }

    public bool IsConnected => _pipeServer?.IsConnected ?? _activeStream is not null;

    public void Dispose()
    {
        try { _activeStream?.Dispose(); } catch { }
        if (_pipeServer is not null && !ReferenceEquals(_activeStream, _pipeServer))
        {
            try { _pipeServer.Dispose(); } catch { }
        }
        try { _socket?.Dispose(); } catch { }
        if (_socketPath is not null)
        {
            try
            {
                if (File.Exists(_socketPath)) File.Delete(_socketPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
