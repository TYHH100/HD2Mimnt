using System.Text;
using HD2Mimnt.Application.Cli;
using HD2Mimnt.Core.Platforms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace HD2Mimnt.Agent;

internal static class McpServerHost
{
    public static async Task RunAsync(string[] args)
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = Encoding.UTF8;

        var cliPath = Environment.GetEnvironmentVariable("HD2MIMNT_CLI_EXE");
        if (string.IsNullOrWhiteSpace(cliPath))
            cliPath = ExecutablePathResolver.Resolve(AppContext.BaseDirectory, "HD2Mimnt.Cli");

        var runner = new McpCommandRunner(cliPath);
        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithTools(BuildTools(runner));

        await builder.Build().RunAsync();
    }

    internal static IReadOnlyList<McpServerTool> BuildTools(McpCommandRunner runner)
    {
        var method = typeof(McpCommandTool).GetMethod(nameof(McpCommandTool.InvokeAsync))
            ?? throw new InvalidOperationException("找不到 MCP 命令入口。");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var tools = new List<McpServerTool>();
        foreach (var descriptor in CliCommandCatalog.Build().Commands)
        {
            var name = ToToolName(descriptor.Name);
            if (!names.Add(name))
                throw new InvalidOperationException($"MCP 工具名冲突：{name}");

            var description = $"{descriptor.Summary}\n用法：{descriptor.Usage}\n" +
                "arguments 按 CLI 顺序传入位置参数和子命令选项；以 -- 开头的字面值需先在 arguments 中传入 --。";
            if (descriptor.RequiresYes)
                description += "\n执行前会通过 MCP elicitation 请求用户确认；客户端不支持确认时拒绝执行。";

            tools.Add(McpServerTool.Create(method, new McpCommandTool(descriptor, runner), new McpServerToolCreateOptions
            {
                Name = name,
                Title = descriptor.Name,
                Description = description,
                Destructive = descriptor.RequiresYes
            }));
        }
        return tools;
    }

    internal static string ToToolName(string commandName)
    {
        var name = commandName.Replace(' ', '_').Replace('-', '_');
        if (name.Length == 0 || name.Length > 64 || name.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
            throw new InvalidOperationException($"CLI 命令无法映射为 MCP 工具名：{commandName}");
        return name;
    }
}
