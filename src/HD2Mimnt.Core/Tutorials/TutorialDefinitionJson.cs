using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HD2Mimnt.Core.Tutorials;

/// <summary>引导配置的校验结果代码；界面按代码取本地化文案，Core 不保存自然语言。</summary>
public enum TutorialValidationCode
{
    EmptyTitle,
    EmptyBody,
    MissingTarget,
    InvalidRegion,
    DuplicateStepId,
    MissingDemoData,
    InvalidDemoData,
    /// <summary>动作演示里的拖动没有终点（或步骤本身没有目标），预览时演不出来。</summary>
    IncompleteAction
}

public sealed record TutorialValidationIssue(TutorialValidationCode Code, int StepIndex, string? StepTitle = null);

public sealed record TutorialValidationResult(IReadOnlyList<TutorialValidationIssue> Issues)
{
    public bool IsValid => Issues.Count == 0;
    public static TutorialValidationResult Ok { get; } = new([]);
}

/// <summary>
/// 引导配置的 JSON 约定：camelCase、缩进、枚举按名字、中文不转义。
/// 导出文件与本地保存使用同一份选项，保证导入导出一致。
/// </summary>
public static class TutorialDefinitionJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static string Serialize(TutorialDefinition definition)
        => JsonSerializer.Serialize(definition, Options);

    /// <summary>解析配置；失败时抛出 <see cref="InvalidDataException"/> 并带可读原因。</summary>
    public static TutorialDefinition Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("引导配置内容为空。");

        TutorialDefinition? definition;
        try
        {
            definition = JsonSerializer.Deserialize<TutorialDefinition>(json, Options);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"引导配置不是有效的 JSON：{ex.Message}", ex);
        }

        if (definition is null)
            throw new InvalidDataException("引导配置内容为空。");
        if (definition.SchemaVersion > TutorialDefinition.CurrentSchemaVersion)
            throw new InvalidDataException(
                $"引导配置版本 {definition.SchemaVersion} 高于当前支持的 {TutorialDefinition.CurrentSchemaVersion}。");

        return definition.Normalize();
    }

    /// <summary>校验必填项与结构问题；步骤顺序与目标合法性一并检查。</summary>
    public static TutorialValidationResult Validate(TutorialDefinition definition)
    {
        var issues = new List<TutorialValidationIssue>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        for (var index = 0; index < definition.Steps.Count; index++)
        {
            var step = definition.Steps[index];
            if (!seenIds.Add(step.Id))
                issues.Add(new TutorialValidationIssue(TutorialValidationCode.DuplicateStepId, index, step.Title));
            if (string.IsNullOrWhiteSpace(step.Title))
                issues.Add(new TutorialValidationIssue(TutorialValidationCode.EmptyTitle, index));
            if (string.IsNullOrWhiteSpace(step.Body))
                issues.Add(new TutorialValidationIssue(TutorialValidationCode.EmptyBody, index, step.Title));
            if (!step.Target.HasLocator)
            {
                // 区域模式缺矩形按“区域无效”报，锚点模式缺键按“未选目标”报，便于定位具体操作。
                var code = step.Target.Kind == TutorialTargetKind.Region
                    ? TutorialValidationCode.InvalidRegion
                    : TutorialValidationCode.MissingTarget;
                issues.Add(new TutorialValidationIssue(code, index, step.Title));
            }

            if (step.Demo is { Kind: not TutorialDemoKind.None } demo && !demo.IsUsable)
            {
                // 不需要数据的场景（入列）缺 JSON 不算错；缺数据仍不可用只可能是内容不是对象。
                var code = demo.Data == null && TutorialDemoKinds.RequiresData(demo.Kind)
                    ? TutorialValidationCode.MissingDemoData
                    : TutorialValidationCode.InvalidDemoData;
                issues.Add(new TutorialValidationIssue(code, index, step.Title));
            }

            // 动作演示是可选内容，但配了一半（拖动缺终点）会在预览里静默消失，保存时就该提醒。
            if (step.Actions.Any(action => !action.IsComplete(step)))
                issues.Add(new TutorialValidationIssue(TutorialValidationCode.IncompleteAction, index, step.Title));
        }

        return new TutorialValidationResult(issues);
    }
}
