using HD2Mimnt.Core.ModelConversion;
using HD2Mimnt.Infrastructure.ModelConversion;
using HD2Mimnt.Infrastructure.ModelConversion.Ias2;
using Xunit;

namespace HD2Mimnt.Tests.ModelConversion;

public class Ias2OptionPlannerTests
{
    /// <summary>分支里的 Unit 必须换成主补丁同一份私有身份，否则部署后覆盖不到主补丁的部件。</summary>
    [Fact]
    public void Collect_RewritesBranchUnitToSharedAlias()
    {
        var root = CreateRoot();
        try
        {
            WriteArchive(root, "components/1/本体/aaaaaaaaaaaaaaaa.patch_0", 0x1111);
            WriteArchive(root, "components/1/配色/红/aaaaaaaaaaaaaaaa.patch_1", 0x1111);
            WriteArchive(root, "components/1/配色/蓝/aaaaaaaaaaaaaaaa.patch_1", 0x1111);
            Write(root, "components/1/manifest.json", Manifest(["本体", "配色/红"], ["本体", "配色/蓝"]));

            var plan = Ias2OptionPlanner.Plan(root);
            Assert.NotNull(plan);
            var notes = new List<string>();
            var branches = Ias2OptionBranches.Collect(root, plan!, (key, _) =>
                key == "0000000000001111" ? (0xAAAul, 0xBBBbul) : null, notes, CancellationToken.None);

            Assert.Equal(2, branches.Count);
            var units = Units(branches[0].Patches[0].Toc);
            Assert.Equal([0xAAAul], units);
            Assert.Contains(notes, note => note.Contains("替换了 1 个部件"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>分支含主模型没有的部件时明确拒绝，不能悄悄产出无法绑定骨架的成品。</summary>
    [Fact]
    public void Collect_RejectsBranchWithoutSharedCounterpart()
    {
        var root = CreateRoot();
        try
        {
            WriteArchive(root, "components/1/本体/aaaaaaaaaaaaaaaa.patch_0", 0x1111);
            WriteArchive(root, "components/1/配色/红/aaaaaaaaaaaaaaaa.patch_1", 0x2222);
            WriteArchive(root, "components/1/配色/蓝/aaaaaaaaaaaaaaaa.patch_1", 0x1111);
            Write(root, "components/1/manifest.json", Manifest(["本体", "配色/红"], ["本体", "配色/蓝"]));

            var plan = Ias2OptionPlanner.Plan(root);
            Assert.NotNull(plan);
            var error = Assert.Throws<InvalidDataException>(() => Ias2OptionBranches.Collect(root, plan!,
                (key, _) => key == "0000000000001111" ? (0xAAAul, 0xBBBbul) : null,
                new List<string>(), CancellationToken.None));
            Assert.Contains("主模型没有的部件", error.Message);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static IReadOnlyList<ulong> Units(byte[] toc)
    {
        var rows = IasArchive.ReadRows(toc);
        return rows.Keys.Where(key => key.Type == IasResourceTypes.Unit)
            .Select(key => key.Id).Order().ToList();
    }

    /// <summary>写一份只含一个 Unit 的最小合法补丁三件套。</summary>
    private static void WriteArchive(string root, string relative, ulong unitId)
    {
        var entries = new Dictionary<(ulong Type, ulong Id), IasResource>
        {
            [(IasResourceTypes.Unit, unitId)] = new(new byte[64], [], [])
        };
        using var toc = new MemoryStream();
        using var gpu = new MemoryStream();
        using var stream = new MemoryStream();
        IasArchive.WriteTo(entries, toc, gpu, stream, CancellationToken.None);
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, toc.ToArray());
        File.WriteAllBytes(path + ".gpu_resources", gpu.ToArray());
        File.WriteAllBytes(path + ".stream", stream.ToArray());
    }

    /// <summary>真实模组结构：组件目录内的清单，7 个平级配色选项各自携带本体与配套。</summary>
    [Fact]
    public void Plan_ColorOptionsInComponentManifest_SplitsSharedAndBranches()
    {
        var root = CreateRoot();
        try
        {
            Write(root, "components/0/HD2IndependentRig/9800000000000001.isolation.ini");
            Write(root, "components/1/本体/9102938b4b2aef9d.patch_0");
            Write(root, "components/1/配套/02/9102938b4b2aef9d.patch_1");
            Write(root, "components/1/配套/01/98da89d0d5132867.patch_1");
            Write(root, "components/1/配套/03/98da89d0d5132867.patch_1");
            foreach (var color in new[] { "默认白蓝", "白红", "白紫", "白粉", "黑蓝", "黑红", "纯黑" })
                Write(root, "components/1/配色/" + color + "/9ba626afa44a3aa3.patch_40");
            Write(root, "components/1/manifest.json", Manifest(
                ["本体", "配套/02", "配套/01", "配色/默认白蓝"],
                ["本体", "配套/02", "配套/01", "配色/白红"],
                ["本体", "配套/02", "配套/01", "配色/白紫"],
                ["本体", "配套/02", "配套/01", "配色/白粉"],
                ["本体", "配套/02", "配套/03", "配色/黑蓝"],
                ["本体", "配套/02", "配套/03", "配色/黑红"],
                ["本体", "配套/02", "配套/03", "配色/纯黑"]));

            var plan = Ias2OptionPlanner.Plan(root);

            Assert.NotNull(plan);
            Assert.Equal(["components/1/本体", "components/1/配套/02"], plan!.SharedFolders);
            Assert.Equal(7, plan.Choices.Count);
            // 共用差异只登记一次：01、03 各一份，7 个配色各一份。
            Assert.Equal(9, plan.BranchFolders.Count);
            Assert.Equal(["components/1/配套/01", "components/1/配色/默认白蓝"],
                plan.Choices[0].Folders);
            Assert.Equal(["components/1/配套/03", "components/1/配色/纯黑"],
                plan.Choices[6].Folders);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Plan_SubOptionsManifest_IsIgnored()
    {
        var root = CreateRoot();
        try
        {
            Write(root, "manifest.json", """
                {"Version":1,"Options":[{"Name":"配色","SubOptions":[
                  {"Name":"红","Include":["red"]},{"Name":"蓝","Include":["blue"]}]}]}
                """);
            Write(root, "red/9ba626afa44a3aa3.patch_0");
            Write(root, "blue/9ba626afa44a3aa3.patch_0");

            Assert.Null(Ias2OptionPlanner.Plan(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Plan_IdenticalDifferences_IsNotAColorGroup()
    {
        var root = CreateRoot();
        try
        {
            Write(root, "本体/9102938b4b2aef9d.patch_0");
            Write(root, "皮肤/9ba626afa44a3aa3.patch_0");
            Write(root, "manifest.json", Manifest(["本体", "皮肤"], ["本体", "皮肤"]));

            Assert.Null(Ias2OptionPlanner.Plan(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Plan_OptionWithoutOwnFolders_IsNotAColorGroup()
    {
        var root = CreateRoot();
        try
        {
            Write(root, "本体/9102938b4b2aef9d.patch_0");
            Write(root, "红/9ba626afa44a3aa3.patch_0");
            Write(root, "蓝/9ba626afa44a3aa3.patch_0");
            Write(root, "manifest.json", Manifest(["本体", "红"], ["本体", "蓝"], ["本体"]));

            Assert.Null(Ias2OptionPlanner.Plan(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Plan_MissingManifest_ReturnsNull()
    {
        var root = CreateRoot();
        try
        {
            Write(root, "本体/9102938b4b2aef9d.patch_0");
            Assert.Null(Ias2OptionPlanner.Plan(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string Manifest(params string[][] options)
    {
        var items = options.Select((include, index) => new
        {
            Name = "配色" + index,
            Include = include
        });
        return System.Text.Json.JsonSerializer.Serialize(new { Version = 1, Options = items });
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "hd2ias2-option-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Write(string root, string relative, string content = "")
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
