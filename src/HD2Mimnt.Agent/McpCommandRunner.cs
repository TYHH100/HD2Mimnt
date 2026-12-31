using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using HD2Mimnt.Application.Cli;
using HD2Mimnt.Core.IPC;
using HD2Mimnt.Core.Platforms;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HD2Mimnt.Agent;

internal sealed record McpCommandOutcome(int ExitCode, string Message, JsonElement? Data, bool RequiresYes, string Command);

internal sealed class McpCommandRunner(string cliPath)
{
    private static readonly JsonSerializerOptions PacketOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public async Task<McpCommandOutcome> ExecuteAsync(
        CliCommandDescriptor descriptor,
        IReadOnlyList<string> arguments,
        bool confirmed,
        bool runInBackground,
        McpServer server,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken)
    {
        var startInfo = CreateStartInfo(descriptor, arguments, confirmed, runInBackground);
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException($"无法启动 {ExecutablePathResolver.ExecutableName("HD2Mimnt.Cli")}。");

        process.StandardInput.Close();
        var errors = new ConcurrentQueue<string>();
        var errorTask = ReadErrorsAsync(process.StandardError, errors, cancellationToken);
        McpCommandOutcome? outcome = null;
        var lastProgress = 0;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await process.StandardOutput.ReadLineAsync(cancellationToken);
                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                using var document = JsonDocument.Parse(line);
                var root = document.RootElement.Clone();
                var frameType = root.TryGetProperty("t", out var type) && type.ValueKind == JsonValueKind.String
                    ? type.GetString()
                    : CliPipeProtocol.FrameResult;
                if (frameType == CliPipeProtocol.FrameProgress)
                {
                    if (root.TryGetProperty("percent", out var percent) && percent.ValueKind == JsonValueKind.Number &&
                        percent.TryGetDouble(out var value))
                        lastProgress = Math.Max(lastProgress, (int)Math.Round(value * 100));
                    await ReportProgressAsync(server, context, root, lastProgress, cancellationToken);
                    continue;
                }

                var result = JsonSerializer.Deserialize<CliPipeResult>(root.GetRawText(), PacketOptions)
                    ?? throw new InvalidDataException("CLI 返回了空结果。");
                outcome = new McpCommandOutcome(result.ExitCode, result.Message,
                    result.Data is JsonElement data ? data.Clone() : null, result.RequiresYes, descriptor.Name);
            }

            await process.WaitForExitAsync(cancellationToken);
            await errorTask;
            if (outcome != null) return outcome;

            var detail = string.Join('\n', errors.TakeLast(10));
            return new McpCommandOutcome(process.ExitCode == 0 ? 1 : process.ExitCode,
                string.IsNullOrWhiteSpace(detail) ? "CLI 未返回结构化结果。" : detail,
                null, false, descriptor.Name);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await StopAsync(process);
            throw;
        }
        finally
        {
            if (!process.HasExited) await StopAsync(process);
            try { await errorTask; }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    internal ProcessStartInfo CreateStartInfo(
        CliCommandDescriptor descriptor,
        IReadOnlyList<string> arguments,
        bool confirmed,
        bool runInBackground)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = cliPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("--json");
        startInfo.ArgumentList.Add("--stream");
        startInfo.ArgumentList.Add("--timeout");
        startInfo.ArgumentList.Add("1800");
        if (confirmed) startInfo.ArgumentList.Add("--yes");
        if (runInBackground) startInfo.ArgumentList.Add("--async");
        startInfo.ArgumentList.Add("--");
        foreach (var token in descriptor.Name.Split(' ')) startInfo.ArgumentList.Add(token);
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    private static async Task ReportProgressAsync(
        McpServer server,
        RequestContext<CallToolRequestParams> context,
        JsonElement frame,
        int progress,
        CancellationToken cancellationToken)
    {
        if (context.Params?.ProgressToken is not { } token) return;
        var message = frame.TryGetProperty("current", out var current) && current.ValueKind == JsonValueKind.String
            ? current.GetString()
            : frame.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
        try
        {
            await server.NotifyProgressAsync(token, new ProgressNotificationValue
            {
                Progress = progress,
                Total = 100,
                Message = message
            }, cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException && !cancellationToken.IsCancellationRequested)
        {
        }
    }

    private static async Task ReadErrorsAsync(StreamReader reader, ConcurrentQueue<string> errors, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line == null) return;
            if (!string.IsNullOrWhiteSpace(line)) errors.Enqueue(line);
        }
    }

    private static async Task StopAsync(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or TimeoutException)
        {
        }
    }
}
