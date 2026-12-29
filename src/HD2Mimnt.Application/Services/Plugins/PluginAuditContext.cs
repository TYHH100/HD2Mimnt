using System.Collections.Concurrent;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// 当前正在执行的插件操作追踪上下文（按插件维度）。
///
/// 插件服务在调用宿主执行命令/事件前登记追踪标识，宿主监听循环处理
/// AI、数据、存储、配置等子调用时读取同一标识，从而把一次顶层操作
/// 与其内部调用串成调用链。同一插件的命令与事件由服务层串行门保证互不重叠，
/// 因此按插件保存单个当前标识不会串链。
/// </summary>
public sealed class PluginAuditContext
{
    private readonly ConcurrentDictionary<string, string> _currentTraces = new(StringComparer.Ordinal);

    public string? CurrentTraceId(string pluginId)
        => _currentTraces.TryGetValue(pluginId, out var traceId) ? traceId : null;

    public void SetTrace(string pluginId, string? traceId)
    {
        if (string.IsNullOrWhiteSpace(traceId))
        {
            _currentTraces.TryRemove(pluginId, out _);
        }
        else
        {
            _currentTraces[pluginId] = traceId;
        }
    }

    /// <summary>登记追踪标识并在作用域结束时恢复原值。</summary>
    public IDisposable BeginTrace(string pluginId, string traceId)
    {
        var previous = CurrentTraceId(pluginId);
        SetTrace(pluginId, traceId);
        return new TraceScope(this, pluginId, traceId, previous);
    }

    private sealed class TraceScope : IDisposable
    {
        private readonly PluginAuditContext _context;
        private readonly string _pluginId;
        private readonly string _traceId;
        private readonly string? _previous;
        private bool _disposed;

        public TraceScope(PluginAuditContext context, string pluginId, string traceId, string? previous)
        {
            _context = context;
            _pluginId = pluginId;
            _traceId = traceId;
            _previous = previous;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            // 只清理仍属于自己的标识，避免嵌套或并发场景误删后续追踪
            if (string.Equals(_context.CurrentTraceId(_pluginId), _traceId, StringComparison.Ordinal))
            {
                _context.SetTrace(_pluginId, _previous);
            }
        }
    }
}
