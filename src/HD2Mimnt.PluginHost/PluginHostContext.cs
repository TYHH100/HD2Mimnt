using HD2Mimnt.Core.IPC;
using HD2Mimnt.PluginSDK;
using HD2Mimnt.Core;

namespace HD2Mimnt.PluginHost;

/// <summary>
/// Implementation of IPluginLogger that sends logs via IPC
/// </summary>
public class PluginHostLogger : IPluginLogger
{
    private readonly Action<string, string, Exception?> _logCallback;

    public PluginHostLogger(Action<string, string, Exception?> logCallback)
    {
        _logCallback = logCallback;
    }

    public void Info(string message)
    {
        _logCallback("Info", message, null);
    }

    public void Warning(string message)
    {
        _logCallback("Warning", message, null);
    }

    public void Error(string message, Exception? exception = null)
    {
        _logCallback("Error", message, exception);
    }

    public void Debug(string message)
    {
        _logCallback("Debug", message, null);
    }
}

/// <summary>
/// 宿主侧 SDK 操作上报回调：把存储/配置等本地操作告知主程序写入审计日志。
/// 参数依次为类别、动作、目标、附加说明、是否成功、错误信息。
/// </summary>
public delegate Task PluginAuditReporter(string kind, string action, string? target, string? detail, bool success, string? error);

/// <summary>
/// Implementation of IPluginStorage with sandbox restrictions。
/// 权限以随 LoadPluginCommand 下发的快照本地判定（<paramref name="permissionCheck"/>）。
/// </summary>
public class PluginHostStorage : IPluginStorage
{
    private readonly string _pluginDataDirectory;
    private readonly Func<string, bool>? _permissionCheck;
    private readonly PluginAuditReporter? _auditReporter;

    public PluginHostStorage(string pluginId, Func<string, bool>? permissionCheck = null, PluginAuditReporter? auditReporter = null)
    {
        _permissionCheck = permissionCheck;
        _auditReporter = auditReporter;
        var baseDir = Path.Combine(
            Environment.GetEnvironmentVariable("HD2MIMNT_RUNTIME_DATA_PATH") ?? RuntimeDataPaths.GetDefaultApplicationDataPath(),
            "Plugins",
            pluginId);

        Directory.CreateDirectory(baseDir);
        _pluginDataDirectory = baseDir;
    }

    private void EnsurePermission(string permission)
    {
        if (_permissionCheck is { } check && !check(permission))
        {
            throw new UnauthorizedAccessException($"插件没有 '{permission}' 权限");
        }
    }

    private async Task ReportAsync(string action, string? target, string? detail, bool success, string? error)
    {
        if (_auditReporter is null) return;
        try
        {
            await _auditReporter("storage", action, target, detail, success, error);
        }
        catch
        {
            // 审计上报失败不影响存储操作本身
        }
    }

    private void ReportSync(string action, string? target, string? detail, bool success, string? error)
        => ReportAsync(action, target, detail, success, error).GetAwaiter().GetResult();

    public string GetDataDirectory() => _pluginDataDirectory;

    public async Task<string> ReadFileAsync(string fileName, CancellationToken cancellationToken = default)
    {
        try
        {
            EnsurePermission(PluginPermissions.StorageRead);
            var filePath = GetSafePath(fileName);
            var content = await File.ReadAllTextAsync(filePath, cancellationToken);
            await ReportAsync("read", fileName, $"{content.Length} chars", true, null);
            return content;
        }
        catch (Exception ex)
        {
            await ReportAsync("read", fileName, null, false, ex.Message);
            throw;
        }
    }

    public async Task WriteFileAsync(string fileName, string content, CancellationToken cancellationToken = default)
    {
        try
        {
            EnsurePermission(PluginPermissions.StorageWrite);
            var filePath = GetSafePath(fileName);
            await File.WriteAllTextAsync(filePath, content, cancellationToken);
            await ReportAsync("write", fileName, $"{content?.Length ?? 0} chars", true, null);
        }
        catch (Exception ex)
        {
            await ReportAsync("write", fileName, null, false, ex.Message);
            throw;
        }
    }

    public bool FileExists(string fileName)
    {
        try
        {
            EnsurePermission(PluginPermissions.StorageRead);
            var filePath = GetSafePath(fileName);
            var exists = File.Exists(filePath);
            ReportSync("exists", fileName, exists ? "found" : "missing", true, null);
            return exists;
        }
        catch (Exception ex)
        {
            ReportSync("exists", fileName, null, false, ex.Message);
            throw;
        }
    }

    public async Task DeleteFileAsync(string fileName, CancellationToken cancellationToken = default)
    {
        try
        {
            EnsurePermission(PluginPermissions.StorageWrite);
            var filePath = GetSafePath(fileName);
            File.Delete(filePath);
            await ReportAsync("delete", fileName, null, true, null);
        }
        catch (Exception ex)
        {
            await ReportAsync("delete", fileName, null, false, ex.Message);
            throw;
        }
    }

    private string GetSafePath(string fileName)
    {
        // Prevent directory traversal
        var sanitized = Path.GetFileName(fileName);
        return Path.Combine(_pluginDataDirectory, sanitized);
    }
}

/// <summary>
/// Implementation of IPluginConfiguration (stored locally)
/// </summary>
public class PluginHostConfiguration : IPluginConfiguration
{
    private readonly Dictionary<string, string> _config = new();
    private readonly string _configFilePath;
    private readonly Func<string, bool>? _permissionCheck;
    private readonly PluginAuditReporter? _auditReporter;

    public PluginHostConfiguration(string pluginId, Func<string, bool>? permissionCheck = null, PluginAuditReporter? auditReporter = null)
    {
        _permissionCheck = permissionCheck;
        _auditReporter = auditReporter;
        var baseDir = Path.Combine(
            Environment.GetEnvironmentVariable("HD2MIMNT_RUNTIME_DATA_PATH") ?? RuntimeDataPaths.GetDefaultApplicationDataPath(),
            "Plugins",
            pluginId);

        Directory.CreateDirectory(baseDir);
        _configFilePath = Path.Combine(baseDir, "plugin.config.json");

        LoadConfig();
    }

    private void EnsureWritePermission()
    {
        if (_permissionCheck is { } check && !check(PluginPermissions.ConfigWrite))
        {
            throw new UnauthorizedAccessException($"插件没有 '{PluginPermissions.ConfigWrite}' 权限");
        }
    }

    private async Task ReportAsync(string action, string? target, string? detail, bool success, string? error)
    {
        if (_auditReporter is null) return;
        try
        {
            await _auditReporter("config", action, target, detail, success, error);
        }
        catch
        {
            // 审计上报失败不影响配置操作本身
        }
    }

    private void ReportSync(string action, string? target, string? detail, bool success, string? error)
        => ReportAsync(action, target, detail, success, error).GetAwaiter().GetResult();

    public string? Get(string key)
    {
        var value = _config.GetValueOrDefault(key);
        ReportSync("get", key, value is null ? "missing" : $"{value.Length} chars", true, null);
        return value;
    }

    public async Task SetAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        try
        {
            EnsureWritePermission();
            _config[key] = value;
            await SaveConfigAsync(cancellationToken);
            await ReportAsync("set", key, $"{value?.Length ?? 0} chars", true, null);
        }
        catch (Exception ex)
        {
            await ReportAsync("set", key, null, false, ex.Message);
            throw;
        }
    }

    public IEnumerable<string> GetKeys()
    {
        ReportSync("list", null, $"{_config.Count} keys", true, null);
        return _config.Keys;
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            EnsureWritePermission();
            _config.Remove(key);
            await SaveConfigAsync(cancellationToken);
            await ReportAsync("delete", key, null, true, null);
        }
        catch (Exception ex)
        {
            await ReportAsync("delete", key, null, false, ex.Message);
            throw;
        }
    }

    private void LoadConfig()
    {
        if (File.Exists(_configFilePath))
        {
            var json = File.ReadAllText(_configFilePath);
            var loaded = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (loaded != null)
            {
                _config.Clear();
                foreach (var kvp in loaded)
                {
                    _config[kvp.Key] = kvp.Value;
                }
            }
        }
    }

    private async Task SaveConfigAsync(CancellationToken cancellationToken)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(_config);
        await File.WriteAllTextAsync(_configFilePath, json, cancellationToken);
    }
}

/// <summary>
/// Implementation of IPluginContext
/// </summary>
public class PluginHostContext : IPluginContext
{
    public IPluginLogger Logger { get; }
    public IPluginStorage Storage { get; }
    public IPluginModAccess ModAccess { get; }
    public IPluginConfiguration Configuration { get; }
    public IPluginAiClient AI { get; }
    public IPluginDeploymentAccess Deployment { get; }
    public IPluginArchiveAccess Archive { get; }

    public PluginHostContext(
        IPluginLogger logger,
        IPluginStorage storage,
        IPluginModAccess modAccess,
        IPluginConfiguration configuration,
        IPluginAiClient ai,
        IPluginDeploymentAccess? deployment = null,
        IPluginArchiveAccess? archive = null)
    {
        Logger = logger;
        Storage = storage;
        ModAccess = modAccess;
        Configuration = configuration;
        AI = ai;
        Deployment = deployment ?? UnavailablePluginDeploymentAccess.Instance;
        Archive = archive ?? UnavailablePluginArchiveAccess.Instance;
    }
}
