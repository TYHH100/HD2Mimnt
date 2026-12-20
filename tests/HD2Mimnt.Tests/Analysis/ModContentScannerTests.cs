using HD2Mimnt.Core.Analysis;
using HD2Mimnt.Core.Entities;
using HD2Mimnt.Core.ModelPreview;

namespace HD2Mimnt.Tests.Analysis;

public sealed class ModContentScannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"HD2MimntContentScan-{Guid.NewGuid():N}");

    public ModContentScannerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("#567ae0c1", ModContentQueryKind.ResourceIdPrefix, "567ae0c1")]
    [InlineData("#ABC", ModContentQueryKind.ResourceIdPrefix, "abc")]
    [InlineData("#567AE0C1DEADBEEF", ModContentQueryKind.ResourceIdPrefix, "567ae0c1deadbeef")]
    [InlineData("#贴图", ModContentQueryKind.Token, "贴图")]
    [InlineData("#armor", ModContentQueryKind.Token, "armor")]
    [InlineData("#.lua", ModContentQueryKind.Token, ".lua")]
    [InlineData("#dir\\file", ModContentQueryKind.Token, "dir/file")]
    public void Query_TryParse_RecognizesContentSyntax(string text, ModContentQueryKind kind, string value)
    {
        Assert.True(ModContentQuery.TryParse(text, out var query));
        Assert.Equal(kind, query.Kind);
        Assert.Equal(value, query.Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("#")]
    [InlineData("#  ")]
    [InlineData("armor")]
    [InlineData("@更新")]
    [InlineData(" armor#")]
    public void Query_TryParse_RejectsNonContentSyntax(string text)
        => Assert.False(ModContentQuery.TryParse(text, out _));

    [Theory]
    [InlineData("贴图", PatchResourceTypeIds.Texture)]
    [InlineData("Texture", PatchResourceTypeIds.Texture)]
    [InlineData("texture", PatchResourceTypeIds.Texture)]
    [InlineData("材质", PatchResourceTypeIds.Material)]
    [InlineData("StateMachine", PatchResourceTypeIds.StateMachine)]
    [InlineData("state machine", PatchResourceTypeIds.StateMachine)]
    [InlineData("state_machine", PatchResourceTypeIds.StateMachine)]
    [InlineData("Lua 脚本", PatchResourceTypeIds.Lua)]
    [InlineData("模型", PatchResourceTypeIds.Unit)]
    public void TypeNames_TryResolve_MapsChineseAndEnglishAliases(string token, ulong expected)
    {
        Assert.True(ModContentTypeNames.TryResolve(token, out var typeId));
        Assert.Equal(expected, typeId);
    }

    [Theory]
    [InlineData("armor")]
    [InlineData(".lua")]
    [InlineData("")]
    public void TypeNames_TryResolve_DoesNotGuessUnknownTokens(string token)
        => Assert.False(ModContentTypeNames.TryResolve(token, out _));

    [Fact]
    public void Scan_SplitsPatchResourcesAndFiles_SkipsCompanionsAndDerivedLua()
    {
        const ulong resourceId = 0x567ae0c1deadbeef;
        var patch = Path.Combine(_root, "aaaaaaaaaaaaaaaa.patch_0");
        WritePatch(patch, (resourceId, PatchResourceTypeIds.Texture));
        File.WriteAllText(patch + ".stream", "companion");
        File.WriteAllText(patch + ".gpu_resources", "companion");
        Directory.CreateDirectory(Path.Combine(_root, "data", "armor"));
        File.WriteAllText(Path.Combine(_root, "data", "armor", "helmet.lua"), "return {}");
        Directory.CreateDirectory(Path.Combine(_root, "LuaExtracted"));
        File.WriteAllText(Path.Combine(_root, "LuaExtracted", "ignored.lua"), "return {}");

        var scan = ModContentScanner.Scan(_root);

        Assert.Null(scan.Warning);
        var resource = Assert.Single(scan.Entries, entry => entry.Kind == ModContentKind.PatchResource);
        Assert.Equal("567ae0c1deadbeef", resource.ResourceId);
        Assert.Equal(PatchResourceTypeIds.Texture.ToString("x16"), resource.TypeId);
        Assert.Equal("aaaaaaaaaaaaaaaa.patch_0", resource.RelativePath);
        var file = Assert.Single(scan.Entries, entry => entry.Kind == ModContentKind.File);
        Assert.Equal("data/armor/helmet.lua", file.RelativePath);
        Assert.DoesNotContain(scan.Entries, entry => entry.RelativePath.Contains("LuaExtracted", StringComparison.Ordinal));
        Assert.DoesNotContain(scan.Entries, entry => entry.RelativePath.EndsWith(".stream", StringComparison.Ordinal));
    }

    [Fact]
    public void Scan_CorruptPatch_RecordsWarningAndKeepsOtherFiles()
    {
        File.WriteAllText(Path.Combine(_root, "bbbbbbbbbbbbbbbb.patch_0"), "broken");
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "hello");

        var scan = ModContentScanner.Scan(_root);

        Assert.NotNull(scan.Warning);
        Assert.Contains("bbbbbbbbbbbbbbbb.patch_0", scan.Warning);
        var file = Assert.Single(scan.Entries);
        Assert.Equal("notes.txt", file.RelativePath);
    }

    [Fact]
    public void Scan_MissingDirectory_ReportsWarning()
    {
        var scan = ModContentScanner.Scan(Path.Combine(_root, "missing"));
        Assert.Empty(scan.Entries);
        Assert.NotNull(scan.Warning);
        Assert.Equal(string.Empty, ModContentScanner.ComputeStamp(Path.Combine(_root, "missing")));
    }

    [Fact]
    public void Stamp_ChangesWithContentIdentity_AndIsStableAcrossScans()
    {
        File.WriteAllText(Path.Combine(_root, "a.txt"), "one");
        var first = ModContentScanner.ComputeStamp(_root);
        Assert.NotEmpty(first);
        Assert.Equal(first, ModContentScanner.ComputeStamp(_root));

        File.WriteAllText(Path.Combine(_root, "b.txt"), "two");
        var added = ModContentScanner.ComputeStamp(_root);
        Assert.NotEqual(first, added);

        File.WriteAllText(Path.Combine(_root, "b.txt"), "three");
        File.SetLastWriteTimeUtc(Path.Combine(_root, "b.txt"), DateTime.UtcNow.AddSeconds(5));
        Assert.NotEqual(added, ModContentScanner.ComputeStamp(_root));
    }

    internal static void WritePatch(string path, params (ulong Id, ulong Type)[] resources)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const uint dataSize = 48;
        var dataStart = 72UL + 32UL + 80UL * (ulong)resources.Length;
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(0xF0000011u);
        writer.Write(1u);
        writer.Write((uint)resources.Length);
        writer.Write(new byte[60]);
        writer.Write(new byte[32]);
        for (var index = 0; index < resources.Length; index++)
        {
            writer.Write(resources[index].Id);
            writer.Write(resources[index].Type);
            writer.Write(dataStart + (ulong)index * dataSize);
            writer.Write(0UL);
            writer.Write(0UL);
            writer.Write(new byte[16]);
            writer.Write(dataSize);
            writer.Write(0u);
            writer.Write(0u);
            writer.Write(new byte[12]);
        }
        writer.Write(new byte[dataSize * resources.Length]);
    }
}
