using System.Text;
using System.Text.RegularExpressions;

namespace HD2Mimnt.Infrastructure.ModelConversion;

public sealed record IasRouteOption(string Id, string Name, int Order, IReadOnlyDictionary<string, string> Routes, IReadOnlyList<string> Units);

public sealed record IasRoutePart(string Id, string Name, string Slot, string Default, int Selected, IReadOnlyList<IasRouteOption> Options);

/// <summary>原模组 difference 描述中的自由部件开关，供模型预览读取部件分组。</summary>
public static class IasRoutes
{
    private static readonly Regex HexIdPattern = new("\\A0x[0-9a-fA-F]{1,16}\\z", RegexOptions.Compiled);

    public static IReadOnlyList<IasRoutePart> ReadParts(IReadOnlyDictionary<string, byte[]> members)
    {
        var parts = new List<IasRoutePart>();
        var partIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, raw) in members.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (!name.EndsWith(".difference.ini", StringComparison.OrdinalIgnoreCase)) continue;
            var entries = Records(Encoding.UTF8.GetString(raw).TrimStart('\uFEFF')).ToList();
            var header = entries.Where(entry => entry.Key is "manifest_version" or "difference_logic" or "domain")
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
            IasBinary.Require(header.GetValueOrDefault("manifest_version") == "6"
                              && header.GetValueOrDefault("difference_logic") == "free_parts", "unsupported difference version");
            foreach (var part in ParseParts(entries))
            {
                IasBinary.Require(partIds.Add(part.Id), "duplicate part");
                parts.Add(part);
            }
        }
        return parts;
    }

    private static List<IasRoutePart> ParseParts(List<(string Key, string Value)> entries)
    {
        var pending = new List<PendingPart>();
        var indexById = new Dictionary<string, PendingPart>(StringComparer.Ordinal);
        PendingPart Get(string id) => indexById.TryGetValue(id, out var part)
            ? part
            : throw new InvalidDataException("模型数据检查：" + "missing free part " + id);
        foreach (var (key, value) in entries)
        {
            var fields = value.Split(',');
            switch (key)
            {
                case "free_part":
                {
                    IasBinary.Require(fields.Length == 3, "free-part field count");
                    var part = new PendingPart(fields[0], fields[1], fields[1], fields[2]);
                    IasBinary.Require(indexById.TryAdd(part.Id, part), "duplicate part");
                    pending.Add(part);
                    break;
                }
                case "free_part_display_name":
                {
                    IasBinary.Require(fields.Length >= 2, "free-part display field count");
                    Get(fields[0]).Name = string.Join(',', fields.Skip(1));
                    break;
                }
                case "free_option":
                {
                    IasBinary.Require(fields.Length == 3, "free-option field count");
                    var part = Get(fields[0]);
                    var order = int.Parse(fields[2], System.Globalization.CultureInfo.InvariantCulture);
                    IasBinary.Require(order == part.Options.Count, "part option order");
                    part.Options.Add(new PendingOption(fields[1], fields[1]));
                    break;
                }
                case "free_option_display_name":
                {
                    IasBinary.Require(fields.Length >= 3, "free-option display field count");
                    var option = Get(fields[0]).Options.First(item => item.Id == fields[1]);
                    option.Name = string.Join(',', fields.Skip(2));
                    break;
                }
                case "free_route":
                {
                    IasBinary.Require(fields.Length == 5, "free-route field count");
                    var option = Get(fields[0]).Options.First(item => item.Id == fields[1]);
                    var native = HexId(fields[2]);
                    _ = HexId(fields[3]);
                    var published = HexId(fields[4]);
                    IasBinary.Require(!option.Routes.TryGetValue(native, out var existing) || existing == published, "duplicate option slot");
                    option.Routes[native] = published;
                    option.Units.Add(published);
                    break;
                }
            }
        }
        var result = new List<IasRoutePart>();
        foreach (var part in pending)
        {
            IasBinary.Require(part.Options.Count > 0 && part.Options.Any(option => option.Id == part.Default), "invalid part default");
            var selected = part.Options.FindIndex(option => option.Id == part.Default) + 1;
            result.Add(new IasRoutePart(part.Id, part.Name, part.Slot, part.Default, selected,
                part.Options.Select((option, order) => new IasRouteOption(option.Id, option.Name, order,
                    option.Routes, option.Units)).ToList()));
        }
        return result;
    }

    private static List<(string Key, string Value)> Records(string text)
    {
        var result = new List<(string, string)>();
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var separator = trimmed.IndexOf('=');
            IasBinary.Require(separator > 0, "manifest expected key=value");
            result.Add((trimmed[..separator], trimmed[(separator + 1)..]));
        }
        return result;
    }

    private static string HexId(string value)
    {
        IasBinary.Require(HexIdPattern.IsMatch(value), "manifest resource ID");
        return ulong.Parse(value[2..], System.Globalization.NumberStyles.HexNumber).ToString("x16");
    }

    private sealed class PendingPart(string id, string name, string slot, string defaultValue)
    {
        public string Id { get; } = id;
        public string Name { get; set; } = name;
        public string Slot { get; } = slot;
        public string Default { get; } = defaultValue;
        public List<PendingOption> Options { get; } = [];
    }

    private sealed class PendingOption(string id, string name)
    {
        public string Id { get; } = id;
        public string Name { get; set; } = name;
        public Dictionary<string, string> Routes { get; } = new(StringComparer.Ordinal);
        public List<string> Units { get; } = [];
    }
}
