using System.Text.Json;
using HD2Mimnt.Application.Services;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.ModelPreview;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace HD2Mimnt.Tests.ModelPreview;

/// <summary>
/// 模型预览「插件材质着色器」桥接：载荷构造、响应解析与宿主侧容错。
/// 这些测试只覆盖宿主的通用契约，不涉及任何具体插件的着色器实现。
/// </summary>
public sealed class ModelPreviewMaterialShaderPluginTests
{
    private static ModelPreviewMesh Mesh(ulong? materialId, params ModelPreviewMaterialInput[] inputs) => new()
    {
        PatchFile = "patch.patch",
        UnitId = 0x10,
        StreamIndex = 0,
        Positions = [0, 0, 0],
        TriangleIndices = [],
        MaterialId = materialId,
        MaterialTextures = new ModelPreviewMaterialTextureSet(
            new Dictionary<ModelPreviewTextureRole, IReadOnlyList<ulong>>(),
            inputs.Where(static i => i.TextureId != 0).Select(static i => i.TextureId).ToList(),
            null,
            inputs)
    };

    private static TextureInspectionItem Texture(ulong id, int width = 512, int height = 512) => new()
    {
        PatchFile = "patch.patch",
        PatchPath = "patch",
        PatchOrder = 0,
        TocEntryIndex = 0,
        TextureId = id,
        MainOffset = 0,
        MainSize = 0,
        GpuOffset = 0,
        GpuSize = 0,
        StreamOffset = 0,
        StreamSize = 0,
        Width = width,
        Height = height,
        MipCount = 1,
        DxgiFormat = 0,
        PayloadKind = "dds",
        PayloadSource = "test"
    };

    [Fact]
    public void BuildPayload_DeduplicatesMaterialsAndInputsAndOmitsUnreferencedTextures()
    {
        var result = new ModelPreviewResult();
        result.Meshes.Add(Mesh(0x10,
            new ModelPreviewMaterialInput(1, 0xA, ModelPreviewTextureRole.BaseColor),
            new ModelPreviewMaterialInput(1, 0xA, ModelPreviewTextureRole.BaseColor),
            new ModelPreviewMaterialInput(2, 0, ModelPreviewTextureRole.Normal)));
        result.Meshes.Add(Mesh(0x10, new ModelPreviewMaterialInput(999, 0xB, ModelPreviewTextureRole.Mask)));
        result.Meshes.Add(Mesh(0x20));
        result.Meshes.Add(Mesh(null));
        result.Textures.Add(Texture(0xA, 128, 64));
        result.Textures.Add(Texture(0xC, 32, 32));

        var payload = ModelPreviewMaterialShaderPlugin.BuildPayload(Guid.Empty, result, out var materialIds);

        Assert.NotNull(payload);
        Assert.Equal(new HashSet<ulong> { 0x10, 0x20 }, materialIds);
        using var document = JsonDocument.Parse(payload!);
        var root = document.RootElement;
        Assert.Equal(Guid.Empty.ToString(), root.GetProperty("modId").GetString());

        var materials = root.GetProperty("materials").EnumerateArray().ToList();
        Assert.Equal(2, materials.Count);
        var first = materials.Single(m => m.GetProperty("materialId").GetUInt64() == 0x10);
        var inputs = first.GetProperty("inputs").EnumerateArray().ToList();
        // 同一 (semantic, texture) 只保留一次，textureId=0 被过滤；第二张网格的同材质输入不覆盖首张网格
        Assert.Single(inputs);
        Assert.Equal(1u, inputs[0].GetProperty("semanticId").GetUInt32());
        Assert.Equal(0xAul, inputs[0].GetProperty("textureId").GetUInt64());

        var second = materials.Single(m => m.GetProperty("materialId").GetUInt64() == 0x20);
        Assert.Empty(second.GetProperty("inputs").EnumerateArray());

        var textures = root.GetProperty("textures").EnumerateArray().ToList();
        var only = Assert.Single(textures);
        Assert.Equal(0xAul, only.GetProperty("id").GetUInt64());
        Assert.Equal(128, only.GetProperty("width").GetInt32());
        Assert.Equal(64, only.GetProperty("height").GetInt32());
    }

    [Fact]
    public void BuildPayload_NoMaterialId_ReturnsNull()
    {
        var result = new ModelPreviewResult();
        result.Meshes.Add(Mesh(null));

        Assert.Null(ModelPreviewMaterialShaderPlugin.BuildPayload(null, result, out var materialIds));
        Assert.Empty(materialIds);
    }

    [Fact]
    public void ParseResponse_AcceptsNumericAndStringIdsAndTruncatesTextures()
    {
        const string json = """
        {
          "source": "void hd2PluginMaterial() {}",
          "materials": [
            { "materialId": 16, "textures": [1, "1", 0, 2, 3, 4, 5] },
            { "materialId": "32", "textures": ["7"] },
            { "materialId": 999, "textures": [8] }
          ]
        }
        """;

        var extension = ModelPreviewMaterialShaderPlugin.ParseResponse(
            "com.test.provider", json, new HashSet<ulong> { 16, 32 });

        Assert.False(extension.IsEmpty);
        Assert.Equal("com.test.provider", extension.ProviderId);
        Assert.Equal("void hd2PluginMaterial() {}", extension.Source);
        // 去重、去 0 并截断到 4 张；未知材质 999 被丢弃
        Assert.Equal([1ul, 2ul, 3ul, 4ul], extension.GetTextures(16));
        Assert.Equal([7ul], extension.GetTextures(32));
        Assert.Empty(extension.GetTextures(999));
        Assert.Equal(2, extension.MaterialTextures.Count);
    }

    [Fact]
    public void ParseResponse_AcceptsPascalCasePropertyNames()
    {
        const string json = """
        {
          "Source": "void hd2PluginMaterial() {}",
          "Materials": [{ "MaterialId": 16, "Textures": [10] }]
        }
        """;

        var extension = ModelPreviewMaterialShaderPlugin.ParseResponse(
            "com.test.provider", json, new HashSet<ulong> { 16 });

        Assert.False(extension.IsEmpty);
        Assert.Equal([10ul], extension.GetTextures(16));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"source\":\"\",\"materials\":[{\"materialId\":16,\"textures\":[1]}]}")]
    [InlineData("{\"source\":\"   \",\"materials\":[{\"materialId\":16,\"textures\":[1]}]}")]
    [InlineData("{\"source\":123,\"materials\":[{\"materialId\":16,\"textures\":[1]}]}")]
    [InlineData("{\"source\":\"void f(){}\",\"materials\":[]}")]
    [InlineData("{\"source\":\"void f(){}\",\"materials\":[{\"materialId\":999,\"textures\":[1]}]}")]
    [InlineData("{\"source\":\"void f(){}\",\"materials\":[{\"materialId\":\"abc\",\"textures\":[1]}]}")]
    [InlineData("{\"source\":\"void f(){}\",\"materials\":[{\"materialId\":16,\"textures\":[]}]}")]
    [InlineData("{\"source\":\"void f(){}\",\"materials\":[{\"materialId\":16,\"textures\":[0]}]}")]
    public void ParseResponse_InvalidShape_ReturnsEmpty(string json)
    {
        var extension = ModelPreviewMaterialShaderPlugin.ParseResponse(
            "com.test.provider", json, new HashSet<ulong> { 16 });

        Assert.True(extension.IsEmpty);
    }

    [Fact]
    public void ParseResponse_SourceTooLong_ReturnsEmpty()
    {
        var source = new string('a', ModelPreviewMaterialShaderPlugin.MaxShaderSourceLength + 1);
        var json = JsonSerializer.Serialize(new
        {
            source,
            materials = new[] { new { materialId = 16, textures = new[] { 1 } } }
        });

        var extension = ModelPreviewMaterialShaderPlugin.ParseResponse(
            "com.test.provider", json, new HashSet<ulong> { 16 });

        Assert.True(extension.IsEmpty);
    }

    private static Mock<IPluginService> PluginServiceMock()
    {
        var plugins = new Mock<IPluginService>();
        plugins.Setup(p => p.GetModelPreviewContributionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PluginModelPreviewContribution>());
        return plugins;
    }

    private static ModelPreviewResult TexturedResult()
    {
        var result = new ModelPreviewResult();
        result.Meshes.Add(Mesh(0x10, new ModelPreviewMaterialInput(1, 0xA, ModelPreviewTextureRole.BaseColor)));
        result.Textures.Add(Texture(0xA));
        return result;
    }

    [Fact]
    public async Task ResolveAsync_NoContributions_DoesNotExecuteCommand()
    {
        var plugins = PluginServiceMock();
        var bridge = new ModelPreviewMaterialShaderPlugin(plugins.Object);

        var extension = await bridge.ResolveAsync(Guid.NewGuid(), TexturedResult());

        Assert.True(extension.IsEmpty);
        plugins.Verify(p => p.ExecutePluginCommandAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ResolveAsync_DiscoveryThrows_ReturnsEmpty()
    {
        var plugins = new Mock<IPluginService>();
        plugins.Setup(p => p.GetModelPreviewContributionsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));
        var bridge = new ModelPreviewMaterialShaderPlugin(plugins.Object);

        var extension = await bridge.ResolveAsync(null, TexturedResult());

        Assert.True(extension.IsEmpty);
    }

    [Fact]
    public async Task ResolveAsync_ValidResponse_ReturnsExtensionAndPassesPayload()
    {
        var plugins = PluginServiceMock();
        plugins.Setup(p => p.GetModelPreviewContributionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PluginModelPreviewContribution>
            {
                new() { PluginId = "com.test.a", PluginName = "A", Command = "material-shader" },
                new() { PluginId = "com.test.b", PluginName = "B", Command = "material-shader" }
            });
        string? capturedArguments = null;
        plugins.Setup(p => p.ExecutePluginCommandAsync(
                "com.test.a", "material-shader", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string?, CancellationToken>((_, _, arguments, _) => capturedArguments = arguments)
            .ReturnsAsync(new PluginOperationResult
            {
                Success = true,
                DataJson = "{\"source\":\"void hd2PluginMaterial() {}\",\"materials\":[{\"materialId\":16,\"textures\":[10]}]}"
            });
        var bridge = new ModelPreviewMaterialShaderPlugin(plugins.Object);
        var modId = Guid.NewGuid();

        var extension = await bridge.ResolveAsync(modId, TexturedResult());

        Assert.False(extension.IsEmpty);
        Assert.Equal("com.test.a", extension.ProviderId);
        Assert.Equal([10ul], extension.GetTextures(16));
        Assert.NotNull(capturedArguments);
        Assert.Contains(modId.ToString(), capturedArguments);
        // 多个插件同时声明时只采用第一个
        plugins.Verify(p => p.ExecutePluginCommandAsync(
            "com.test.b", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ResolveAsync_CommandFailureOrException_ReturnsEmpty()
    {
        var plugins = PluginServiceMock();
        plugins.Setup(p => p.GetModelPreviewContributionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PluginModelPreviewContribution>
            {
                new() { PluginId = "com.test.a", PluginName = "A", Command = "material-shader" }
            });
        plugins.Setup(p => p.ExecutePluginCommandAsync(
                "com.test.a", "material-shader", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginOperationResult { Success = false, Error = "failed" });
        var bridge = new ModelPreviewMaterialShaderPlugin(plugins.Object);

        Assert.True((await bridge.ResolveAsync(null, TexturedResult())).IsEmpty);

        plugins.Setup(p => p.ExecutePluginCommandAsync(
                "com.test.a", "material-shader", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("host died"));
        Assert.True((await bridge.ResolveAsync(null, TexturedResult())).IsEmpty);
    }

    [Fact]
    public async Task ResolveAsync_CorruptDataJson_ReturnsEmpty()
    {
        var plugins = PluginServiceMock();
        plugins.Setup(p => p.GetModelPreviewContributionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PluginModelPreviewContribution>
            {
                new() { PluginId = "com.test.a", PluginName = "A", Command = "material-shader" }
            });
        plugins.Setup(p => p.ExecutePluginCommandAsync(
                "com.test.a", "material-shader", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginOperationResult { Success = true, DataJson = "{\"source\":42}" });
        var bridge = new ModelPreviewMaterialShaderPlugin(plugins.Object, NullLogger<ModelPreviewMaterialShaderPlugin>.Instance);

        Assert.True((await bridge.ResolveAsync(null, TexturedResult())).IsEmpty);
    }
}
