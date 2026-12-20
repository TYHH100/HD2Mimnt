namespace HD2Mimnt.Core.Analysis;

public enum ModContentQueryKind
{
    /// <summary>非内容查询或语法不完整。</summary>
    None,
    /// <summary># 后为 1–16 位十六进制：按资源 ID 前缀匹配补丁资源。</summary>
    ResourceIdPrefix,
    /// <summary># 后的非十六进制词元：优先解析为资源类型名，否则按路径片段匹配。</summary>
    Token
}

/// <summary>
/// 库页内容搜索语法解析：#资源ID前缀 / #类型名 / #路径片段。
/// 纯函数，不访问数据库与磁盘；词元语义（类型名 vs 路径）由查询服务按运行上下文决定。
/// </summary>
public sealed record ModContentQuery(ModContentQueryKind Kind, string Value)
{
    public static bool TryParse(string? text, out ModContentQuery query)
    {
        query = default!;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (trimmed.Length < 2 || trimmed[0] != '#') return false;
        var token = trimmed[1..].Trim();
        if (token.Length == 0) return false;
        // 资源 ID 为 64 位十六进制；短前缀也按 ID 处理，避免与类型名/路径混淆。
        if (token.Length <= 16 && token.All(Uri.IsHexDigit))
        {
            query = new(ModContentQueryKind.ResourceIdPrefix, token.ToLowerInvariant());
            return true;
        }
        query = new(ModContentQueryKind.Token, token.ToLowerInvariant().Replace('\\', '/'));
        return true;
    }
}
