using System.IO.Pipes;
using System.Text.Json;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.IPC;
using Xunit;

namespace HD2Mimnt.Tests.Plugins;

/// <summary>
/// 宿主握手：管道服务端只接受首个连接，连接后的第一帧必须带回本次启动的令牌，
/// 否则抢连的其它进程就能冒充宿主。
/// </summary>
public class PluginHostHandshakeTests
{
    private const string ExpectedToken = "0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task VerifyHostHelloAsync_WrongToken_ReturnsFalse()
    {
        using var fakeHost = await ConnectFakeHostAsync(new PluginHello { Token = "impostor-token" });

        await fakeHost.SendFirstFrameAsync();

        Assert.False(await fakeHost.Verification);
    }

    [Fact]
    public async Task VerifyHostHelloAsync_FirstFrameIsNotHello_ReturnsFalse()
    {
        using var fakeHost = await ConnectFakeHostAsync(new PluginLogMessage
        {
            Level = "Info",
            Message = "试图跳过握手直接上报日志"
        });

        await fakeHost.SendFirstFrameAsync();

        Assert.False(await fakeHost.Verification);
    }

    [Fact]
    public async Task VerifyHostHelloAsync_MatchingToken_ReturnsTrue()
    {
        using var fakeHost = await ConnectFakeHostAsync(new PluginHello { Token = ExpectedToken });

        await fakeHost.SendFirstFrameAsync();

        Assert.True(await fakeHost.Verification);
    }

    /// <summary>起一个服务端并让“假宿主”抢连；握手校验在假宿主发送之前就已开始等待首帧。</summary>
    private static async Task<FakeHost> ConnectFakeHostAsync(PluginHostMessage firstFrame)
    {
        // 假宿主用的是命名管道客户端；非 Windows 平台由真实宿主的端到端用例覆盖握手成功路径
        if (!OperatingSystem.IsWindows())
        {
            return new FakeHost(null, null, firstFrame);
        }

        var pipeName = "HD2Mimnt.Test.HostHello." + Guid.NewGuid().ToString("N");
        var server = new PluginHostPipeServer(pipeName);
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            var accept = server.WaitForConnectionAsync();
            await client.ConnectAsync(10_000);
            await accept;
            return new FakeHost(server, client, firstFrame);
        }
        catch
        {
            client.Dispose();
            server.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 抢连成功的假宿主。握手校验任务在构造时就开始读取：
    /// <see cref="PipeFrame.SendAsync"/> 末尾的 Flush 要等对端读完才返回，先发送后读取会互相等待。
    /// </summary>
    private sealed class FakeHost : IDisposable
    {
        private readonly PluginHostPipeServer? _server;
        private readonly NamedPipeClientStream? _client;
        private readonly PluginHostMessage _firstFrame;
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));

        public FakeHost(PluginHostPipeServer? server, NamedPipeClientStream? client, PluginHostMessage firstFrame)
        {
            _server = server;
            _client = client;
            _firstFrame = firstFrame;
            Verification = server is null
                ? Task.FromResult(true)
                : Task.Run(() => PluginHostManager.VerifyHostHelloAsync(server, ExpectedToken, _timeout.Token));
        }

        /// <summary>主程序侧的握手校验结果。</summary>
        public Task<bool> Verification { get; }

        public Task SendFirstFrameAsync()
            => _client is null
                ? Task.CompletedTask
                : PipeFrame.SendAsync(_client, JsonSerializer.Serialize(_firstFrame, _firstFrame.GetType()), _timeout.Token);

        public void Dispose()
        {
            _client?.Dispose();
            _server?.Dispose();
            _timeout.Dispose();
        }
    }
}
