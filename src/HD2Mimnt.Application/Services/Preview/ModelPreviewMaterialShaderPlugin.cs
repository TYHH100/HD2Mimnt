using System.Text.Json;
using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Core.IPC;
using HD2Mimnt.Core.ModelPreview;
using Microsoft.Extensions.Logging;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// 模型预览「插件材质着色器」桥接：把当前预览结果里的材质/贴图清单交给已启用且声明了
/// <c>modelPreview.materialShaderCommand</c> 的插件，取回 GLSL 源码与每张材质的贴图绑定。
///
/// 该扩展完全通用：宿主不解释 GLSL 内容，只做大小与结构校验；同一时间只采用一个插件
/// （按插件 Id 升序取第一个）。插件未安装、未启用、执行失败、响应损坏或超时都只记日志并
/// 返回空扩展，预览回退到内置着色器，绝不让插件问题阻断模型预览。
/// </summary>
public sealed class ModelPreviewMaterialShaderPlugin(
    IPluginService plugins,
    ILogger<ModelPreviewMaterialShaderPlugin>? logger = null)
{
    /// <summary>插件 GLSL 源码字符上限；正常材质函数远小于此值，超出按异常响应处理。</summary>
    public const int MaxShaderSourceLength = 64 * 1024;

    /// <summary>一次载荷最多携带的材质数，防止异常大的预览结果触发超大 IPC 帧。</summary>
    private const int MaxPayloadMaterials = 2048;

    /// <summary>命令查询单个预览结果的插件扩展；没有可用插件或失败时返回 <see cref="ModelPreviewMaterialShaderExtension.Empty"/>。</summary>
    public async Task<ModelPreviewMaterialShaderExtension> ResolveAsync(
        Guid? modId,
        ModelPreviewResult result,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<PluginModelPreviewContribution> contributions;
        try
        {
            contributions = await plugins.GetModelPreviewContributionsAsync(cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger?.LogWarning(error, "读取模型预览材质着色器插件贡献失败");
            return ModelPreviewMaterialShaderExtension.Empty;
        }

        var provider = contributions.FirstOrDefault();
        if (provider is null)
            return ModelPreviewMaterialShaderExtension.Empty;
        if (contributions.Count > 1)
        {
            logger?.LogInformation(
                "检测到 {Count} 个模型预览材质着色器插件，只采用 {ProviderId}，忽略：{Ignored}",
                contributions.Count, provider.PluginId,
                string.Join(", ", contributions.Skip(1).Select(static item => item.PluginId)));
        }

        var payload = BuildPayload(modId, result, out var materialIds);
        if (payload is null || materialIds.Count == 0)
            return ModelPreviewMaterialShaderExtension.Empty;

        PluginOperationResult response;
        try
        {
            response = await plugins.ExecutePluginCommandAsync(provider.PluginId, provider.Command, payload, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger?.LogWarning(error, "模型预览材质着色器插件 {PluginId} 命令 {Command} 调用失败",
                provider.PluginId, provider.Command);
            return ModelPreviewMaterialShaderExtension.Empty;
        }

        // 成功但没有 DataJson 表示插件确认本次预览没有可贡献的材质（例如没有目标着色器族的材质），
        // 属于正常结果，不记警告；只有命令失败才是异常。
        if (!response.Success)
        {
            logger?.LogWarning("模型预览材质着色器插件 {PluginId} 命令 {Command} 执行失败：{Error}",
                provider.PluginId, provider.Command, response.Error ?? response.Message ?? "未知错误");
            return ModelPreviewMaterialShaderExtension.Empty;
        }
        if (string.IsNullOrWhiteSpace(response.DataJson))
            return ModelPreviewMaterialShaderExtension.Empty;

        var extension = ParseResponse(provider.PluginId, response.DataJson, materialIds, logger);
        if (extension.IsEmpty)
        {
            logger?.LogWarning("模型预览材质着色器插件 {PluginId} 返回的数据无法使用，已回退内置预览着色器",
                provider.PluginId);
        }
        return extension;
    }

    /// <summary>
    /// 构造发给插件的 JSON 载荷（camelCase）：
    /// <c>{ modId, materials:[{ materialId, inputs:[{ semanticId, textureId }] }], textures:[{ id, width, height }] }</c>。
    /// 材质按 materialId 去重；贴图只携带被材质引用到的元数据。没有可用材质时返回 null。
    /// </summary>
    internal static string? BuildPayload(Guid? modId, ModelPreviewResult result, out HashSet<ulong> materialIds)
    {
        var materials = new Dictionary<ulong, List<ModelPreviewMaterialInput>>();
        foreach (var mesh in result.Meshes)
        {
            if (mesh.MaterialId is not { } materialId)
                continue;
            if (materials.ContainsKey(materialId))
                continue;
            if (materials.Count >= MaxPayloadMaterials)
                break;
            var inputs = new List<ModelPreviewMaterialInput>();
            if (mesh.MaterialTextures.Inputs is { Count: > 0 } sourceInputs)
            {
                var seen = new HashSet<(uint, ulong)>();
                foreach (var input in sourceInputs)
                {
                    if (input.TextureId == 0 || !seen.Add((input.SemanticId, input.TextureId)))
                        continue;
                    inputs.Add(input);
                }
            }
            materials[materialId] = inputs;
        }

        materialIds = materials.Keys.ToHashSet();
        if (materials.Count == 0)
            return null;

        var referencedTextureIds = materials.Values
            .SelectMany(static inputs => inputs)
            .Select(static input => input.TextureId)
            .ToHashSet();
        var textures = new Dictionary<ulong, (int Width, int Height)>();
        foreach (var texture in result.Textures)
        {
            if (referencedTextureIds.Contains(texture.TextureId))
                textures.TryAdd(texture.TextureId, (texture.Width, texture.Height));
        }

        var payload = new
        {
            modId = modId?.ToString() ?? string.Empty,
            materials = materials.Select(static pair => new
            {
                materialId = pair.Key,
                inputs = pair.Value.Select(static input => new
                {
                    semanticId = input.SemanticId,
                    textureId = input.TextureId
                })
            }),
            textures = textures.Select(static pair => new
            {
                id = pair.Key,
                width = pair.Value.Width,
                height = pair.Value.Height
            })
        };
        return JsonSerializer.Serialize(payload, PluginDataJson.Options);
    }

    /// <summary>
    /// 解析插件响应：<c>{ source, materials:[{ materialId, textures:[id...] }] }</c>。
    /// 只保留当前预览里确实存在的材质，贴图 Id 去重并截断到
    /// <see cref="ModelPreviewMaterialShaderExtension.MaxTexturesPerMaterial"/> 张；
    /// 任何结构异常都按空扩展处理（回退内置着色器）。
    /// </summary>
    internal static ModelPreviewMaterialShaderExtension ParseResponse(
        string providerId,
        string dataJson,
        IReadOnlySet<ulong> knownMaterialIds,
        ILogger? logger = null)
    {
        try
        {
            using var document = JsonDocument.Parse(dataJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return ModelPreviewMaterialShaderExtension.Empty;
            if (!TryGetProperty(root, "source", out var sourceElement) ||
                sourceElement.ValueKind != JsonValueKind.String)
                return ModelPreviewMaterialShaderExtension.Empty;
            var source = sourceElement.GetString();
            if (string.IsNullOrWhiteSpace(source))
                return ModelPreviewMaterialShaderExtension.Empty;
            if (source.Length > MaxShaderSourceLength)
            {
                logger?.LogWarning("插件 {PluginId} 提供的 GLSL 源码超过 {Limit} 字符上限，已忽略",
                    providerId, MaxShaderSourceLength);
                return ModelPreviewMaterialShaderExtension.Empty;
            }

            var bindings = new Dictionary<ulong, IReadOnlyList<ulong>>();
            if (TryGetProperty(root, "materials", out var materialsElement) &&
                materialsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in materialsElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    if (!TryReadId(item, "materialId", out var materialId) ||
                        !knownMaterialIds.Contains(materialId))
                        continue;
                    var textureIds = new List<ulong>(ModelPreviewMaterialShaderExtension.MaxTexturesPerMaterial);
                    if (TryGetProperty(item, "textures", out var texturesElement) &&
                        texturesElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var element in texturesElement.EnumerateArray())
                        {
                            if (textureIds.Count >= ModelPreviewMaterialShaderExtension.MaxTexturesPerMaterial)
                                break;
                            if (!TryReadId(element, out var textureId) || textureId == 0 || textureIds.Contains(textureId))
                                continue;
                            textureIds.Add(textureId);
                        }
                    }
                    // 没有任何可绑定贴图的材质不产生插件效果，跳过避免摘要虚报
                    if (textureIds.Count > 0)
                        bindings[materialId] = textureIds;
                }
            }

            if (bindings.Count == 0)
                return ModelPreviewMaterialShaderExtension.Empty;
            return new ModelPreviewMaterialShaderExtension(providerId, source, bindings);
        }
        catch (JsonException)
        {
            return ModelPreviewMaterialShaderExtension.Empty;
        }
    }

    /// <summary>按属性名不区分大小写读取（插件可能用 PascalCase 或 camelCase 构造结果）。</summary>
    private static bool TryGetProperty(JsonElement parent, string propertyName, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in parent.EnumerateObject())
            {
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static bool TryReadId(JsonElement parent, string propertyName, out ulong id)
    {
        id = 0;
        return TryGetProperty(parent, propertyName, out var element) && TryReadId(element, out id);
    }

    /// <summary>接受 JSON 数字或十进制字符串两种写法（插件语言对 64 位整数的安全范围不同）。</summary>
    private static bool TryReadId(JsonElement element, out ulong id)
    {
        id = 0;
        return element.ValueKind switch
        {
            JsonValueKind.Number => element.TryGetUInt64(out id),
            JsonValueKind.String => ulong.TryParse(element.GetString(), out id),
            _ => false
        };
    }
}
