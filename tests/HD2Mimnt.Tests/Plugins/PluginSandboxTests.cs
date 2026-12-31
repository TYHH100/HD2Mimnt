using HD2Mimnt.TestSupport;
using System.Diagnostics;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.PluginSDK;
using Moq;
using Xunit;

namespace HD2Mimnt.Tests.Plugins;

/// <summary>
/// OS 级插件沙箱：策略探测、Linux bubblewrap 参数拼装、Windows 命令行转义、
/// 进程退出码读取与沙箱宿主提前退出时的降级路径。
/// </summary>
public class PluginSandboxTests : IDisposable
{
    private readonly string _directory;

    public PluginSandboxTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "hd2mimnt-sandbox-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static PluginSandboxPolicy CreatePolicy(bool sandboxEnabled = true, bool allowNetwork = false)
        => new()
        {
            PluginId = "com.hd2mimnt.fixtures.sandbox",
            HostExecutablePath = "/opt/hd2mimnt/HD2Mimnt.PluginHost",
            WorkingDirectory = "/opt/hd2mimnt",
            AllowNetwork = allowNetwork,
            SandboxEnabled = sandboxEnabled
        };

    [Fact]
    public void Probe_WhenSandboxDisabled_ReportsNotIsolatedWithReason()
    {
        var sandbox = new PluginSandbox();

        var status = sandbox.Probe(CreatePolicy(sandboxEnabled: false));

        Assert.False(status.IsIsolated);
        Assert.Equal(PluginSandboxKind.None, status.Kind);
        Assert.Contains("FullAccess", status.Reason);
    }

    [Fact]
    public void Prepare_WhenSandboxDisabled_ReturnsNoneLaunchWithoutPlatformState()
    {
        var sandbox = new PluginSandbox();

        using var launch = sandbox.Prepare(CreatePolicy(sandboxEnabled: false), "pipe-name", _directory);

        Assert.False(launch.Status.IsIsolated);
        Assert.Equal(PluginSandboxKind.None, launch.Status.Kind);
        Assert.Null(launch.PlatformState);
        Assert.Null(launch.PipeSecurity);
    }

    [Fact]
    public void Bubblewrap_BuildArguments_IncludesNamespacesMountsEnvAndCommand()
    {
        var readOnly = Path.Combine(_directory, "app");
        var readWrite = Path.Combine(_directory, "data");
        var ipc = Path.Combine(_directory, "ipc");
        Directory.CreateDirectory(readOnly);
        Directory.CreateDirectory(readWrite);
        Directory.CreateDirectory(ipc);

        var policy = new PluginSandboxPolicy
        {
            PluginId = "com.hd2mimnt.fixtures.sandbox",
            HostExecutablePath = "/opt/hd2mimnt/HD2Mimnt.PluginHost",
            WorkingDirectory = "/opt/hd2mimnt",
            ReadOnlyDirectories = [readOnly],
            ReadWriteDirectories = [readWrite],
            RuntimeDataPath = _directory
        };
        var environment = new Dictionary<string, string>
        {
            ["HD2MIMNT_IPC_DIR"] = ipc,
            ["HD2MIMNT_RUNTIME_DATA_PATH"] = _directory
        };

        var args = LinuxBubblewrapSandbox.BuildArguments(
            policy,
            "/opt/hd2mimnt/HD2Mimnt.PluginHost",
            ["--plugin-id", "com.hd2mimnt.fixtures.sandbox"],
            environment,
            ipc);

        Assert.Equal("--die-with-parent", args[0]);
        Assert.Contains("--unshare-user", args);
        Assert.Contains("--unshare-pid", args);
        Assert.Contains("--unshare-ipc", args);
        Assert.Contains("--unshare-uts", args);
        Assert.Contains("--unshare-cgroup", args);
        Assert.Contains("--unshare-net", args);
        SandboxTestAssertions.ContainsSequence(args, "--proc", "/proc");
        SandboxTestAssertions.ContainsSequence(args, "--dev", "/dev");
        SandboxTestAssertions.ContainsSequence(args, "--tmpfs", "/tmp");
        SandboxTestAssertions.ContainsSequence(args, "--ro-bind", readOnly, readOnly);
        SandboxTestAssertions.ContainsSequence(args, "--bind", readWrite, readWrite);
        SandboxTestAssertions.ContainsSequence(args, "--bind", ipc, ipc);
        Assert.Contains("--clearenv", args);
        SandboxTestAssertions.ContainsSequence(args, "--setenv", "HD2MIMNT_IPC_DIR", ipc);
        SandboxTestAssertions.ContainsSequence(args, "--setenv", "HD2MIMNT_RUNTIME_DATA_PATH", _directory);

        var separator = args.LastIndexOf("--");
        Assert.True(separator >= 0);
        Assert.Equal(
            new[] { "/opt/hd2mimnt/HD2Mimnt.PluginHost", "--plugin-id", "com.hd2mimnt.fixtures.sandbox" },
            args.Skip(separator + 1).ToArray());
    }

    [Fact]
    public void Bubblewrap_BuildArguments_OnlyUnsharesNetworkWhenPolicyDisallowsIt()
    {
        var policy = new PluginSandboxPolicy
        {
            PluginId = "com.hd2mimnt.fixtures.sandbox",
            HostExecutablePath = "/opt/hd2mimnt/host",
            WorkingDirectory = "/opt/hd2mimnt",
            AllowNetwork = true
        };

        var args = LinuxBubblewrapSandbox.BuildArguments(policy, "/opt/hd2mimnt/host", [], new Dictionary<string, string>(), null);

        Assert.DoesNotContain("--unshare-net", args);
        Assert.Contains("--unshare-user", args);
        Assert.Contains("--clearenv", args);
    }

    [Theory]
    [InlineData("simple", "simple")]
    [InlineData("", "\"\"")]
    [InlineData("with space", "\"with space\"")]
    [InlineData("--pipe-name", "--pipe-name")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData("C:\\Program Files\\", "\"C:\\Program Files\\\\\"")]
    public void AppContainer_QuoteArgument_FollowsWindowsCommandLineRules(string input, string expected)
    {
        Assert.Equal(expected, WindowsAppContainerSandbox.QuoteArgument(input));
    }

    [Fact]
    public void AppContainer_QuoteArgument_DoublesBackslashesBeforeEmbeddedQuote()
    {
        // 输入：a + 两个反斜杠 + 引号 + b；引号前反斜杠需翻倍并额外加一个转义引号
        var result = WindowsAppContainerSandbox.QuoteArgument("a\\\\\"b");

        Assert.Equal("\"a" + new string('\\', 5) + "\"b\"", result);
    }

    [Fact]
    public void AppContainer_BuildInheritedHandles_DeduplicatesAndRejectsInvalidStdHandles()
    {
        var stdin = new IntPtr(11);
        var stderr = new IntPtr(12);

        Assert.Equal([stdin, stderr], WindowsAppContainerSandbox.BuildInheritedHandles(stdin, stderr, stderr));
        Assert.Empty(WindowsAppContainerSandbox.BuildInheritedHandles(IntPtr.Zero, stderr, stderr));
        Assert.Empty(WindowsAppContainerSandbox.BuildInheritedHandles(stdin, new IntPtr(-1), stderr));
    }

    [Fact]
    public void TryGetExitCode_ReturnsExitCodeOfExitedProcess()
    {
        var startInfo = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c exit 7") { UseShellExecute = false, CreateNoWindow = true }
            : new ProcessStartInfo("/bin/sh", "-c \"exit 7\"") { UseShellExecute = false };

        using var process = Process.Start(startInfo)!;
        Assert.True(process.WaitForExit(5000));

        Assert.Equal(7, PluginSandbox.TryGetExitCode(process));
    }

    [Fact]
    public async Task StartPluginAsync_WhenSandboxHostExitsBeforeConnecting_DegradesToPlainHostAndRecordsReason()
    {
        const string pluginId = "com.hd2mimnt.fixtures.sandbox-fallback";
        var manifestPath = Path.Combine(_directory, "manifest.json");
        var scriptPath = Path.Combine(_directory, "main.lua");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "id": "com.hd2mimnt.fixtures.sandbox-fallback",
              "name": "沙箱降级测试",
              "version": "1.0.0",
              "apiVersion": "1.6.0",
              "kind": "lua",
              "script": "main.lua"
            }
            """);
        await File.WriteAllTextAsync(scriptPath, "function on_command(name, args) return hd2.result.ok('ok') end");

        // 模拟 AppContainer 宿主一启动就退出（当前环境/系统策略禁止未打包 AppContainer 进程）
        var sandbox = new Mock<IPluginSandbox>();
        sandbox.Setup(s => s.Prepare(It.IsAny<PluginSandboxPolicy>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Returns(() => new PluginSandboxLaunch
            {
                Policy = CreatePolicy(),
                Status = PluginSandboxStatus.AppContainer()
            });
        sandbox.Setup(s => s.Start(
                It.IsAny<PluginSandboxLaunch>(),
                It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<string>()))
            .Returns(() =>
            {
                var psi = OperatingSystem.IsWindows()
                    ? new ProcessStartInfo("cmd.exe", "/c exit 5") { UseShellExecute = false, CreateNoWindow = true }
                    : new ProcessStartInfo("/bin/sh", "-c \"exit 5\"") { UseShellExecute = false };
                return Process.Start(psi)!;
            });

        var checker = new Mock<IPluginPermissionChecker>();
        checker.Setup(c => c.GetPermissionModeAsync(pluginId, It.IsAny<CancellationToken>()))
            .ReturnsAsync("Sandbox");
        checker.Setup(c => c.GetGrantedAsync(pluginId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string>());

        var manager = new PluginHostManager(permissionChecker: checker.Object, sandbox: sandbox.Object);
        try
        {
            var started = await manager.StartPluginAsync(pluginId, scriptPath, manifestPath);

            Assert.True(started.Success, started.Error);

            var status = manager.GetSandboxStatus(pluginId);
            Assert.False(status.IsIsolated);
            Assert.Equal(PluginSandboxKind.None, status.Kind);
            Assert.Contains("已降级", status.Reason);
            Assert.Contains("0x00000005", status.Reason);
        }
        finally
        {
            await manager.StopPluginAsync(pluginId);
        }
    }

    [Fact]
    public void GetSandboxStatus_WhenHostNeverStarted_ReportsNotStarted()
    {
        var manager = new PluginHostManager();

        var status = manager.GetSandboxStatus("com.hd2mimnt.never-started");

        Assert.False(status.IsIsolated);
        Assert.Equal(PluginSandboxKind.None, status.Kind);
        Assert.False(string.IsNullOrWhiteSpace(status.Reason));
    }

    [Theory]
    [InlineData(-5, 1u)]
    [InlineData(0, 1u)]
    [InlineData(1, 2u)]
    [InlineData(3, 4u)]
    [InlineData(32, 33u)]
    [InlineData(999, 33u)]
    public void AppContainer_ComputeActiveProcessLimit_IncludesHostProcess(int maxChildProcesses, uint expected)
    {
        // ActiveProcessLimit 统计 Job 内全部进程，必须给宿主自身留 1 个名额
        Assert.Equal(expected, WindowsAppContainerSandbox.ComputeActiveProcessLimit(maxChildProcesses));
    }

    [PlatformFact("Windows")]
    [Trait("Platform", "Windows")]
    public void AttachKillOnCloseJob_WhenLaunchDisposed_TerminatesBoundProcessTree()
    {

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            // cmd 再派生 ping 子进程：Job 关闭时整棵进程树都应被终止
            Arguments = "/c ping -n 30 127.0.0.1 > nul",
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        var launch = new PluginSandboxLaunch
        {
            Policy = CreatePolicy(sandboxEnabled: false),
            Status = PluginSandboxStatus.None("FullAccess 模式未启用 OS 沙箱")
        };

        PluginSandbox.AttachKillOnCloseJob(process, launch);
        launch.Dispose();

        Assert.True(process.WaitForExit(5000));
    }

    [Fact]
    public async Task StartPluginAsync_WithSubprocessesGrant_AppliesConfiguredChildProcessLimit()
    {
        const string pluginId = "com.hd2mimnt.fixtures.subprocesses";
        var manifestPath = Path.Combine(_directory, "manifest.json");
        var scriptPath = Path.Combine(_directory, "main.lua");
        await File.WriteAllTextAsync(manifestPath, """
            {
              "id": "com.hd2mimnt.fixtures.subprocesses",
              "name": "子进程配额测试",
              "version": "1.0.0",
              "apiVersion": "1.6.0",
              "kind": "lua",
              "script": "main.lua"
            }
            """);
        await File.WriteAllTextAsync(scriptPath, "function on_command(name, args) return hd2.result.ok('ok') end");

        PluginSandboxPolicy? capturedPolicy = null;
        var sandbox = new Mock<IPluginSandbox>();
        sandbox.Setup(s => s.Prepare(It.IsAny<PluginSandboxPolicy>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Callback<PluginSandboxPolicy, string, string?>((policy, _, _) => capturedPolicy = policy)
            .Returns(() => new PluginSandboxLaunch
            {
                Policy = CreatePolicy(),
                Status = PluginSandboxStatus.AppContainer()
            });
        sandbox.Setup(s => s.Start(
                It.IsAny<PluginSandboxLaunch>(),
                It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<string>()))
            .Returns(() =>
            {
                var psi = OperatingSystem.IsWindows()
                    ? new ProcessStartInfo("cmd.exe", "/c exit 5") { UseShellExecute = false, CreateNoWindow = true }
                    : new ProcessStartInfo("/bin/sh", "-c \"exit 5\"") { UseShellExecute = false };
                return Process.Start(psi)!;
            });

        var checker = new Mock<IPluginPermissionChecker>();
        checker.Setup(c => c.GetPermissionModeAsync(pluginId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PluginPermissions.SandboxMode);
        checker.Setup(c => c.GetGrantedAsync(pluginId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string> { PluginPermissions.Subprocesses });
        var repository = new Mock<IPluginRepository>();
        repository.Setup(r => r.GetByIdAsync(pluginId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Plugin { Id = pluginId, Name = "配额测试", MaxChildProcesses = 3 });

        var manager = new PluginHostManager(
            permissionChecker: checker.Object,
            sandbox: sandbox.Object,
            pluginRepository: repository.Object);
        try
        {
            var started = await manager.StartPluginAsync(pluginId, scriptPath, manifestPath);

            Assert.True(started.Success, started.Error);
            Assert.NotNull(capturedPolicy);
            Assert.Equal(3, capturedPolicy!.MaxChildProcesses);
            Assert.True(capturedPolicy.AllowNetwork == false);
        }
        finally
        {
            await manager.StopPluginAsync(pluginId);
        }
    }
}

internal static class SandboxTestAssertions
{
    public static void ContainsSequence(IReadOnlyList<string> arguments, params string[] expected)
    {
        for (var i = 0; i <= arguments.Count - expected.Length; i++)
        {
            var matched = true;
            for (var j = 0; j < expected.Length; j++)
            {
                if (!string.Equals(arguments[i + j], expected[j], StringComparison.Ordinal))
                {
                    matched = false;
                    break;
                }
            }

            if (matched) return;
        }

        Assert.Fail($"参数列表未包含连续序列：{string.Join(" ", expected)}\n实际：{string.Join(" ", arguments)}");
    }
}
