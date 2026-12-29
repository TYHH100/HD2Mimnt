using HD2Mimnt.PluginSDK;

namespace HD2Mimnt.PluginHost;

/// <summary>编译型插件：加载程序集、实例化入口类型并扫描命令。</summary>
internal sealed class DotNetPluginRuntime : IPluginRuntime
{
    private readonly PluginLoader _loader;
    private IPlugin? _plugin;

    public DotNetPluginRuntime(PluginLoader loader, IPlugin plugin)
    {
        _loader = loader;
        _plugin = plugin;
    }

    public PluginManifest Manifest => _plugin?.Manifest ?? new PluginManifest();

    public IReadOnlyDictionary<string, IPluginCommand> Commands => _loader.Commands;

    /// <summary>命令实例化失败 + 声明了但没有实现，两类问题都算加载诊断。</summary>
    public IReadOnlyList<string> Diagnostics
    {
        get
        {
            var diagnostics = new List<string>(_loader.CommandLoadErrors);
            foreach (var declared in Manifest.Commands)
            {
                if (!Commands.ContainsKey(declared.Name))
                {
                    diagnostics.Add($"命令 '{declared.Name}' 已在 manifest 声明，但程序集中没有对应实现");
                }
            }
            return diagnostics;
        }
    }

    public bool HasRunawayExecution => false;

    public async Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken = default)
    {
        if (_plugin is null)
        {
            throw new InvalidOperationException("插件实例未创建");
        }

        await _plugin.InitializeAsync(context, cancellationToken).ConfigureAwait(false);
    }

    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        if (_plugin is { } plugin)
        {
            await plugin.ShutdownAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 把宿主事件分派给插件实现的事件接口；未实现的接口返回 null，由宿主按“无需处理”回执。
    /// 事件负载统一使用 Core 的 camelCase 选项反序列化。
    /// </summary>
    public async Task<PluginResult?> HandleEventAsync(string eventName, string? payloadJson, IPluginContext context,
        CancellationToken cancellationToken = default)
    {
        if (_plugin is null)
        {
            return null;
        }

        switch (PluginEventNames.Normalize(eventName))
        {
            case PluginEventNames.ModImported when _plugin is IModPlugin modPlugin:
            {
                var mod = Deserialize<PluginModInfo>(payloadJson);
                return mod is null ? null : await modPlugin.OnModImportedAsync(mod, cancellationToken).ConfigureAwait(false);
            }
            case PluginEventNames.ModDeleted when _plugin is IModPlugin modPlugin:
            {
                var mod = Deserialize<PluginModInfo>(payloadJson);
                return mod is null ? null : await modPlugin.OnModDeletedAsync(mod, cancellationToken).ConfigureAwait(false);
            }
            case PluginEventNames.ModAnalyze when _plugin is IAnalysisPlugin analysisPlugin:
            {
                var mod = Deserialize<PluginModInfo>(payloadJson);
                return mod is null ? null : await analysisPlugin.AnalyzeModAsync(mod, cancellationToken).ConfigureAwait(false);
            }
            case PluginEventNames.DeploymentPre when _plugin is IDeploymentPlugin deploymentPlugin:
            {
                var deployment = Deserialize<PluginDeploymentContext>(payloadJson);
                return deployment is null
                    ? null
                    : await deploymentPlugin.OnPreDeployAsync(deployment, cancellationToken).ConfigureAwait(false);
            }
            case PluginEventNames.DeploymentPost when _plugin is IDeploymentPlugin deploymentPlugin:
            {
                var deployment = Deserialize<PluginDeploymentContext>(payloadJson);
                return deployment is null
                    ? null
                    : await deploymentPlugin.OnPostDeployAsync(deployment, cancellationToken).ConfigureAwait(false);
            }
            default:
                return null;
        }
    }

    private static T? Deserialize<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<T>(json, Core.IPC.PluginDataJson.Options);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _plugin = null;
        _loader.Dispose();
    }
}
