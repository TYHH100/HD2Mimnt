using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Tutorials;

namespace HD2Mimnt.Tests.Tutorials;

/// <summary>
/// 引导配置的文件存储与业务门面回归：
/// 保存要落一份可读 JSON、列表要能承受单份损坏、导入导出必须走同一套约定。
/// </summary>
public sealed class TutorialDefinitionStoreTests : IDisposable
{
    private readonly string _root;
    private readonly TutorialDefinitionStore _store;

    public TutorialDefinitionStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "hd2mimnt-tutorial-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _store = new TutorialDefinitionStore(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static TutorialDefinition CreateDefinition(string id, string title)
        => new TutorialDefinition
        {
            Id = id,
            Title = title,
            Steps =
            [
                new TutorialStepDefinition
                {
                    Title = "步骤一",
                    Body = "说明一",
                    Target = new TutorialTarget { AnchorKey = "name:Target" }
                }
            ]
        }.Normalize();

    [Fact]
    public async Task SaveThenLoad_RoundTripsConfiguration()
    {
        var definition = CreateDefinition("library-tour", "模组库引导");

        await _store.SaveAsync(definition);
        var loaded = await _store.LoadAsync("library-tour");

        Assert.Equal("模组库引导", loaded.Title);
        Assert.Single(loaded.Steps);
        Assert.Equal("name:Target", loaded.Steps[0].Target.AnchorKey);
    }

    [Fact]
    public async Task Save_WritesIndentedJsonWithoutTemporaryFile()
    {
        await _store.SaveAsync(CreateDefinition("a", "A"));

        var path = _store.GetFilePath("a");
        var json = await File.ReadAllTextAsync(path);
        Assert.Contains("\n", json);
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public async Task List_ReturnsSummariesAndSkipsBrokenFiles()
    {
        await _store.SaveAsync(CreateDefinition("good", "可读配置"));
        await _store.SaveAsync(CreateDefinition("newer", "较新配置"));
        await File.WriteAllTextAsync(_store.GetFilePath("broken"), "{ this is not json");

        var summaries = await _store.ListAsync();

        Assert.Equal(2, summaries.Count);
        Assert.DoesNotContain(summaries, item => item.Id == "broken");
        Assert.All(summaries, item => Assert.Equal(1, item.StepCount));
    }

    [Fact]
    public async Task List_MissingDirectory_ReturnsEmpty()
    {
        var store = new TutorialDefinitionStore(Path.Combine(_root, "not-created"));

        Assert.Empty(await store.ListAsync());
    }

    [Fact]
    public async Task Load_MissingFile_ThrowsInvalidData()
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => _store.LoadAsync("missing"));

        Assert.Contains("missing", error.Message);
    }

    [Fact]
    public async Task Delete_RemovesFileAndReportsHit()
    {
        await _store.SaveAsync(CreateDefinition("temp", "临时"));

        Assert.True(await _store.DeleteAsync("temp"));
        Assert.False(await _store.DeleteAsync("temp"));
        Assert.False(File.Exists(_store.GetFilePath("temp")));
    }

    [Fact]
    public async Task GetFilePath_ReplacesInvalidFileNameCharacters()
    {
        await _store.SaveAsync(CreateDefinition("a/b:c*", "非法字符"));

        var path = _store.GetFilePath("a/b:c*");

        Assert.StartsWith(_root, path);
        Assert.DoesNotContain('/', Path.GetFileName(path));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task Service_SaveStampsUpdatedTimeAndValidates()
    {
        var service = new TutorialDefinitionService(_store);
        var definition = CreateDefinition("stamped", "时间戳");
        definition.UpdatedUtc = DateTimeOffset.UtcNow.AddDays(-3);
        var before = definition.UpdatedUtc;

        var result = await service.SaveAsync(definition);

        Assert.True(result.IsValid);
        Assert.True(definition.UpdatedUtc > before);
        var reloaded = await service.LoadAsync("stamped");
        Assert.True(reloaded.UpdatedUtc > before);
    }

    [Fact]
    public async Task Service_SaveRejectsInvalidDefinition()
    {
        var service = new TutorialDefinitionService(_store);
        var definition = new TutorialDefinition
        {
            Id = "invalid",
            Steps = [new TutorialStepDefinition { Title = "", Body = "" }]
        };

        var result = await service.SaveAsync(definition);

        Assert.False(result.IsValid);
        Assert.False(File.Exists(_store.GetFilePath("invalid")));
    }

    [Fact]
    public void Service_ExportImport_RoundTripsWithoutSaving()
    {
        var service = new TutorialDefinitionService(_store);
        var definition = CreateDefinition("exported", "导出");

        var json = service.Export(definition);
        var imported = service.Import(json);

        Assert.Equal("exported", imported.Id);
        Assert.Equal("导出", imported.Title);
        Assert.Empty(Directory.EnumerateFiles(_root));
    }

    [Fact]
    public void Service_CreateDraft_GeneratesStableIdentity()
    {
        var draft = TutorialDefinitionService.CreateDraft("新引导");

        Assert.StartsWith("tutorial-", draft.Id);
        Assert.Equal("新引导", draft.Title);
        Assert.Empty(draft.Steps);
        Assert.Equal(TutorialDefinition.CurrentSchemaVersion, draft.SchemaVersion);
    }
}
