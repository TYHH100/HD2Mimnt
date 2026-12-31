using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// 插件审计日志的自动脱敏器。
///
/// 在密钥守卫（真实密钥、凭据格式、编码变体）之外，补充面向审计文本的启发式规则：
/// 1. 结构化 JSON 中命中敏感键名（password/token/secret/apiKey/authorization 等）的值整体替换为 ***；
/// 2. 普通文本中的 key=value / key: value 敏感赋值、Bearer 头等；
/// 3. 高熵 token（长度 ≥ 24、香农熵 ≥ 4.2 且同时含字母与数字，排除 GUID/纯十六进制）按疑似密钥脱敏；
/// 4. 用户主目录路径与邮箱地址做隐私替换；
/// 5. 超长文本按上限截断，避免审计详情无限膨胀。
/// </summary>
public sealed class PluginAuditRedactor
{
    public const int MaxSummaryLength = 600;
    public const int MaxDetailStringLength = 1200;
    public const int MaxDetailJsonLength = 16_000;

    private const string Mask = "***";
    private const int MinEntropyTokenLength = 24;
    private const double MinEntropy = 4.2;

    private static readonly JsonSerializerOptions DetailJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Regex SensitiveKeyPattern = new(
        @"(?i)(password|passwd|pwd|secret|token|api[_-]?key|apikey|authorization|cookie|session[_-]?id|credential|private[_-]?key|client[_-]?secret|connection[_-]?string|access[_-]?key)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SensitiveAssignmentPattern = new(
        @"(?i)\b(password|passwd|pwd|secret|token|api[_-]?key|apikey|authorization|cookie|session[_-]?id|credential|private[_-]?key|client[_-]?secret|connection[_-]?string|access[_-]?key)\b(\s*[:=]\s*)(""[^""]*""|'[^']*'|[^\s,;]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex UserHomePathPattern = new(
        @"(?i)([A-Z]:\\Users\\)[^\\\s""']+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex UnixHomePathPattern = new(
        @"(?i)(/home/)[^/\s""']+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex EmailPattern = new(
        @"(?i)\b[\w.+-]+@[\w.-]+\.[A-Za-z]{2,}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex HighEntropyTokenPattern = new(
        @"[A-Za-z0-9+/_=-]{24,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex GuidPattern = new(
        @"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly IPluginSecretGuard _secretGuard;

    public PluginAuditRedactor(IPluginSecretGuard secretGuard)
    {
        _secretGuard = secretGuard;
    }

    /// <summary>脱敏普通文本并按 <paramref name="maxLength"/> 截断。</summary>
    public string RedactText(string? text, out bool changed, int maxLength = MaxDetailStringLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            changed = false;
            return text ?? string.Empty;
        }

        var original = text;
        // 先按上限截断再脱敏，避免对超长文本重复执行多遍正则与熵计算
        var result = maxLength > 0 && text.Length > maxLength
            ? text[..maxLength] + "…[已截断]"
            : text;

        result = _secretGuard.Redact(result);
        result = SensitiveAssignmentPattern.Replace(result, m => $"{m.Groups[1].Value}{m.Groups[2].Value}{Mask}");
        result = UserHomePathPattern.Replace(result, $"$1{Mask}");
        result = UnixHomePathPattern.Replace(result, $"$1{Mask}");
        result = EmailPattern.Replace(result, Mask);
        result = RedactHighEntropyTokens(result);

        changed = !string.Equals(original, result, StringComparison.Ordinal);
        return result;
    }

    /// <summary>脱敏 JSON 详情：按敏感键名整体替换，其余字符串递归套用文本脱敏。</summary>
    public string? RedactJson(string? json, out bool changed)
    {
        changed = false;
        if (string.IsNullOrWhiteSpace(json))
        {
            return json;
        }

        // 超长详情不做整棵 JSON 树解析与克隆，直接按文本脱敏并截断，
        // 避免插件输出庞大内容时占用大量 CPU/内存甚至拖垮管理器。
        if (json.Length > MaxDetailJsonLength)
        {
            return RedactText(json, out changed, MaxDetailJsonLength);
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return RedactText(json, out changed, MaxDetailStringLength);
        }

        var (redacted, nodeChanged) = RedactNode(node);
        changed = nodeChanged;
        var text = redacted?.ToJsonString(DetailJsonOptions) ?? "null";
        if (text.Length > MaxDetailJsonLength)
        {
            text = text[..MaxDetailJsonLength] + "…[已截断]";
            changed = true;
        }

        return text;
    }

    private (JsonNode? Node, bool Changed) RedactNode(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                var changed = false;
                var copy = new JsonObject();
                foreach (var (key, value) in obj)
                {
                    if (SensitiveKeyPattern.IsMatch(key))
                    {
                        var masked = value is null ? null : JsonValue.Create(Mask);
                        copy[key] = masked;
                        if (value is not null && value.ToJsonString() != $"\"{Mask}\"")
                        {
                            changed = true;
                        }

                        continue;
                    }

                    var (redactedValue, valueChanged) = RedactNode(value);
                    // 原节点仍挂在被解析的文档树上，直接复用会触发“节点已有父级”，这里统一克隆
                    copy[key] = redactedValue?.DeepClone();
                    changed |= valueChanged;
                }

                return (copy, changed);
            }

            case JsonArray array:
            {
                var changed = false;
                var copy = new JsonArray();
                foreach (var item in array)
                {
                    var (redactedItem, itemChanged) = RedactNode(item);
                    copy.Add(redactedItem?.DeepClone());
                    changed |= itemChanged;
                }

                return (copy, changed);
            }

            case JsonValue value when value.TryGetValue<string>(out var text):
            {
                var redacted = RedactText(text, out var changed);
                return changed ? (JsonValue.Create(redacted), true) : (value, false);
            }

            default:
                return (node, false);
        }
    }

    private static string RedactHighEntropyTokens(string text)
    {
        return HighEntropyTokenPattern.Replace(text, match =>
        {
            var token = match.Value;
            if (GuidPattern.IsMatch(token))
            {
                return token;
            }

            if (!LooksLikeSecretToken(token))
            {
                return token;
            }

            return Mask;
        });
    }

    private static bool LooksLikeSecretToken(string token)
    {
        var hasLetter = false;
        var hasDigit = false;
        foreach (var ch in token)
        {
            if (char.IsLetter(ch)) hasLetter = true;
            else if (char.IsDigit(ch)) hasDigit = true;
        }

        if (!hasLetter || !hasDigit)
        {
            return false;
        }

        // 纯十六进制（如 SHA-256）常见于哈希摘要而非密钥，且熵上限为 4，不在此规则内
        var allHex = token.All(Uri.IsHexDigit);
        if (allHex)
        {
            return false;
        }

        return ShannonEntropy(token) >= MinEntropy;
    }

    private static double ShannonEntropy(string value)
    {
        if (value.Length == 0) return 0;

        var counts = new Dictionary<char, int>();
        foreach (var ch in value)
        {
            counts[ch] = counts.TryGetValue(ch, out var count) ? count + 1 : 1;
        }

        var entropy = 0.0;
        foreach (var count in counts.Values)
        {
            var probability = (double)count / value.Length;
            entropy -= probability * Math.Log2(probability);
        }

        return entropy;
    }
}
