using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using HD2Mimnt.Core.ModelPreview;

namespace HD2Mimnt.Core.Analysis;

/// <summary>资源引用边的解析来源。</summary>
public enum ResourceReferenceKind
{
    /// <summary>Unit 材质表声明的材质引用。</summary>
    Material = 0,
    /// <summary>Material 纹理表声明的贴图引用。</summary>
    Texture = 1,
    /// <summary>Lua 脚本中的数字 ID、十六进制 ID 或 require 模块名。</summary>
    Lua = 2,
    /// <summary>二进制载荷中出现的已知资源 ID（通用扫描）。</summary>
    Embedded = 3
}

/// <summary>补丁内一条资源对另一条资源的引用；目标可能由原版或其它模组提供。</summary>
public readonly record struct ResourceReferenceEdge(
    ulong SourceTypeId, ulong SourceResourceId, ulong TargetResourceId, ResourceReferenceKind Kind,
    string? LuaModule = null);

/// <summary>候选资源 ID 匹配器：16 位低位前筛后逐字节扫描 64 位小端整数，未对齐引用同样命中。</summary>
public sealed class ResourceIdMatcher
{
    private readonly HashSet<ulong> _ids;
    private readonly bool[] _prefilter = new bool[65536];

    public ResourceIdMatcher(IEnumerable<ulong> ids)
    {
        _ids = ids.ToHashSet();
        foreach (var id in _ids) _prefilter[(ushort)id] = true;
    }

    public int Count => _ids.Count;

    public bool Contains(ulong id) => _ids.Contains(id);

    public IReadOnlyList<ulong> Scan(ReadOnlySpan<byte> data)
    {
        if (data.Length < sizeof(ulong) || _ids.Count == 0) return [];
        var matches = new HashSet<ulong>();
        for (var offset = 0; offset <= data.Length - sizeof(ulong); offset++)
        {
            if (!_prefilter[data[offset] | (data[offset + 1] << 8)]) continue;
            var value = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, sizeof(ulong)));
            if (_ids.Contains(value)) matches.Add(value);
        }
        return matches.Count == 0 ? [] : matches.ToArray();
    }
}

/// <summary>
/// 更深一层的资源引用扫描：读取补丁内非贴图/音频资源的主数据，解析 Unit 材质表、材质纹理表、
/// Lua 引用以及载荷中出现的已知资源 ID。布局常量与 <c>PatchResourceInspectionService</c>
/// （Unit 0x70 材质表、Material 0x40/0x88 纹理表、Lua envelope）保持一致，仅做只读解析。
/// </summary>
public static class ResourceReferenceScanner
{
    public const ulong UnitTypeId = 0xe0a48d0be9a7453f;
    public const ulong MaterialTypeId = 0xeac0b497876adedf;
    public const ulong TextureTypeId = 0xcd4238c6a0c69e32;
    public const ulong LuaTypeId = 0xa14e8dfa2cd117e2;
    public const ulong RenderConfigTypeId = 0x27862fe24795319c;

    private const int MaxPayloadBytes = 16 * 1024 * 1024;
    private const int MaxGenericScanBytes = 8 * 1024 * 1024;
    private const int MaxLuaScanBytes = 4 * 1024 * 1024;
    private const int MaxTableCount = 4096;
    private const int MaxTokenLength = 256;

    private static readonly HashSet<ulong> NonReferenceTypes =
    [
        0xcd4238c6a0c69e32UL, // texture
        0x535a7bd3e650d799UL, // wwise_bank
        0xaf32095c82f2b070UL, // wwise_dep
        0x504b55235d21440eUL, // wwise_stream
        0xd50a8b7e1c82b110UL, // wwise_metadata
        0x5fdd5fe391076f9fUL, // wwise_properties
        0xaa5965f03029fa18UL, // bik
        0x5ee65304478f8db5UL, // bik2
        0x9efe0a916aae7880UL, // font
        0x05106b81dcd58a13UL, // runtime_font
        0xf7505933166d6755UL, // vector_field
        0xb277b11fe4a61d37UL  // mouse_cursor
    ];

    /// <summary>
    /// 扫描单个补丁主文件中的所有资源；载荷超过上限或属于贴图/音频等纯数据资源时跳过。
    /// 读取失败抛出 <see cref="IOException"/>/<see cref="InvalidDataException"/>，由调用方记录警告。
    /// </summary>
    public static IReadOnlyList<ResourceReferenceEdge> ScanPatchFile(string patchPath, IReadOnlyList<PatchResourceEntry> entries,
        ResourceIdMatcher matcher, CancellationToken cancellationToken = default)
        => ScanPatchFile(patchPath, entries, matcher, null, cancellationToken);

    /// <summary>
    /// 与 <see cref="ScanPatchFile(string,IReadOnlyList{PatchResourceEntry},ResourceIdMatcher,CancellationToken)"/> 相同，
    /// 并把 Lua 脚本中以表项形式内嵌的模块名（<c>["mods/..."]=[=[...]=]</c>）收集到 <paramref name="bundledModules"/>：
    /// 这些模块由源模组自带实现，对应 <c>require</c> 不应被当作对外部模组的依赖。
    /// </summary>
    public static IReadOnlyList<ResourceReferenceEdge> ScanPatchFile(string patchPath, IReadOnlyList<PatchResourceEntry> entries,
        ResourceIdMatcher matcher, ISet<string>? bundledModules, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(matcher);
        // matcher 为空时仍执行结构解析（Unit → 材质、材质 → 贴图），只是 Lua/通用 ID 匹配为空。
        if (entries.Count == 0) return [];

        using var stream = new FileStream(patchPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var references = new List<ResourceReferenceEdge>();
        var seen = new HashSet<(ulong Source, ulong Target, ResourceReferenceKind Kind)>();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryReadPayload(stream, entry, cancellationToken, out var data)) continue;

            void Add(ulong target, ResourceReferenceKind kind, string? module = null)
            {
                if (target == entry.ResourceId) return;
                if (seen.Add((entry.ResourceId, target, kind)))
                    references.Add(new ResourceReferenceEdge(entry.TypeId, entry.ResourceId, target, kind, module));
            }

            switch (entry.TypeId)
            {
                case UnitTypeId:
                    foreach (var materialId in ReadUnitMaterialIds(data)) Add(materialId, ResourceReferenceKind.Material);
                    foreach (var id in ScanGeneric(data, matcher)) Add(id, ResourceReferenceKind.Embedded);
                    break;
                case MaterialTypeId:
                    foreach (var textureId in ReadMaterialTextureIds(data)) Add(textureId, ResourceReferenceKind.Texture);
                    foreach (var id in ScanGeneric(data, matcher)) Add(id, ResourceReferenceKind.Embedded);
                    break;
                case LuaTypeId:
                    var body = ExtractLuaBody(data);
                    foreach (var (target, module) in ReadLuaReferences(body, matcher))
                        Add(target, ResourceReferenceKind.Lua, module);
                    if (bundledModules != null)
                        foreach (var module in ReadLuaBundledModules(body)) bundledModules.Add(module);
                    break;
                default:
                    foreach (var id in ScanGeneric(data, matcher)) Add(id, ResourceReferenceKind.Embedded);
                    break;
            }
        }
        return references;
    }

    private static IReadOnlyList<ulong> ScanGeneric(byte[] data, ResourceIdMatcher matcher) =>
        data.Length == 0 ? [] : matcher.Scan(data.AsSpan(0, Math.Min(data.Length, MaxGenericScanBytes)));

    private static bool TryReadPayload(FileStream stream, PatchResourceEntry entry, CancellationToken cancellationToken,
        out byte[] data)
    {
        data = [];
        if (entry.DataSize == 0 || entry.DataSize > MaxPayloadBytes || NonReferenceTypes.Contains(entry.TypeId))
            return false;
        if (entry.DataOffset > (ulong)stream.Length || entry.DataSize > (ulong)stream.Length - entry.DataOffset)
            return false;
        data = new byte[entry.DataSize];
        stream.Position = (long)entry.DataOffset;
        stream.ReadExactly(data);
        cancellationToken.ThrowIfCancellationRequested();
        return true;
    }

    /// <summary>读取 Unit 主数据 0x70 处的材质表，返回全部材质槽声明的材质 ID。</summary>
    public static IReadOnlyList<ulong> ReadUnitMaterialIds(ReadOnlySpan<byte> data)
    {
        const int materialsTableOffset = 0x70;
        if (data.Length < materialsTableOffset + sizeof(int)) return [];
        var materialsOffset = BinaryPrimitives.ReadInt32LittleEndian(data[materialsTableOffset..]);
        if (materialsOffset < 0 || materialsOffset > data.Length - sizeof(int)) return [];
        var count = BinaryPrimitives.ReadInt32LittleEndian(data[materialsOffset..]);
        if (count <= 0 || count > MaxTableCount) return [];
        var idsStart = (long)materialsOffset + sizeof(int) + (long)count * sizeof(uint);
        if (idsStart + (long)count * sizeof(ulong) > data.Length) return [];
        var ids = new List<ulong>(count);
        for (var index = 0; index < count; index++)
            ids.Add(BinaryPrimitives.ReadUInt64LittleEndian(data.Slice((int)(idsStart + index * sizeof(ulong)), sizeof(ulong))));
        return ids;
    }

    /// <summary>读取材质主数据 0x40/0x88 处的纹理表，返回全部语义槽引用的贴图 ID。</summary>
    public static IReadOnlyList<ulong> ReadMaterialTextureIds(ReadOnlySpan<byte> data)
    {
        const int textureCountOffset = 0x40;
        const int textureTableOffset = 0x88;
        if (data.Length < textureTableOffset) return [];
        var count = BinaryPrimitives.ReadInt32LittleEndian(data[textureCountOffset..]);
        if (count <= 0 || count > MaxTableCount) return [];
        var idsStart = (long)textureTableOffset + (long)count * sizeof(uint);
        if (idsStart + (long)count * sizeof(ulong) > data.Length) return [];
        var ids = new List<ulong>(count);
        for (var index = 0; index < count; index++)
            ids.Add(BinaryPrimitives.ReadUInt64LittleEndian(data.Slice((int)(idsStart + index * sizeof(ulong)), sizeof(ulong))));
        return ids;
    }

    /// <summary>读取补丁内全部 Material 主数据 0x18 处的父材质 ID（着色器族模板；0 表示无父模板的自定义材质）。</summary>
    public static IReadOnlyDictionary<ulong, ulong> ReadMaterialParentIds(string patchPath,
        IReadOnlyList<PatchResourceEntry> entries, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<ulong, ulong>();
        if (entries.Count == 0) return result;
        using var stream = new FileStream(patchPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> header = stackalloc byte[0x20];
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.TypeId != MaterialTypeId || entry.DataSize < 0x20) continue;
            if (entry.DataOffset > (ulong)stream.Length || 0x20 > (ulong)stream.Length - entry.DataOffset) continue;
            stream.Position = (long)entry.DataOffset;
            stream.ReadExactly(header);
            result[entry.ResourceId] = BinaryPrimitives.ReadUInt64LittleEndian(header[0x18..]);
        }
        return result;
    }

    /// <summary>
    /// 解析 Lua 主数据（版本 2 envelope 时取正文）中的引用：可打印 token 的 0x/十进制 ID、
    /// <c>require("模块名")</c> 的模块名哈希（BSL 资源名 MurmurHash64A）以及正文中出现的候选资源 ID 字节序列。
    /// 普通字符串 token 不再按资源名哈希匹配：模块名只通过真实的 <c>require</c> 调用解析，
    /// 数据清单/注释/模块映射表里的名称不会被误判为依赖。
    /// </summary>
    public static IReadOnlyList<ulong> ReadLuaReferenceIds(ReadOnlySpan<byte> data, ResourceIdMatcher matcher)
    {
        var references = ReadLuaReferences(ExtractLuaBody(data), matcher);
        if (references.Count == 0) return [];
        return references.Select(reference => reference.TargetId).Distinct().ToArray();
    }

    /// <summary>
    /// 读取 Lua 正文中以表项形式内嵌的模块实现（<c>["mods/..."]=[=[...]=]</c> / <c>["mods/..."]={{...}}</c>）。
    /// 源模组自带这些模块的实现（例如加载器内置的兼容层）时，对应 <c>require</c> 不需要外部模组提供。
    /// </summary>
    public static IReadOnlyList<string> ReadLuaBundledModules(ReadOnlySpan<byte> body)
    {
        var modules = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < body.Length; index++)
        {
            if (body[index] != (byte)'[') continue;
            var cursor = index + 1;
            while (cursor < body.Length && body[cursor] is (byte)' ' or (byte)'\t') cursor++;
            if (cursor >= body.Length || body[cursor] is not ((byte)'"' or (byte)'\'')) continue;
            var quote = body[cursor];
            var start = cursor + 1;
            var end = start;
            while (end < body.Length && body[end] != quote && body[end] != (byte)'\n' && end - start < MaxTokenLength) end++;
            if (end >= body.Length || body[end] != quote) continue;
            var name = Encoding.ASCII.GetString(body.Slice(start, end - start));
            index = end;
            if (name.Length == 0 || (!name.Contains('/') && !name.Contains('.'))) continue;
            // Lua 表项语法：["模块名"] = 实现，闭合引号后还有右方括号。
            var after = end + 1;
            while (after < body.Length && body[after] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') after++;
            if (after < body.Length && body[after] == (byte)']') after++;
            while (after < body.Length && body[after] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') after++;
            if (after >= body.Length || body[after] != (byte)'=') continue;
            after++;
            while (after < body.Length && body[after] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') after++;
            if (after < body.Length && body[after] is (byte)'[' or (byte)'{') modules.Add(name);
        }
        return modules.Count == 0 ? [] : modules.ToArray();
    }

    private static IReadOnlyList<(ulong TargetId, string? Module)> ReadLuaReferences(ReadOnlySpan<byte> body,
        ResourceIdMatcher matcher)
    {
        if (body.Length > MaxLuaScanBytes) body = body[..MaxLuaScanBytes];
        var found = new Dictionary<ulong, string?>();
        foreach (var id in matcher.Scan(body)) found.TryAdd(id, null);

        var token = new char[MaxTokenLength];
        var length = 0;
        for (var index = 0; index < body.Length; index++)
        {
            var value = body[index];
            // require 以标识符字符开头，必须在 token 累积之前识别，否则会被当作普通 token 跳过。
            if (value == (byte)'r' && MatchesRequireKeyword(body, index))
            {
                var cursor = index + "require".Length;
                while (cursor < body.Length && char.IsWhiteSpace((char)body[cursor])) cursor++;
                var parenthesized = cursor < body.Length && body[cursor] == (byte)'(';
                if (parenthesized)
                {
                    cursor++;
                    while (cursor < body.Length && char.IsWhiteSpace((char)body[cursor])) cursor++;
                }
                if (cursor < body.Length && body[cursor] is (byte)'"' or (byte)'\'')
                {
                    var quote = body[cursor];
                    var start = cursor + 1;
                    var end = start;
                    while (end < body.Length && body[end] != quote && body[end] != (byte)'\n' && end - start < MaxTokenLength) end++;
                    if (end < body.Length && body[end] == quote)
                    {
                        if (length > 0)
                        {
                            CheckNumericToken(token.AsSpan(0, length), matcher, found);
                            length = 0;
                        }
                        var moduleName = Encoding.ASCII.GetString(body.Slice(start, end - start));
                        if (moduleName.Length >= 3)
                        {
                            var hash = BslModDetector.ResourceHash(moduleName);
                            if (matcher.Contains(hash)) found[hash] = moduleName;
                        }
                        index = end;
                        continue;
                    }
                }
            }
            if (IsTokenByte(value))
            {
                if (length < token.Length) token[length++] = (char)value;
                continue;
            }
            if (length > 0)
            {
                CheckNumericToken(token.AsSpan(0, length), matcher, found);
                length = 0;
            }
        }
        if (length > 0) CheckNumericToken(token.AsSpan(0, length), matcher, found);
        return found.Count == 0
            ? []
            : found.Select(pair => (pair.Key, pair.Value)).ToArray();
    }

    private static bool MatchesRequireKeyword(ReadOnlySpan<byte> body, int index)
    {
        const string keyword = "require";
        if (index + keyword.Length > body.Length) return false;
        for (var offset = 0; offset < keyword.Length; offset++)
            if (body[index + offset] != (byte)keyword[offset]) return false;
        // 排除 identifier 的一部分（例如 myrequire / obj.require 之外的拼接名）。
        if (index > 0 && IsIdentifierByte(body[index - 1])) return false;
        if (index + keyword.Length < body.Length && IsIdentifierByte(body[index + keyword.Length])) return false;
        return true;
    }

    private static bool IsIdentifierByte(byte value) =>
        value is (>= (byte)'0' and <= (byte)'9')
            or (>= (byte)'A' and <= (byte)'Z')
            or (>= (byte)'a' and <= (byte)'z')
            or (byte)'_';

    private static bool IsTokenByte(byte value) =>
        value is (>= (byte)'0' and <= (byte)'9')
            or (>= (byte)'A' and <= (byte)'Z')
            or (>= (byte)'a' and <= (byte)'z')
            or (byte)'_' or (byte)'/' or (byte)'.' or (byte)'-';

    private static void CheckNumericToken(ReadOnlySpan<char> token, ResourceIdMatcher matcher, Dictionary<ulong, string?> found)
    {
        if (TryParseNumericToken(token, matcher, out var numeric)) found.TryAdd(numeric, null);
    }

    /// <summary>
    /// 读取补丁中 Lua 资源正文的前缀文本（解版本 2 envelope），用于识别 HD2CL 模型/加载器与 IAS 支持标记；
    /// 只读取每个 Lua 资源头部，不加载整份载荷。
    /// </summary>
    public static IReadOnlyDictionary<ulong, string> ReadLuaBodyPrefixes(string patchPath,
        IReadOnlyList<PatchResourceEntry> entries, int maxBytes = 4096, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var result = new Dictionary<ulong, string>();
        if (entries.Count == 0 || maxBytes <= 0) return result;
        using var stream = new FileStream(patchPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.TypeId != LuaTypeId || entry.DataSize == 0 || entry.DataSize > MaxPayloadBytes) continue;
            if (entry.DataOffset > (ulong)stream.Length || entry.DataSize > (ulong)stream.Length - entry.DataOffset)
                continue;
            var readLength = (int)Math.Min(entry.DataSize, (uint)(8 + maxBytes));
            var buffer = new byte[readLength];
            stream.Position = (long)entry.DataOffset;
            stream.ReadExactly(buffer);
            // 只读取了正文前缀时 bodyLength 会大于已读字节数，仍需剥离版本 2 的 8 字节 envelope。
            ReadOnlySpan<byte> body;
            if (buffer.Length >= 8 && BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(4)) == 2)
            {
                var bodyLength = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
                var available = (int)Math.Min((ulong)(buffer.Length - 8), bodyLength);
                body = buffer.AsSpan(8, available);
            }
            else
            {
                body = buffer;
            }
            if (body.Length > maxBytes) body = body[..maxBytes];
            result[entry.ResourceId] = System.Text.Encoding.UTF8.GetString(body);
        }
        return result;
    }

    private static ReadOnlySpan<byte> ExtractLuaBody(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8) return data;
        var bodyLength = BinaryPrimitives.ReadUInt32LittleEndian(data);
        var version = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        return version == 2 && (ulong)bodyLength <= (ulong)(data.Length - 8)
            ? data.Slice(8, (int)bodyLength)
            : data;
    }

    private static bool TryParseNumericToken(ReadOnlySpan<char> token, ResourceIdMatcher matcher, out ulong value)
    {
        value = 0;
        if (token.Length > 2 && token[0] == '0' && (token[1] == 'x' || token[1] == 'X'))
        {
            if (token.Length - 2 > 16) return false;
            return ulong.TryParse(token[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value)
                && matcher.Contains(value);
        }
        if (token.Length <= 20
            && ulong.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var dec)
            && matcher.Contains(dec))
        {
            value = dec;
            return true;
        }
        value = 0;
        return false;
    }
}
