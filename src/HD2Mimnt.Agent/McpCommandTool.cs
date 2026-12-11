using System.ComponentModel;
using System.Text.Json;
using HD2Mimnt.Application.Cli;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HD2Mimnt.Agent;

internal sealed class McpCommandTool(CliCommandDescriptor descriptor, McpCommandRunner runner)
{
    private static readonly JsonSerializerOptions ResultOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public async Task<CallToolResult> InvokeAsync(
        McpServer server,
        RequestContext<CallToolRequestParams> context,
        [Description("按 CLI 顺序传入的位置参数和子命令选项，例如 [\"--search\", \"关键词\"]。")] string[]? arguments = null,
        [Description("提交到后台任务中心；适用于导入、部署、下载等长操作，随后调用 task_show/task_wait。")] bool runInBackground = false,
        CancellationToken cancellationToken = default)
    {
        var args = arguments ?? [];
        if (args.Any(argument => argument == null) || args.Length > 256 || args.Sum(argument => argument!.Length + 1) > 60 * 1024)
            return Error("参数无效或过长，请缩小 arguments。", descriptor.Name);

        try
        {
            if (descriptor.RequiresYes && !await ConfirmAsync(server, args, cancellationToken))
                return Error("用户未确认，操作未执行。", descriptor.Name, requiresYes: true);

            var outcome = await runner.ExecuteAsync(descriptor, args, descriptor.RequiresYes, runInBackground,
                server, context, cancellationToken);
            return Result(outcome);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or JsonException)
        {
            return Error($"MCP 命令执行失败：{ex.Message}", descriptor.Name);
        }
    }

    private async Task<bool> ConfirmAsync(McpServer server, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var parameterText = JsonSerializer.Serialize(arguments, ResultOptions);
        ElicitResult response;
        try
        {
            response = await server.ElicitAsync(new ElicitRequestParams
            {
                Message = $"确认执行 HD2Mimnt 操作“{descriptorUsage}”？\n参数：{parameterText}",
                RequestedSchema = new ElicitRequestParams.RequestSchema
                {
                    Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                    {
                        ["confirm"] = new ElicitRequestParams.BooleanSchema
                        {
                            Title = "确认操作",
                            Description = "勾选后执行；取消或拒绝不会修改管理器数据。"
                        }
                    }
                }
            }, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException("当前 MCP 客户端不支持 elicitation，无法确认破坏性操作。请改用支持确认的客户端，或只调用只读工具。", ex);
        }

        return response.IsAccepted && response.Content?.TryGetValue("confirm", out var confirm) == true &&
               confirm.ValueKind == JsonValueKind.True;
    }

    private string descriptorUsage => $"{descriptor.Name}\n{descriptor.Usage}";

    private static CallToolResult Error(string message, string command, bool requiresYes = false)
        => Result(new McpCommandOutcome(2, message, null, requiresYes, command));

    private static CallToolResult Result(McpCommandOutcome outcome)
    {
        var json = JsonSerializer.Serialize(outcome, ResultOptions);
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = json }],
            StructuredContent = JsonSerializer.SerializeToElement(outcome, ResultOptions),
            IsError = outcome.ExitCode != 0
        };
    }
}
