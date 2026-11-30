using System.Diagnostics;
using System.Text.Json;
using HD2Mimnt.Agent;
using HD2Mimnt.Application.Cli;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace HD2Mimnt.Tests.Mcp;

public sealed class McpServerTests
{
    [Fact]
    public void BuildTools_ShouldExposeEveryCliCommandWithUniqueValidNames()
    {
        var catalog = CliCommandCatalog.Build();
        var tools = McpServerHost.BuildTools(new McpCommandRunner("unused.exe"));

        Assert.Equal(catalog.Commands.Count, tools.Count);
        Assert.Equal(tools.Count, tools.Select(tool => tool.ProtocolTool.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.All(tools, tool =>
        {
            Assert.Matches("^[A-Za-z0-9_]{1,64}$", tool.ProtocolTool.Name);
            Assert.Contains("用法", tool.ProtocolTool.Description);
        });
        Assert.Contains(tools, tool => tool.ProtocolTool.Name == "mod_list");
        Assert.Contains(tools, tool => tool.ProtocolTool.Name == "game_scheduling_topology");
    }

    [Fact]
    public void CreateStartInfo_ShouldKeepLiteralYesAfterSeparator()
    {
        var runner = new McpCommandRunner(@"C:\Tools\HD2Mimnt.Cli.exe");
        var descriptor = CliCommandCatalog.Build().Commands.Single(command => command.Name == "mod show");

        var startInfo = runner.CreateStartInfo(descriptor, ["--", "--yes"], confirmed: false, runInBackground: true);

        var tokens = startInfo.ArgumentList.ToArray();
        Assert.Equal("--", tokens[5]);
        Assert.Equal("mod", tokens[6]);
        Assert.Equal("show", tokens[7]);
        Assert.Equal("--", tokens[8]);
        Assert.Equal("--yes", tokens[9]);
        Assert.DoesNotContain("--yes", tokens.Take(5));
        Assert.Contains("--async", tokens.Take(5));
    }

    [Fact]
    public async Task StdioServer_ShouldListToolsExecuteReadOnlyCommandAndRejectUnconfirmedWrite()
    {
        var root = NewDataDirectory();
        try
        {
            await using var client = await ConnectAsync(root);
            var tools = await client.ListToolsAsync(cancellationToken: CancellationToken.None);
            Assert.Contains(tools, tool => tool.Name == "status");
            Assert.Contains(tools, tool => tool.Name == "profile_create");

            var status = await client.CallToolAsync("status", new Dictionary<string, object?>(),
                cancellationToken: CancellationToken.None);
            Assert.False(status.IsError, ResultText(status));
            Assert.Equal(0, status.StructuredContent!.Value.GetProperty("exitCode").GetInt32());

            var limited = await client.CallToolAsync("mod_list",
                new Dictionary<string, object?> { ["arguments"] = new[] { "--limit", "1" } },
                cancellationToken: CancellationToken.None);
            Assert.False(limited.IsError, ResultText(limited));

            var rejected = await client.CallToolAsync("profile_create",
                new Dictionary<string, object?> { ["arguments"] = new[] { "MCP 未确认配置" } },
                cancellationToken: CancellationToken.None);
            Assert.True(rejected.IsError);
            Assert.Contains("elicitation", ResultText(rejected));
        }
        finally
        {
            StopDaemon(root);
            DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task StdioServer_ShouldExecuteWriteOnlyAfterExplicitConfirmation()
    {
        var root = NewDataDirectory();
        var approve = false;
        var elicitationCount = 0;
        try
        {
            await using var client = await ConnectAsync(root, (_, _) =>
            {
                elicitationCount++;
                return ValueTask.FromResult(new ElicitResult
                {
                    Action = approve ? "accept" : "decline",
                    Content = new Dictionary<string, JsonElement> { ["confirm"] = JsonSerializer.SerializeToElement(approve) }
                });
            });

            var arguments = new Dictionary<string, object?> { ["arguments"] = new[] { "MCP 确认配置" } };
            var declined = await client.CallToolAsync("profile_create", arguments,
                cancellationToken: CancellationToken.None);
            Assert.True(declined.IsError);
            Assert.True(declined.StructuredContent!.Value.GetProperty("requiresYes").GetBoolean());

            approve = true;
            var accepted = await client.CallToolAsync("profile_create", arguments,
                cancellationToken: CancellationToken.None);
            Assert.False(accepted.IsError, ResultText(accepted));
            Assert.Equal(0, accepted.StructuredContent!.Value.GetProperty("exitCode").GetInt32());
            Assert.Equal(2, elicitationCount);

            var profiles = await client.CallToolAsync("profile_list", new Dictionary<string, object?>(),
                cancellationToken: CancellationToken.None);
            Assert.Contains("MCP 确认配置", ResultText(profiles));
        }
        finally
        {
            StopDaemon(root);
            DeleteDirectory(root);
        }
    }

    private static async Task<McpClient> ConnectAsync(string dataDirectory, Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>>? elicitation = null)
    {
        var agentPath = Path.Combine(AppContext.BaseDirectory, "HD2Mimnt.Agent.exe");
        Assert.True(File.Exists(agentPath), $"未找到测试服务端：{agentPath}");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = agentPath,
            Arguments = ["mcp"],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["HD2MIMNT_DATA_PATH"] = dataDirectory,
                ["HD2MIMNT_NO_DAEMON"] = "1"
            }
        });
        var options = new McpClientOptions();
        if (elicitation != null)
        {
            options.Capabilities = new ClientCapabilities
            {
                Elicitation = new ElicitationCapability { Form = new FormElicitationCapability() }
            };
            options.Handlers = new McpClientHandlers { ElicitationHandler = elicitation };
        }
        return await McpClient.CreateAsync(transport, options, cancellationToken: CancellationToken.None);
    }

    private static string ResultText(CallToolResult result)
        => string.Join('\n', result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    private static string NewDataDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hd2mimnt-mcp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void StopDaemon(string dataDirectory)
    {
        var cliPath = Path.Combine(AppContext.BaseDirectory, "HD2Mimnt.Cli.exe");
        if (!File.Exists(cliPath)) return;
        var startInfo = new ProcessStartInfo
        {
            FileName = cliPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("daemon");
        startInfo.ArgumentList.Add("stop");
        startInfo.ArgumentList.Add("--json");
        startInfo.Environment["HD2MIMNT_DATA_PATH"] = dataDirectory;
        using var process = Process.Start(startInfo);
        if (process == null) return;
        if (!process.WaitForExit(10_000)) process.Kill(entireProcessTree: true);
    }

    private static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Delete(path, recursive: true); return; }
            catch (IOException) when (attempt < 4) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) when (attempt < 4) { Thread.Sleep(100); }
        }
    }
}
