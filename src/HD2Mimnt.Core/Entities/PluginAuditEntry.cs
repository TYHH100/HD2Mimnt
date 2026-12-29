using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace HD2Mimnt.Core.Entities;

/// <summary>插件审计记录的类别。Kind 用于界面分组与图标展示，不参与权限判定。</summary>
public static class PluginAuditKinds
{
    public const string Host = "host";
    public const string Command = "command";
    public const string Event = "event";
    public const string Data = "data";
    public const string Ai = "ai";
    public const string Storage = "storage";
    public const string Config = "config";
    public const string Ui = "ui";
    public const string Theme = "theme";
    public const string Security = "security";
}

/// <summary>插件审计记录的状态。</summary>
public static class PluginAuditStatuses
{
    public const string Success = "Success";
    public const string Failed = "Failed";
    public const string Denied = "Denied";
    public const string Blocked = "Blocked";
}

/// <summary>
/// 插件审计日志条目：记录一次操作或一次内部调用（调用链上的一个节点）。
///
/// 审计日志由主程序独占写入，插件进程没有任何写入、修改或删除入口；
/// 仓库只暴露追加与查询，不提供更新/删除方法。每条记录带 PrevHash/Hash 构成
/// 按插件维度的哈希链，任何删改都会在完整性校验时暴露。
/// </summary>
public class PluginAuditEntry
{
    /// <summary>哈希链起点；首条记录的 PrevHash 指向它。</summary>
    public const string GenesisHash = "GENESIS";

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string PluginId { get; set; } = string.Empty;

    /// <summary>一次顶层操作及其全部子调用共享的追踪标识；顶层记录 Id 与 TraceId 相同。</summary>
    public string TraceId { get; set; } = string.Empty;

    /// <summary>调用链父节点；顶层操作为 null，子调用指向所属顶层记录。</summary>
    public string? ParentId { get; set; }

    public string Kind { get; set; } = string.Empty;

    public string Action { get; set; } = string.Empty;

    public string Summary { get; set; } = string.Empty;

    /// <summary>结构化详情（已脱敏的 JSON）；没有详情时为 null。</summary>
    public string? DetailJson { get; set; }

    public string Status { get; set; } = PluginAuditStatuses.Success;

    /// <summary>是否属于敏感操作（AI、存储、配置、安全事件、文件内容读取等）。</summary>
    public bool IsSensitive { get; set; }

    /// <summary>写入前是否发生过脱敏替换。</summary>
    public bool IsRedacted { get; set; }

    public DateTime StartedAt { get; set; }

    public long DurationMs { get; set; }

    public string PrevHash { get; set; } = string.Empty;

    public string Hash { get; set; } = string.Empty;

    /// <summary>按固定字段顺序计算本条记录的哈希；任何字段变化都会导致哈希不匹配。</summary>
    public string ComputeHash()
    {
        var builder = new StringBuilder(512);
        AppendField(builder, Id);
        AppendField(builder, PluginId);
        AppendField(builder, TraceId);
        AppendField(builder, ParentId);
        AppendField(builder, Kind);
        AppendField(builder, Action);
        AppendField(builder, Summary);
        AppendField(builder, DetailJson);
        AppendField(builder, Status);
        AppendField(builder, IsSensitive ? "1" : "0");
        AppendField(builder, IsRedacted ? "1" : "0");
        AppendField(builder, StartedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        AppendField(builder, DurationMs.ToString(CultureInfo.InvariantCulture));
        AppendField(builder, PrevHash);

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static void AppendField(StringBuilder builder, string? value)
    {
        var text = value ?? string.Empty;
        builder.Append(text.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(text);
    }
}
