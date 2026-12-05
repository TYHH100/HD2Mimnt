using System.Text.Json;
using HD2Mimnt.Application.Cli;

namespace HD2Mimnt.Application.Services;

public sealed class McpSupportService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public McpSupportService(string agentExecutablePath, string? dataPath = null)
    {
        AgentExecutablePath = agentExecutablePath;
        var commands = CliCommandCatalog.Build().Commands.ToList();
        ToolCount = commands.Count;
        ConfirmationToolCount = commands.Count(command => command.RequiresYes);

        var server = new Dictionary<string, object>
        {
            ["command"] = agentExecutablePath,
            ["args"] = new[] { "mcp" }
        };
        if (!string.IsNullOrWhiteSpace(dataPath))
            server["env"] = new Dictionary<string, string> { ["HD2MIMNT_DATA_PATH"] = dataPath };

        ConfigurationJson = JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object> { ["hd2mimnt"] = server }
        }, JsonOptions);
    }

    public string AgentExecutablePath { get; }
    public bool IsAvailable => File.Exists(AgentExecutablePath);
    public int ToolCount { get; }
    public int ConfirmationToolCount { get; }
    public string ConfigurationJson { get; }
}
