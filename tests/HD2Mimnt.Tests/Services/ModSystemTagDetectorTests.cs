using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Hd2IAS;

namespace HD2Mimnt.Tests.Services;

public sealed class ModSystemTagDetectorTests : IDisposable
{
    private readonly string _root;

    public ModSystemTagDetectorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "hd2mimnt-system-tag-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Detect_IasPortLua_ReturnsIas2Only()
    {
        var mod = CreateMod("ias2");
        Directory.CreateDirectory(Path.Combine(mod, "LuaExtracted", "mods", "ias_port"));
        File.WriteAllText(Path.Combine(mod, "LuaExtracted", "mods", "ias_port", "ias_50cfe9d17f31532c8eefee9aac65be70.lua"), "return");
        WriteManifest(mod, """
            {"Name":"IAS Patch","Guid":"50cfe9d1-7f31-532c-8eef-ee9aac65be70","Options":[]}
            """);

        var tags = ModSystemTagDetector.Detect(mod);

        Assert.Equal([Ias2ProductTag.Value], tags);
    }

    [Fact]
    public void Detect_CharacterLibraryManifest_ReturnsHd2ClOnly()
    {
        var mod = CreateMod("cl");
        File.WriteAllText(Path.Combine(mod, "9ba626afa44a3aa3.patch_1"), string.Empty);
        WriteManifest(mod, """
            {"Name":"角色库成品","Guid":"2d61ec54-0b7a-59ef-aa03-62e0a542a042"}
            """);

        var tags = ModSystemTagDetector.Detect(mod);

        Assert.Equal([Hd2ClProductTag.Value], tags);
    }

    [Fact]
    public void Detect_DualFormats_ReturnsBothTags()
    {
        var mod = CreateMod("dual");
        File.WriteAllText(Path.Combine(mod, "hd2_dual_formats.json"), """
            {"schema":1,"formats":{"role":{"manifest":{}},"ias2":{"manifest":{}}}}
            """);

        var tags = ModSystemTagDetector.Detect(mod);

        Assert.Equal([Hd2ClProductTag.Value, Ias2ProductTag.Value], tags.OrderBy(t => t).ToArray());
    }

    [Fact]
    public void Detect_OrdinaryMod_ReturnsNoTag()
    {
        var mod = CreateMod("ordinary");
        File.WriteAllText(Path.Combine(mod, "9ba626afa44a3aa3.patch_0"), string.Empty);
        WriteManifest(mod, """
            {"Name":"普通模组","Guid":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","Author":"Unknown","ModVersion":"1.0","Tags":[]}
            """);

        Assert.Empty(ModSystemTagDetector.Detect(mod));
    }

    [Fact]
    public void Detect_MissingDirectory_ReturnsNoTag()
        => Assert.Empty(ModSystemTagDetector.Detect(Path.Combine(_root, "missing")));

    private string CreateMod(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void WriteManifest(string mod, string json)
        => File.WriteAllText(Path.Combine(mod, "manifest.json"), json);
}
