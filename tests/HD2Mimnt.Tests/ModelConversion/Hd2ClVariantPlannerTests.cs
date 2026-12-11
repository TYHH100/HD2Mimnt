using HD2Mimnt.Infrastructure.ModelConversion;
using Xunit;

namespace HD2Mimnt.Tests.ModelConversion;

public class Hd2ClVariantPlannerTests
{
    [Fact]
    public void Plan_GroupsCompanionsAndSharedMaterials()
    {
        var root = CreateRoot();
        try
        {
            Write(root, "components/0/5c7587f1808f45b595b7670a35f5cc6d.7805dbf6f83b09ba.rigbin");
            Write(root, "components/1/5c7587f1808f45b595b7670a35f5cc6d.5828025300024f4f.rigbin");
            Write(root, "components/2/7805dbf6f83b09ba.patch_0");
            Write(root, "components/3/5828025300024f4f.patch_0");
            Write(root, "components/4/9ba626afa44a3aa3.patch_32");

            var plans = Hd2ClVariantPlanner.Plan(root);

            Assert.Equal(2, plans.Count);
            Assert.Equal(["components/0", "components/4", "components/2"], plans[0].Folders);
            Assert.Equal(["components/1", "components/4", "components/3"], plans[1].Folders);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Plan_SharedCompanionForHeadAndBody_StaysOneModel()
    {
        var root = CreateRoot();
        try
        {
            Write(root, "components/0/5c7587f1808f45b595b7670a35f5cc6d.082f22454170efd6.hd2author");
            Write(root, "components/0/5c7587f1808f45b595b7670a35f5cc6d.b68f33f2cdd058da.rigbin");
            Write(root, "components/1/082f22454170efd6.patch_0");
            Write(root, "components/2/9ba626afa44a3aa3.patch_2");
            Write(root, "components/3/b68f33f2cdd058da.patch_0");

            var plans = Hd2ClVariantPlanner.Plan(root);

            var plan = Assert.Single(plans);
            Assert.Equal("all", plan.Id);
            Assert.Equal(["components/0", "components/1", "components/2", "components/3"], plan.Folders);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Plan_SingleComponent_ReturnsAllFolders()
    {
        var root = CreateRoot();
        try
        {
            Write(root, "components/0/7805dbf6f83b09ba.patch_0");
            Write(root, "components/0/5c7587f1808f45b595b7670a35f5cc6d.7805dbf6f83b09ba.rigbin");

            var plans = Hd2ClVariantPlanner.Plan(root);

            var plan = Assert.Single(plans);
            Assert.Equal("all", plan.Id);
            Assert.Equal(["components/0"], plan.Folders);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Plan_UsesComponentManifestName()
    {
        var root = CreateRoot();
        try
        {
            Write(root, "components/0/5c7587f1808f45b595b7670a35f5cc6d.7805dbf6f83b09ba.rigbin");
            Write(root, "components/1/5828025300024f4f.patch_0");
            Write(root, "components/2/7805dbf6f83b09ba.patch_0");
            Write(root, "components/2/manifest.json", """{"Name":"铠甲 B-08"}""");

            var plans = Hd2ClVariantPlanner.Plan(root);

            Assert.Equal(2, plans.Count);
            Assert.Equal("铠甲 B-08", plans[1].Name);
            Assert.Equal("components/2", plans[1].Id);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PlanExclusive_SplitsMutuallyExclusiveSubOptions()
    {
        var root = CreateRoot();
        try
        {
            Write(root, "components/0/4k/9ba626afa44a3aa3.patch_0");
            Write(root, "components/0/扣球/a2999407862595df.patch_1");
            Write(root, "components/0/脖球/a2999407862595df.patch_0");
            Write(root, "components/0/身体/f9ced2d898787705.patch_0");
            Write(root, "components/0/manifest.json", """
                {"Name":"ICHIGO简化版","Options":[
                  {"Name":"材质","Include":["4k"]},
                  {"Name":"头盔二选一","SubOptions":[
                    {"Name":"戴口球","Include":["扣球"]},
                    {"Name":"不带口球","Include":["脖球"]}]},
                  {"Name":"身体","Include":["身体"]}]}
                """);
            Write(root, "components/1/HD2IndependentRig/5c7587f1808f45b595b7670a35f5cc6d.rigbin");

            var plans = Hd2ClVariantPlanner.PlanExclusive(root);

            Assert.Equal(2, plans.Count);
            Assert.Equal("ICHIGO简化版 · 戴口球", plans[0].Name);
            Assert.Equal("ICHIGO简化版 · 不带口球", plans[1].Name);
            Assert.Equal(["components/0/4k", "components/0/扣球", "components/0/身体", "components/1"],
                plans[0].Folders.Order(StringComparer.Ordinal).ToList());
            Assert.Equal(["components/0/4k", "components/0/脖球", "components/0/身体", "components/1"],
                plans[1].Folders.Order(StringComparer.Ordinal).ToList());
            Assert.NotEqual(plans[0].Id, plans[1].Id);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PlanExclusive_KeepsAdditiveOptionsTogether()
    {
        var root = CreateRoot();
        try
        {
            // 分属不同选项的目录是叠加层（基础 + 换色 + 换袜子），只有同一个父选项下的
            // SubOptions 才是二选一。叠加目录必须始终一起带上，否则会产出缺模型或只有贴图的残包。
            Write(root, "components/0/base/9ba626afa44a3aa3.patch_0");
            Write(root, "components/0/clothes/white/9ba626afa44a3aa3.patch_0");
            Write(root, "components/0/clothes/gary/9ba626afa44a3aa3.patch_0");
            Write(root, "components/0/socks/9ba626afa44a3aa3.patch_0");
            Write(root, "components/0/manifest.json", """
                {"Name":"Kaguya","Options":[
                  {"Name":"基础","Include":["base"]},
                  {"Name":"衣服换色","Include":["clothes"],"SubOptions":[
                    {"Name":"白黑色","Include":["clothes/white"]},
                    {"Name":"黑灰色","Include":["clothes/gary"]}]},
                  {"Name":"袜子换色","Include":["socks"]}]}
                """);

            var plans = Hd2ClVariantPlanner.PlanExclusive(root);

            Assert.Equal(2, plans.Count);
            Assert.Equal("Kaguya · 黑灰色", plans[0].Name);
            Assert.Equal("Kaguya · 白黑色", plans[1].Name);
            Assert.Equal(["components/0/base", "components/0/clothes/gary", "components/0/socks"],
                plans[0].Folders.Order(StringComparer.Ordinal).ToList());
            Assert.Equal(["components/0/base", "components/0/clothes/white", "components/0/socks"],
                plans[1].Folders.Order(StringComparer.Ordinal).ToList());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PlanExclusive_KeepsSlotsInOneDirectory()
    {
        var root = CreateRoot();
        try
        {
            // 同一目录的 patch_0/patch_1 是游戏加载顺序上的叠加，不是互斥选项。
            Write(root, "components/0/784acdd4158a9a42.patch_0");
            Write(root, "components/0/784acdd4158a9a42.patch_1");
            Write(root, "components/0/fcb56daa66137cb6.patch_0");
            Write(root, "components/1/HD2IndependentRig/5c7587f1808f45b595b7670a35f5cc6d.rigbin");

            var plans = Hd2ClVariantPlanner.PlanExclusive(root);

            var plan = Assert.Single(plans);
            Assert.Equal(["components/0", "components/1"], plan.Folders);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "hd2cl-variant-" + Guid.NewGuid().ToString("N"));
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
