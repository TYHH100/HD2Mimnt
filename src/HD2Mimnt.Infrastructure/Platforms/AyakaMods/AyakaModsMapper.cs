using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using HD2Mimnt.Core.Entities;

namespace HD2Mimnt.Infrastructure.Platforms.AyakaMods;

internal static class AyakaModsMapper
{
    private static readonly Regex HtmlScriptOrStyle = new(@"<(script|style)\b[^>]*>.*?</\1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex HtmlLineBreak = new(@"<br\s*/?>|</(?:p|div|h[1-6]|tr|blockquote|pre|ul|ol|table)\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HtmlListItem = new(@"<li\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HtmlTag = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex ExtraBlankLines = new(@"\n{3,}", RegexOptions.Compiled);

    public static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var result) ? result : default;
    public static string Text(JsonElement value, string name) => Property(value, name).ToString();
    public static long Number(JsonElement value, string name) => long.TryParse(Text(value, name), out var result) ? result : 0;
    public static List<JsonElement> Array(JsonElement value, string name, string? alternate = null)
    {
        var array = Property(value, name);
        if (array.ValueKind == JsonValueKind.Undefined && alternate != null) array = Property(value, alternate);
        if (array.ValueKind != JsonValueKind.Array) throw new JsonException($"A 网响应缺少 {name} 列表。");
        return array.EnumerateArray().ToList();
    }
    public static DateTime? Timestamp(JsonElement value, string name)
    {
        var number = Number(value, name);
        return number > 0 && number <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(number).UtcDateTime : null;
    }
    public static string VersionId(JsonElement version) => AyakaModsApiClient.Id(
        Property(version, "mod_version_id").ValueKind != JsonValueKind.Undefined ? Text(version, "mod_version_id") : Text(version, "version_id"));

    public static PlatformModInfo Mod(JsonElement mod)
    {
        var id = AyakaModsApiClient.Id(Text(mod, "mod_id"));
        return new()
        {
            Id = id, Name = Text(mod, "title"),
            // 详情新增 description_parsed（HTML）：转为纯文本展示；缺失时保留原描述或简介。
            Description = PlainText(Text(mod, "description_parsed")) is { Length: > 0 } parsed ? parsed
                : PlainText(Text(mod, "description")) is { Length: > 0 } raw ? raw : Text(mod, "tag_line"),
            Author = Text(mod, "username"),
            AuthorUrl = Text(Property(mod, "User"), "view_url") is { Length: > 0 } authorUrl
                && Uri.TryCreate(authorUrl, UriKind.Absolute, out var authorUri) && authorUri.Scheme == "https"
                && authorUri.Host == "ayakamods.com" && authorUri.UserInfo.Length == 0 ? authorUri.AbsoluteUri : null,
            Version = Text(mod, "version") is { Length: > 0 } currentVersion ? currentVersion : Text(mod, "version_string"),
            UpdatedAt = Timestamp(mod, "last_update"), DownloadCount = Number(mod, "download_count"),
            ThumbnailUrl = Text(mod, "icon_url"),
            Metadata = new() { ["mod_page_url"] = $"https://ayakamods.com/mods/{id}/", ["ayaka_game_id"] = Text(mod, "game_id") }
        };
    }

    /// <summary>把 A 网详情返回的 HTML 片段转为可读纯文本；无标签的原文只规范空白。</summary>
    public static string PlainText(string markup)
    {
        if (string.IsNullOrWhiteSpace(markup)) return string.Empty;
        var text = markup;
        if (text.IndexOf('<') >= 0)
        {
            text = HtmlScriptOrStyle.Replace(text, string.Empty);
            text = HtmlLineBreak.Replace(text, "\n");
            text = HtmlListItem.Replace(text, "\n- ");
            text = HtmlTag.Replace(text, string.Empty);
        }
        if (text.IndexOf('&') >= 0) text = WebUtility.HtmlDecode(text);
        text = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\u00a0', ' ');
        var lines = text.Split('\n').Select(line => line.TrimEnd());
        return ExtraBlankLines.Replace(string.Join("\n", lines), "\n\n").Trim();
    }

    public static List<PlatformModFile> Files(IEnumerable<JsonElement> versions, string? versionFilter)
    {
        var result = new List<PlatformModFile>();
        foreach (var version in versions.OrderByDescending(v => Number(v, "release_date")))
        {
            var versionId = VersionId(version);
            var label = Text(version, "version_string") is { Length: > 0 } versionLabel ? versionLabel : $"#{versionId}";
            if (versionFilter != null && label != versionFilter) continue;
            var uploadedAt = Timestamp(version, "release_date");
            var description = Text(version, "description");
            // External-only versions are opened on the source website, never treated as ZIPs.
            var files = Property(version, "files");
            var attachments = 0;
            if (files.ValueKind == JsonValueKind.Array)
            {
                foreach (var file in files.EnumerateArray())
                {
                    var attachment = AyakaModsApiClient.Id(Text(file, "id"));
                    attachments++;
                    result.Add(new()
                    {
                        Id = $"ayaka-file:{versionId}:{attachment}", WebsiteFileId = attachment,
                        Name = Text(file, "filename"), FileName = Text(file, "filename"), Size = Number(file, "size"),
                        Version = label, UploadedAt = uploadedAt, Description = description
                    });
                }
            }
            // 线上版本接口已不返回 files[]：每个版本对应网站上的一个下载，按版本身份生成条目；
            // 文件名与大小未知，浏览器接管时由用户手动选择下载完成的文件。
            if (attachments == 0)
                result.Add(new()
                {
                    Id = $"ayaka-file:{versionId}", WebsiteFileId = versionId,
                    Name = label, FileName = "", Size = 0, Version = label, UploadedAt = uploadedAt, Description = description
                });
        }
        return result;
    }
}
