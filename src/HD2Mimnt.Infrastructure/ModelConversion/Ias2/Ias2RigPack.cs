using System.IO.Compression;
using System.Text.Json;
using HD2Mimnt.Infrastructure.ModelConversion;

namespace HD2Mimnt.Infrastructure.ModelConversion.Ias2;

/// <summary>骨骼包里一个目标骨：名称、模型槽位、驱动标志（1057 为完整目标骨）。</summary>
public sealed record Ias2RigRow(string Name, int Slot, uint Flags);

/// <summary>
/// IAS 成品骨骼包（<c>.hd2irpack.zip</c> 或解压后的目录）。对应上游 convert.load_side：
/// 校验 mod_group.json 摘要、汇总 rigbin 骨表、读出装备隔离路由。
/// </summary>
public sealed class Ias2RigPack : IDisposable
{
    private const string ManifestName = "mod_group.json";
    private static readonly string[] DataExtensions = [".rigbin", ".isolation.ini", ".difference.ini", ".hd2phys", ".hd2pose"];

    private readonly ZipArchive? _zip;
    private readonly string? _root;
    private readonly Dictionary<string, string> _paths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _cache = new(StringComparer.Ordinal);

    private Ias2RigPack(string? root, ZipArchive? zip)
    {
        _root = root;
        _zip = zip;
    }

    public IReadOnlyList<string> Names { get; private set; } = [];

    public string? MetaId { get; private set; }

    public string? MetaName { get; private set; }

    /// <summary>成员归属：归档 → 文件集合。上游 owned。</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> Owned { get; private set; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);

    /// <summary>隔离路由：域（body/head）→ (归档, 装备键)。上游 equipment。</summary>
    public IReadOnlyDictionary<string, (string Archive, string Equipment)> Equipment { get; private set; } =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal);

    /// <summary>Unit ID → 目标骨表。上游 rigs。</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<Ias2RigRow>> Rigs { get; private set; } =
        new Dictionary<string, IReadOnlyList<Ias2RigRow>>(StringComparer.Ordinal);

    /// <summary>参与重定向编译的 rigbin 成员（去掉被 canonical 覆盖的 consumers 副本）。</summary>
    public IReadOnlyList<string> Members { get; private set; } = [];

    public static Ias2RigPack Open(string path, CancellationToken token = default)
    {
        if (Directory.Exists(path))
        {
            var pack = new Ias2RigPack(Path.GetFullPath(path), null);
            pack.LoadFromDirectory(token);
            return pack;
        }
        if (!File.Exists(path)) throw new InvalidDataException("找不到骨骼包：" + path);
        var archive = ZipFile.OpenRead(path);
        var result = new Ias2RigPack(null, archive);
        try
        {
            result.LoadFromZip(token);
            return result;
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    public bool Contains(string name) => _paths.ContainsKey(name);

    public byte[] Read(string name)
    {
        if (_cache.TryGetValue(name, out var cached)) return cached;
        if (!_paths.TryGetValue(name, out var location))
            throw new InvalidDataException("骨骼包缺少成员：" + name);
        byte[] data;
        if (_root is not null)
        {
            data = File.ReadAllBytes(location);
        }
        else
        {
            var entry = _zip!.GetEntry(location)
                        ?? throw new InvalidDataException("骨骼包缺少成员：" + name);
            using var stream = entry.Open();
            using var buffer = new MemoryStream(entry.Length > 0 ? (int)entry.Length : 0);
            stream.CopyTo(buffer);
            data = buffer.ToArray();
        }
        if (data.Length < 8 * 1024 * 1024) _cache[name] = data;
        return data;
    }

    /// <summary>
    /// 上游 credits 的降级路径：骨骼包根目录的 <c>mod_info.json</c> 声明了作者。
    /// <c>.hd2author</c> 需要插件侧解码，这里只读取明文声明。
    /// </summary>
    public string? Author()
    {
        if (!Contains("mod_info.json")) return null;
        try
        {
            var raw = Read("mod_info.json");
            if (raw.Length > 16384) return null;
            using var document = System.Text.Json.JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            if (!root.TryGetProperty("schema", out var schema) || schema.GetString() != "HD2ModInfo1") return null;
            var author = root.TryGetProperty("author", out var value) ? value.GetString()?.Trim() : null;
            return string.IsNullOrWhiteSpace(author) ? null : author;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public void Dispose() => _zip?.Dispose();

    private void LoadFromDirectory(CancellationToken token)
    {
        var root = _root!;
        var names = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            names.Add(relative);
            _paths[relative] = file;
        }
        names.Sort(StringComparer.Ordinal);
        Names = names;
        Load(token);
    }

    private void LoadFromZip(CancellationToken token)
    {
        var names = new List<string>();
        foreach (var entry in _zip!.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.FullName.EndsWith('/')) continue;
            var name = entry.FullName.Replace('\\', '/');
            names.Add(name);
            _paths[name] = entry.FullName;
        }
        names.Sort(StringComparer.Ordinal);
        Names = names;
        Load(token);
    }

    private void Load(CancellationToken token)
    {
        if (!_paths.ContainsKey(ManifestName))
        {
            // 原生 HD2IndependentRig 模组直接把 rigbin/隔离文件放在模组目录里，没有 mod_group.json。
            // 这种情况按目录里的 .isolation.ini 反推成员归属，等价于一个隐式骨骼包。
            if (_root is not null && LoadImplicit(token)) return;
            throw new InvalidDataException("这个包没有 mod_group.json，也没有可用的 .isolation.ini 与 rigbin，无法当作骨骼包读取。");
        }
        if (Names.Distinct(StringComparer.Ordinal).Count() != Names.Count)
            throw new InvalidDataException("IAS 包包含重名成员。");

        var owned = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        using (var document = JsonDocument.Parse(Read(ManifestName)))
        {
            var root = document.RootElement;
            if (root.TryGetProperty("id", out var id)) MetaId = id.GetString();
            if (root.TryGetProperty("name", out var name)) MetaName = name.GetString();
            if (!root.TryGetProperty("members", out var memberRows) || memberRows.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("骨骼包 mod_group.json 缺少 members。");
            foreach (var member in memberRows.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                var archive = NormalizeArchive(member.GetProperty("archive").GetString());
                if (!owned.TryGetValue(archive, out var archiveFiles))
                    owned[archive] = archiveFiles = new HashSet<string>(StringComparer.Ordinal);
                if (!member.TryGetProperty("files", out var fileRows)) continue;
                foreach (var item in fileRows.EnumerateArray())
                {
                    var path = item.GetProperty("path").GetString()
                               ?? throw new InvalidDataException("骨骼包成员路径为空。");
                    var expected = item.GetProperty("sha256").GetString() ?? string.Empty;
                    var actual = IasHash.Sha256Hex(Read(path));
                    if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("IAS 成员校验失败：" + path);
                    archiveFiles.Add(path);
                }
            }
        }
        if (owned.Count == 0)
            throw new InvalidDataException("骨骼包没有装备成员，请选择与模型匹配的成品骨骼包。");
        var files = owned.Values.SelectMany(set => set).ToHashSet(StringComparer.Ordinal);
        foreach (var name in Names)
        {
            if (!DataExtensions.Any(extension => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))) continue;
            if (!files.Contains(name)) throw new InvalidDataException("IAS 数据缺少成员归属：" + name);
        }

        var equipment = new Dictionary<string, (string Archive, string Equipment)>(StringComparer.Ordinal);
        foreach (var name in files.Order(StringComparer.Ordinal))
        {
            if (!name.EndsWith(".isolation.ini", StringComparison.OrdinalIgnoreCase)) continue;
            var fields = Fields(name);
            var domain = Ias2Appearance.Domain(fields.GetValueOrDefault("domain"));
            var selected = (Ias2Appearance.UnitId(fields.GetValueOrDefault("archive")),
                Ias2Appearance.EquipmentKey(fields.GetValueOrDefault("equipment")));
            if (!owned.ContainsKey(selected.Item1) || (equipment.TryGetValue(domain, out var existing) && existing != selected))
                throw new InvalidDataException("同一装备域有冲突的隔离路由：" + name);
            equipment[domain] = selected;
        }
        if (equipment.Count == 0)
            throw new InvalidDataException("骨骼包缺少 .isolation.ini，无法确定目标装备。");

        var full = files.Where(name => name.EndsWith(".rigbin", StringComparison.OrdinalIgnoreCase)
                                       && !name.Contains("requires", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal).ToList();
        if (full.Count == 0)
            throw new InvalidDataException("需要完整 rigbin 与 .isolation.ini，请使用匹配模型版本的合并 IAS 成品包。");

        Owned = owned.ToDictionary(pair => pair.Key, pair => (IReadOnlySet<string>)pair.Value, StringComparer.Ordinal);
        Equipment = equipment;
        ReadRigs(full, token);
    }

    /// <summary>没有 mod_group.json 的模组目录：用 .isolation.ini 反推归档，全部数据文件都归到这些归档下。</summary>
    private bool LoadImplicit(CancellationToken token)
    {
        var data = Names.Where(name => DataExtensions.Any(extension =>
            name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))).ToList();
        var equipment = new Dictionary<string, (string Archive, string Equipment)>(StringComparer.Ordinal);
        foreach (var name in data)
        {
            if (!name.EndsWith(".isolation.ini", StringComparison.OrdinalIgnoreCase)) continue;
            token.ThrowIfCancellationRequested();
            var fields = Fields(name);
            var domain = Ias2Appearance.Domain(fields.GetValueOrDefault("domain"));
            var selected = (Ias2Appearance.UnitId(fields.GetValueOrDefault("archive")),
                Ias2Appearance.EquipmentKey(fields.GetValueOrDefault("equipment")));
            if (equipment.TryGetValue(domain, out var existing) && existing != selected)
                throw new InvalidDataException("同一装备域有冲突的隔离路由：" + name);
            equipment[domain] = selected;
        }
        if (equipment.Count == 0) return false;
        var full = data.Where(name => name.EndsWith(".rigbin", StringComparison.OrdinalIgnoreCase)
                                      && !name.Contains("requires", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal).ToList();
        if (full.Count == 0) return false;

        var all = data.ToHashSet(StringComparer.Ordinal);
        Owned = equipment.Values.Select(item => item.Archive).Distinct(StringComparer.Ordinal)
            .ToDictionary(archive => archive, _ => (IReadOnlySet<string>)all, StringComparer.Ordinal);
        Equipment = equipment;
        ReadRigs(full, token);
        return true;
    }

    private void ReadRigs(IReadOnlyList<string> full, CancellationToken token)
    {
        var rigs = new Dictionary<string, IReadOnlyList<Ias2RigRow>>(StringComparer.Ordinal);
        var covered = new HashSet<string>(StringComparer.Ordinal);
        var members = new List<string>();
        foreach (var name in full.OrderBy(item => item.Contains(".canonical.", StringComparison.Ordinal))
                     .ThenBy(item => item, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var rig = IasCompanionReader.ReadRig(Read(name));
            var tables = new Dictionary<string, IReadOnlyList<Ias2RigRow>>(StringComparer.Ordinal);
            foreach (var profile in rig.Profiles)
            {
                var rows = profile.TargetBones
                    .Select(node => new Ias2RigRow(node.Name, node.PaletteSlot, node.Flags)).ToList();
                if (rigs.TryGetValue(profile.UnitId, out var existing) && !Same(existing, rows))
                    throw new InvalidDataException("同一部件有两份不同的骨表：" + profile.UnitId);
                rigs[profile.UnitId] = rows;
                tables[profile.UnitId] = rows;
            }
            if (!name.Contains(".canonical.", StringComparison.Ordinal)
                || (tables.Keys.Except(covered, StringComparer.Ordinal).Any()
                    && !full.Contains(name.Replace(".canonical.", ".consumers.", StringComparison.Ordinal), StringComparer.Ordinal)))
            {
                members.Add(name);
                covered.UnionWith(tables.Keys);
            }
        }
        if (rigs.Count == 0)
            throw new InvalidDataException("rigbin 里没有任何部件骨表，无法绑定模型。");
        Rigs = rigs;
        Members = members;
    }

    private static bool Same(IReadOnlyList<Ias2RigRow> left, IReadOnlyList<Ias2RigRow> right)
        => left.Count == right.Count && !left.Where((row, index) => row != right[index]).Any();

    private static string NormalizeArchive(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("骨骼包成员缺少 archive。");
        var text = value.Trim();
        return ulong.TryParse(text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text,
            System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var id)
            ? $"{id:x16}"
            : throw new InvalidDataException("无效的归档编号：" + value);
    }

    /// <summary>把 .ini 成员读成有序键值行；重复键按出现顺序保留，取用时后者覆盖前者。</summary>
    internal IReadOnlyList<(string Key, string Value)> Rows(string name)
    {
        var text = System.Text.Encoding.UTF8.GetString(Read(name)).TrimStart('\uFEFF');
        var rows = new List<(string, string)>();
        foreach (var line in text.Split('\n'))
        {
            var item = line.Trim();
            if (item.Length == 0 || item[0] is ';' or '#') continue;
            var split = item.IndexOf('=');
            if (split < 0) throw new InvalidDataException("IAS 配置行缺少等号：" + name + " / " + item);
            rows.Add((item[..split].Trim(), item[(split + 1)..].Trim()));
        }
        return rows;
    }

    internal Dictionary<string, string> Fields(string name)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in Rows(name)) fields[key] = value;
        return fields;
    }
}
