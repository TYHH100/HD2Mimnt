using System.Text.Json;
using HD2Mimnt.Core.Hd2IAS;
using HD2Mimnt.Core.IPC;
using HD2Mimnt.Infrastructure.ModelConversion.Ias2;

namespace HD2Mimnt.Worker;

/// <summary>
/// 在独立进程执行 IAS 2.0 转换：普通护甲替换走原版骨架反查，带骨骼包的模型走配对路线。
/// 两条路线都输出标准 HD2MM 模型（入库写文件夹、导出写 ZIP），主程序只负责入库、打标记与配置开关。
/// </summary>
public sealed class Ias2ConversionWorkerTask : IWorkerTask
{
    public async Task ExecuteAsync(IWorkerTaskHost host, ExecuteWorkerCommand command,
        CancellationToken cancellationToken)
    {
        var arguments = command.Arguments;
        var components = Optional(arguments, "Components")?
            .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var reporter = new WorkerProgressReporter(host, cancellationToken);
        var progress = new InlineProgress<Ias2BuildProgress>(value => reporter.Report(value.Percent, value.Stage));
        Ias2ArtifactResult result;
        try
        {
            var request = new Ias2ConvertRequest(
                Required(arguments, "ModPath"),
                Required(arguments, "Name"),
                Optional(arguments, "Author") ?? string.Empty,
                Required(arguments, "GameDataRoot"),
                Required(arguments, "OutputDirectory"),
                components,
                Optional(arguments, "RigPackPath"),
                Optional(arguments, "PackageAsZip") is not "false",
                Optional(arguments, "ThumbnailPath"));
            result = await new Ias2Converter().BuildAsync(request, progress, cancellationToken);
        }
        finally
        {
            try { reporter.Flush(); } catch { }
        }

        await host.SendCompletedAsync(true, result.Name, cancellationToken: cancellationToken,
            data: JsonSerializer.Serialize(result));
    }

    private static string Required(IReadOnlyDictionary<string, string> arguments, string key)
        => arguments.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException("IAS 2.0 转换缺少参数：" + key);

    private static string? Optional(IReadOnlyDictionary<string, string> arguments, string key)
        => arguments.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
