using HD2Mimnt.PluginLua;
using HD2Mimnt.PluginSDK;

namespace HD2Mimnt.Tests.Plugins;

/// <summary>
/// Lua 插件运行时：加载、命令分发、声明式界面转换、沙箱边界与混合调用。
/// 这些用例直接跑真实解释器，不做 mock——脚本能否工作只能靠真跑一遍来验证。
/// </summary>
public class LuaPluginRuntimeTests
{
    private const string BasicManifest = """
        {
          "id": "test.lua.plugin",
          "name": "Lua 测试插件",
          "version": "1.0.0",
          "author": "tests",
          "apiVersion": "1.3.0",
          "kind": "lua",
          "script": "main.lua",
          "commands": [
            { "name": "report", "displayName": "报告", "placement": "modContextMenu" }
          ]
        }
        """;

    [Fact]
    public async Task Load_RegistersCommandsDeclaredInManifest()
    {
        var directory = CreatePluginDirectory(BasicManifest, """
            function on_command(name, args)
              return hd2.result.ok("ok")
            end
            """);

        using var runtime = new LuaPluginRuntime("test.lua.plugin");
        await runtime.InitializeAsync(
            Path.Combine(directory, "main.lua"),
            Path.Combine(directory, "manifest.json"),
            new FakePluginContext(directory));

        Assert.True(runtime.Commands.ContainsKey("report"));
        Assert.Equal("report", runtime.Commands["report"].Descriptor.Name);
        Assert.Empty(runtime.LoadErrors);
    }

    [Fact]
    public async Task Execute_ConvertsScriptTableToUiUpdate()
    {
        var directory = CreatePluginDirectory(BasicManifest, """
            function on_command(name, args)
              return hd2.result.ok(nil, hd2.ui.update("replace", {
                hd2.ui.markdown("## 标题\n\n正文"),
                hd2.ui.divider(),
                hd2.ui.facts({ { label = "键", value = "值" } }),
              }))
            end
            """);

        using var runtime = new LuaPluginRuntime("test.lua.plugin");
        await runtime.InitializeAsync(
            Path.Combine(directory, "main.lua"),
            Path.Combine(directory, "manifest.json"),
            new FakePluginContext(directory));

        var result = await runtime.ExecuteCommandAsync("report", new PluginCommandContext(
            new CapturingLogger(), new MemoryStorage(directory), new MemoryConfiguration(), "{}"));

        Assert.True(result.Success);
        Assert.NotNull(result.Ui);
        Assert.Equal(PluginUiUpdateModes.Replace, result.Ui!.Mode);
        Assert.Equal(3, result.Ui.Blocks.Count);
        Assert.Equal(PluginUiBlockTypes.Markdown, result.Ui.Blocks[0].Type);
        Assert.Equal("## 标题\n\n正文", result.Ui.Blocks[0].Text);
        Assert.Equal(PluginUiBlockTypes.Facts, result.Ui.Blocks[2].Type);
        Assert.Equal("键", result.Ui.Blocks[2].Facts[0].Label);
    }

    [Fact]
    public async Task Execute_ConvertsStructuredDataForWebView2()
    {
        var directory = CreatePluginDirectory(BasicManifest, """
            function on_command(name, args)
              return hd2.result.ok("ok", nil, { title = "Dashboard", count = 2, enabled = true })
            end
            """);

        using var runtime = new LuaPluginRuntime("test.lua.plugin");
        await runtime.InitializeAsync(
            Path.Combine(directory, "main.lua"),
            Path.Combine(directory, "manifest.json"),
            new FakePluginContext(directory));

        var result = await runtime.ExecuteCommandAsync("report", new PluginCommandContext(
            new CapturingLogger(), new MemoryStorage(directory), new MemoryConfiguration(), "{}"));

        Assert.True(result.Success, result.Error);
        Assert.NotNull(result.Data);
        Assert.Equal("Dashboard", result.Data!.Value.GetProperty("title").GetString());
        Assert.Equal(2, result.Data.Value.GetProperty("count").GetInt32());
        Assert.True(result.Data.Value.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Execute_PassesArgumentsAsLuaTable()
    {
        var directory = CreatePluginDirectory(BasicManifest, """
            function on_command(name, args)
              local mod = args.mod or {}
              return hd2.result.ok("name=" .. tostring(mod.name) .. ";count=" .. tostring(#args.list))
            end
            """);

        using var runtime = new LuaPluginRuntime("test.lua.plugin");
        await runtime.InitializeAsync(
            Path.Combine(directory, "main.lua"),
            Path.Combine(directory, "manifest.json"),
            new FakePluginContext(directory));

        var result = await runtime.ExecuteCommandAsync("report", new PluginCommandContext(
            new CapturingLogger(),
            new MemoryStorage(directory),
            new MemoryConfiguration(),
            """{ "mod": { "name": "测试模组" }, "list": [1, 2, 3] }"""));

        Assert.True(result.Success);
        Assert.Equal("name=测试模组;count=3", result.Message);
    }

    [Fact]
    public async Task Execute_ScriptFailureBecomesFailedResult()
    {
        var directory = CreatePluginDirectory(BasicManifest, """
            function on_command(name, args)
              error("脚本内部出错")
            end
            """);

        using var runtime = new LuaPluginRuntime("test.lua.plugin");
        await runtime.InitializeAsync(
            Path.Combine(directory, "main.lua"),
            Path.Combine(directory, "manifest.json"),
            new FakePluginContext(directory));

        var result = await runtime.ExecuteCommandAsync("report", new PluginCommandContext(
            new CapturingLogger(), new MemoryStorage(directory), new MemoryConfiguration()));

        Assert.False(result.Success);
        Assert.Contains("脚本内部出错", result.Error);
    }

    [Fact]
    public async Task Sandbox_HidesIoOsAndLoaders()
    {
        var directory = CreatePluginDirectory(BasicManifest, """
            function on_command(name, args)
              local forbidden = { "io", "os", "debug", "dofile", "loadfile", "require", "package" }
              local leaked = {}
              for _, name in ipairs(forbidden) do
                if _G[name] ~= nil then table.insert(leaked, name) end
              end
              if #leaked > 0 then
                return hd2.result.fail("沙箱泄露：" .. table.concat(leaked, ","))
              end
              return hd2.result.ok("沙箱干净")
            end
            """);

        using var runtime = new LuaPluginRuntime("test.lua.plugin");
        await runtime.InitializeAsync(
            Path.Combine(directory, "main.lua"),
            Path.Combine(directory, "manifest.json"),
            new FakePluginContext(directory));

        var result = await runtime.ExecuteCommandAsync("report", new PluginCommandContext(
            new CapturingLogger(), new MemoryStorage(directory), new MemoryConfiguration()));

        Assert.True(result.Success, result.Error);
        Assert.Equal("沙箱干净", result.Message);
    }

    [Fact]
    public async Task Require_RejectsPathEscape()
    {
        var directory = CreatePluginDirectory(BasicManifest, """
            function on_command(name, args)
              return hd2.require("../outside")
            end
            """);

        using var runtime = new LuaPluginRuntime("test.lua.plugin");
        await runtime.InitializeAsync(
            Path.Combine(directory, "main.lua"),
            Path.Combine(directory, "manifest.json"),
            new FakePluginContext(directory));

        var result = await runtime.ExecuteCommandAsync("report", new PluginCommandContext(
            new CapturingLogger(), new MemoryStorage(directory), new MemoryConfiguration()));

        Assert.False(result.Success);
        Assert.Contains("模块名非法", result.Error);
    }

    [Fact]
    public async Task Require_LoadsModuleInsidePluginDirectory()
    {
        var directory = CreatePluginDirectory(BasicManifest, """
            local util = hd2.require("util")
            function on_command(name, args)
              return hd2.result.ok(util.greet("世界"))
            end
            """);
        await File.WriteAllTextAsync(Path.Combine(directory, "util.lua"), """
            local M = {}
            function M.greet(who) return "你好，" .. who end
            return M
            """);

        using var runtime = new LuaPluginRuntime("test.lua.plugin");
        await runtime.InitializeAsync(
            Path.Combine(directory, "main.lua"),
            Path.Combine(directory, "manifest.json"),
            new FakePluginContext(directory));

        var result = await runtime.ExecuteCommandAsync("report", new PluginCommandContext(
            new CapturingLogger(), new MemoryStorage(directory), new MemoryConfiguration()));

        Assert.True(result.Success, result.Error);
        Assert.Equal("你好，世界", result.Message);
    }

    [Fact]
    public async Task Execute_UsesStorageAcrossCalls()
    {
        var directory = CreatePluginDirectory(BasicManifest, """
            function on_command(name, args)
              local count = (tonumber(hd2.storage.read("hits")) or 0) + 1
              hd2.storage.write("hits", tostring(count))
              return hd2.result.ok(tostring(count))
            end
            """);

        using var runtime = new LuaPluginRuntime("test.lua.plugin");
        await runtime.InitializeAsync(
            Path.Combine(directory, "main.lua"),
            Path.Combine(directory, "manifest.json"),
            new FakePluginContext(directory));

        var storage = new MemoryStorage(directory);
        var context = new PluginCommandContext(new CapturingLogger(), storage, new MemoryConfiguration());

        Assert.Equal("1", (await runtime.ExecuteCommandAsync("report", context)).Message);
        Assert.Equal("2", (await runtime.ExecuteCommandAsync("report", context)).Message);
        Assert.Equal("2", storage.Files["hits"]);
    }

    [Fact]
    public async Task Hybrid_CallsDllCommandAndMergesUi()
    {
        var manifest = BasicManifest.Replace(
            "\"script\": \"main.lua\",",
            "\"script\": \"main.lua\",\n  \"assembly\": \"Tools.dll\",");

        var directory = CreatePluginDirectory(manifest, """
            function on_command(name, args)
              local result, err = hd2.dll.call("digest", { text = "hello" })
              if result == nil then return hd2.result.fail(tostring(err)) end

              local blocks = { hd2.ui.markdown("脚本块") }
              for _, block in ipairs(result.ui.blocks) do table.insert(blocks, block) end
              return hd2.result.ok(result.message, hd2.ui.update("replace", blocks))
            end
            """);

        using var runtime = new LuaPluginRuntime("test.lua.plugin", new StubDllBridge());
        await runtime.InitializeAsync(
            Path.Combine(directory, "main.lua"),
            Path.Combine(directory, "manifest.json"),
            new FakePluginContext(directory));

        Assert.True(runtime.Commands.ContainsKey("report"));

        var result = await runtime.ExecuteCommandAsync("report", new PluginCommandContext(
            new CapturingLogger(), new MemoryStorage(directory), new MemoryConfiguration()));

        Assert.True(result.Success, result.Error);
        Assert.Equal("来自 DLL", result.Message);
        Assert.NotNull(result.Ui);
        Assert.Equal(2, result.Ui!.Blocks.Count);
        Assert.Equal("脚本块", result.Ui.Blocks[0].Text);
        Assert.Equal(PluginUiBlockTypes.Facts, result.Ui.Blocks[1].Type);
    }

    [Fact]
    public async Task Hybrid_FallsBackToDllWhenScriptHasNoHandler()
    {
        var manifest = BasicManifest.Replace(
            "\"script\": \"main.lua\",",
            "\"script\": \"main.lua\",\n  \"assembly\": \"Tools.dll\",");

        // 脚本完全没有 on_command：命令应回落到 DLL
        var directory = CreatePluginDirectory(manifest, """
            hd2.log.info("纯 DLL 处理")
            """);

        using var runtime = new LuaPluginRuntime("test.lua.plugin", new StubDllBridge());
        await runtime.InitializeAsync(
            Path.Combine(directory, "main.lua"),
            Path.Combine(directory, "manifest.json"),
            new FakePluginContext(directory));

        var result = await runtime.ExecuteCommandAsync("report", new PluginCommandContext(
            new CapturingLogger(), new MemoryStorage(directory), new MemoryConfiguration()));

        Assert.True(result.Success, result.Error);
        Assert.Equal("来自 DLL", result.Message);
    }

    [Fact]
    public async Task Execute_TimesOutAndFlagsRunaway()
    {
        var directory = CreatePluginDirectory(BasicManifest, """
            function on_command(name, args)
              local total = 0
              for i = 1, 20000000 do total = total + i end
              return hd2.result.ok(tostring(total))
            end
            """);

        using var runtime = new LuaPluginRuntime("test.lua.plugin")
        {
            CommandTimeout = TimeSpan.FromMilliseconds(5)
        };
        await runtime.InitializeAsync(
            Path.Combine(directory, "main.lua"),
            Path.Combine(directory, "manifest.json"),
            new FakePluginContext(directory));

        var result = await runtime.ExecuteCommandAsync("report", new PluginCommandContext(
            new CapturingLogger(), new MemoryStorage(directory), new MemoryConfiguration()));

        Assert.False(result.Success);
        Assert.Contains("超过", result.Error);
        Assert.True(runtime.HasRunawayExecution);
    }

    [Fact]
    public async Task Load_RejectsMissingScript()
    {
        var directory = CreatePluginDirectory(BasicManifest, "return 1");

        using var runtime = new LuaPluginRuntime("test.lua.plugin");

        await Assert.ThrowsAsync<FileNotFoundException>(() => runtime.InitializeAsync(
            Path.Combine(directory, "missing.lua"),
            Path.Combine(directory, "manifest.json"),
            new FakePluginContext(directory)));
    }

    [Fact]
    public async Task Execute_ModsNamespace_ExposesReadOnlyModData()
    {
        var manifest = """
            {
              "id": "test.lua.plugin", "name": "Lua 测试插件", "version": "1.0.0",
              "apiVersion": "1.6.0", "kind": "lua", "script": "main.lua",
              "commands": [{ "name": "report", "displayName": "报告" }]
            }
            """;
        var directory = CreatePluginDirectory(manifest, """
            function on_command(name, args)
              local all = hd2.mods.all()
              local mod = hd2.mods.get(all[1].id)
              local page = hd2.mods.search("armor", { skip = 0, take = 5 })
              local files = hd2.mods.files(all[1].id)
              local resources = hd2.mods.resources(all[1].id)
              return hd2.result.ok(string.format("%s|%d|%d|%d|%d|%s",
                mod.name, #all, page.total, #files, #resources, resources[1].typeName))
            end
            """);

        var context = new FakePluginContext(directory, modAccess: new StubModAccess());
        using var runtime = new LuaPluginRuntime("test.lua.plugin");
        await runtime.InitializeAsync(Path.Combine(directory, "main.lua"), Path.Combine(directory, "manifest.json"), context);

        var result = await runtime.ExecuteCommandAsync("report", new PluginCommandContext(
            new CapturingLogger(), new MemoryStorage(directory), new MemoryConfiguration(), "{}",
            modAccess: new StubModAccess()));

        Assert.True(result.Success, result.Error);
        Assert.Equal("示例模组|1|1|2|1|texture", result.Message);
    }

    [Fact]
    public async Task Execute_DeployAndArchiveNamespaces_ExposeReadOnlyData()
    {
        var manifest = """
            {
              "id": "test.lua.plugin", "name": "Lua 测试插件", "version": "1.0.0",
              "apiVersion": "1.6.0", "kind": "lua", "script": "main.lua",
              "commands": [{ "name": "report", "displayName": "报告" }]
            }
            """;
        var directory = CreatePluginDirectory(manifest, """
            function on_command(name, args)
              local profiles = hd2.deploy.profiles()
              local active = hd2.deploy.active_profile()
              local current = hd2.deploy.current()
              local plan = hd2.deploy.plan()
              local rt = hd2.archive.resource_type("0xcd4238c6a0c69e32")
              local hash = hd2.archive.hash(profiles[1].id)
              local file = hd2.archive.read(profiles[1].id, "readme.txt", 16)
              local compat = hd2.archive.compatibility()
              local diff = hd2.archive.diff(profiles[1].id, profiles[1].id)
              return hd2.result.ok(string.format("%d|%s|%d|%d|%s|%s|%s|%d|%d",
                #profiles, active.name, #current, plan.modCount, rt.name, hash.hash, file.text, #compat, #diff.addedPaths))
            end
            """);

        var context = new FakePluginContext(directory,
            deployment: new StubDeploymentAccess(),
            archive: new StubArchiveAccess());
        using var runtime = new LuaPluginRuntime("test.lua.plugin");
        await runtime.InitializeAsync(Path.Combine(directory, "main.lua"), Path.Combine(directory, "manifest.json"), context);

        var result = await runtime.ExecuteCommandAsync("report", new PluginCommandContext(
            new CapturingLogger(), new MemoryStorage(directory), new MemoryConfiguration(), "{}",
            deployment: new StubDeploymentAccess(), archive: new StubArchiveAccess()));

        Assert.True(result.Success, result.Error);
        Assert.Equal("1|默认配置|1|1|texture|hash123|hello|1|0", result.Message);
    }

    [Fact]
    public async Task ExecuteEvent_InvokesMatchingHookAndIgnoresUndeclaredHooks()
    {
        var manifest = """
            {
              "id": "test.lua.plugin", "name": "Lua 测试插件", "version": "1.0.0",
              "apiVersion": "1.6.0", "kind": "lua", "script": "main.lua",
              "events": ["mod.imported", "mod.analyze"]
            }
            """;
        var directory = CreatePluginDirectory(manifest, """
            function on_mod_imported(mod)
              return hd2.result.ok("imported:" .. tostring(mod.name))
            end

            function on_analyze(mod)
              return hd2.result.ok("checked", nil, { issues = { "问题1" } })
            end
            """);

        using var runtime = new LuaPluginRuntime("test.lua.plugin");
        await runtime.InitializeAsync(
            Path.Combine(directory, "main.lua"),
            Path.Combine(directory, "manifest.json"),
            new FakePluginContext(directory));

        var imported = await runtime.ExecuteEventAsync("mod.imported", "{\"name\":\"示例\"}");
        Assert.NotNull(imported);
        Assert.True(imported!.Success, imported.Error);
        Assert.Equal("imported:示例", imported.Message);

        var analyzed = await runtime.ExecuteEventAsync("mod.analyze", "{\"name\":\"示例\"}");
        Assert.NotNull(analyzed);
        Assert.True(analyzed!.Success, analyzed.Error);
        Assert.NotNull(analyzed.Data);
        Assert.Equal("问题1", analyzed.Data!.Value.GetProperty("issues")[0].GetString());

        // 脚本没有定义 on_mod_deleted：返回 null，宿主按“无需处理”回执
        Assert.Null(await runtime.ExecuteEventAsync("mod.deleted", "{}"));
        Assert.False(runtime.HasRunawayExecution);
    }

    private static string CreatePluginDirectory(string manifestJson, string luaSource)
    {
        var directory = Path.Combine(Path.GetTempPath(), "hd2-lua-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "manifest.json"), manifestJson);
        File.WriteAllText(Path.Combine(directory, "main.lua"), luaSource);
        return directory;
    }

    // ---- 测试替身 ----

    private sealed class FakePluginContext : IPluginContext
    {
        public FakePluginContext(
            string dataDirectory,
            IPluginModAccess? modAccess = null,
            IPluginDeploymentAccess? deployment = null,
            IPluginArchiveAccess? archive = null)
        {
            Storage = new MemoryStorage(dataDirectory);
            ModAccess = modAccess ?? UnavailablePluginModAccess.Instance;
            Deployment = deployment ?? UnavailablePluginDeploymentAccess.Instance;
            Archive = archive ?? UnavailablePluginArchiveAccess.Instance;
        }

        public IPluginLogger Logger { get; } = new CapturingLogger();

        public IPluginStorage Storage { get; }

        public IPluginModAccess ModAccess { get; }

        public IPluginConfiguration Configuration { get; } = new MemoryConfiguration();

        public IPluginAiClient AI { get; } = new EchoAi();

        public IPluginDeploymentAccess Deployment { get; }

        public IPluginArchiveAccess Archive { get; }
    }

    private sealed class StubModAccess : IPluginModAccess
    {
        private static readonly Guid ModId = Guid.Parse("11111111-1111-1111-1111-111111111111");

        public Task<PluginModInfo?> GetModAsync(Guid modId, CancellationToken cancellationToken = default)
            => Task.FromResult<PluginModInfo?>(new PluginModInfo { Id = ModId, Name = "示例模组" });

        public Task<List<PluginModInfo>> GetAllModsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<PluginModInfo> { new() { Id = ModId, Name = "示例模组" } });

        public Task<List<PluginModInfo>> GetModsByCategoryAsync(string category, CancellationToken cancellationToken = default)
            => Task.FromResult(new List<PluginModInfo>());

        public Task<List<PluginModInfo>> GetModsByTagAsync(string tag, CancellationToken cancellationToken = default)
            => Task.FromResult(new List<PluginModInfo>());

        public Task<PluginModSearchResult> SearchModsAsync(string? query, int skip = 0, int take = 50, CancellationToken cancellationToken = default)
            => Task.FromResult(new PluginModSearchResult
            {
                Total = 1,
                Skip = skip,
                Take = take,
                Items = new List<PluginModInfo> { new() { Id = ModId, Name = "示例模组" } }
            });

        public Task<List<PluginModFileInfo>> GetModFilesAsync(Guid modId, CancellationToken cancellationToken = default)
            => Task.FromResult(new List<PluginModFileInfo>
            {
                new() { RelativePath = "readme.txt", Size = 5 },
                new() { RelativePath = "data.patch_0", Size = 100 }
            });

        public Task<List<PluginModResourceInfo>> GetModResourcesAsync(Guid modId, CancellationToken cancellationToken = default)
            => Task.FromResult(new List<PluginModResourceInfo>
            {
                new() { RelativePath = "data.patch_0", TypeId = "cd4238c6a0c69e32", TypeName = "texture" }
            });
    }

    private sealed class StubDeploymentAccess : IPluginDeploymentAccess
    {
        private static readonly Guid ProfileId = Guid.Parse("22222222-2222-2222-2222-222222222222");

        public Task<List<PluginProfileInfo>> GetProfilesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<PluginProfileInfo> { new() { Id = ProfileId, Name = "默认配置", IsActive = true } });

        public Task<PluginProfileInfo?> GetActiveProfileAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<PluginProfileInfo?>(new PluginProfileInfo { Id = ProfileId, Name = "默认配置", IsActive = true });

        public Task<List<PluginDeploymentRecordInfo>> GetCurrentDeploymentsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<PluginDeploymentRecordInfo> { new() { ModId = Guid.NewGuid(), ModName = "示例模组", Status = "Completed" } });

        public Task<PluginDeploymentPlanInfo?> GetDeploymentPlanAsync(Guid? profileId = null, CancellationToken cancellationToken = default)
            => Task.FromResult<PluginDeploymentPlanInfo?>(new PluginDeploymentPlanInfo { ProfileId = ProfileId, ProfileName = "默认配置", ModCount = 1 });
    }

    private sealed class StubArchiveAccess : IPluginArchiveAccess
    {
        public Task<PluginModFileContent?> ReadFileAsync(Guid modId, string relativePath, int maxBytes = 262144, CancellationToken cancellationToken = default)
            => Task.FromResult<PluginModFileContent?>(new PluginModFileContent { RelativePath = relativePath, Text = "hello", Size = 5, ReturnedBytes = 5 });

        public Task<PluginModHashInfo?> GetModHashAsync(Guid modId, CancellationToken cancellationToken = default)
            => Task.FromResult<PluginModHashInfo?>(new PluginModHashInfo { ModId = modId, Hash = "hash123" });

        public Task<PluginResourceTypeInfo?> GetResourceTypeAsync(ulong typeId, CancellationToken cancellationToken = default)
            => Task.FromResult<PluginResourceTypeInfo?>(typeId == 0xcd4238c6a0c69e32UL
                ? new PluginResourceTypeInfo { Id = typeId, Name = "texture", DisplayName = "纹理" }
                : null);

        public Task<List<PluginModCompatibilityInfo>> GetCompatibilityResultsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<PluginModCompatibilityInfo> { new() { ModId = Guid.NewGuid(), Status = "Compatible" } });

        public Task<PluginModDiffInfo?> CompareModsAsync(Guid leftModId, Guid rightModId, CancellationToken cancellationToken = default)
            => Task.FromResult<PluginModDiffInfo?>(new PluginModDiffInfo { LeftModId = leftModId, RightModId = rightModId, UnchangedCount = 3 });
    }

    private sealed class CapturingLogger : IPluginLogger
    {
        public List<string> Messages { get; } = new();

        public void Info(string message) => Messages.Add("info:" + message);

        public void Warning(string message) => Messages.Add("warn:" + message);

        public void Error(string message, Exception? exception = null) => Messages.Add("error:" + message);

        public void Debug(string message) => Messages.Add("debug:" + message);
    }

    private sealed class MemoryStorage : IPluginStorage
    {
        public MemoryStorage(string directory) => Directory = directory;

        public string Directory { get; }

        public Dictionary<string, string> Files { get; } = new();

        public string GetDataDirectory() => Directory;

        public Task<string> ReadFileAsync(string fileName, CancellationToken cancellationToken = default)
            => Task.FromResult(Files.TryGetValue(fileName, out var content) ? content : string.Empty);

        public Task WriteFileAsync(string fileName, string content, CancellationToken cancellationToken = default)
        {
            Files[fileName] = content;
            return Task.CompletedTask;
        }

        public bool FileExists(string fileName) => Files.ContainsKey(fileName);

        public Task DeleteFileAsync(string fileName, CancellationToken cancellationToken = default)
        {
            Files.Remove(fileName);
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryConfiguration : IPluginConfiguration
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;

        public Task SetAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            _values[key] = value;
            return Task.CompletedTask;
        }

        public IEnumerable<string> GetKeys() => _values.Keys;

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            _values.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed class EchoAi : IPluginAiClient
    {
        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<PluginAiResult> CompleteAsync(
            string prompt,
            PluginAiOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(PluginAiResult.Ok("回声：" + prompt));
    }

    private sealed class EmptyModAccess : IPluginModAccess
    {
        public Task<PluginModInfo?> GetModAsync(Guid modId, CancellationToken cancellationToken = default)
            => Task.FromResult<PluginModInfo?>(null);

        public Task<List<PluginModInfo>> GetAllModsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new List<PluginModInfo>());

        public Task<List<PluginModInfo>> GetModsByCategoryAsync(string category, CancellationToken cancellationToken = default)
            => Task.FromResult(new List<PluginModInfo>());

        public Task<List<PluginModInfo>> GetModsByTagAsync(string tag, CancellationToken cancellationToken = default)
            => Task.FromResult(new List<PluginModInfo>());

        public Task<PluginModSearchResult> SearchModsAsync(string? query, int skip = 0, int take = 50, CancellationToken cancellationToken = default)
            => Task.FromResult(new PluginModSearchResult { Skip = skip, Take = take });

        public Task<List<PluginModFileInfo>> GetModFilesAsync(Guid modId, CancellationToken cancellationToken = default)
            => Task.FromResult(new List<PluginModFileInfo>());

        public Task<List<PluginModResourceInfo>> GetModResourcesAsync(Guid modId, CancellationToken cancellationToken = default)
            => Task.FromResult(new List<PluginModResourceInfo>());
    }

    /// <summary>模拟混合插件的 DLL 那一半。</summary>
    private sealed class StubDllBridge : ILuaDllBridge
    {
        private readonly IPluginCommand _command = new StubDigestCommand();

        public bool IsAvailable => true;

        public string? LoadError => null;

        public IReadOnlyCollection<string> CommandNames => new[] { "digest" };

        public Task<bool> InitializeAsync(IPluginContext context, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public bool TryGetCommand(string name, out IPluginCommand command)
        {
            // 同时响应脚本显式调用的 digest 与命令回落用的 report
            if (string.Equals(name, "digest", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "report", StringComparison.OrdinalIgnoreCase))
            {
                command = _command;
                return true;
            }

            command = null!;
            return false;
        }

        public void Dispose()
        {
        }
    }

    private sealed class StubDigestCommand : IPluginCommand
    {
        public PluginCommandDescriptor Descriptor => new() { Name = "digest", DisplayName = "指纹" };

        public Task<PluginResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken = default)
        {
            var ui = PluginUiUpdate.Replace(new PluginUiBlock
            {
                Type = PluginUiBlockTypes.Facts,
                Facts = new List<PluginUiFact> { new() { Label = "长度", Value = (context.Arguments?.Length ?? 0).ToString() } }
            });
            return Task.FromResult(PluginResult.Ok("来自 DLL", ui));
        }
    }
}
