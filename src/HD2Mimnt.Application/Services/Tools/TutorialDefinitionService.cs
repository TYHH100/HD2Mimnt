using HD2Mimnt.Core.Tutorials;

namespace HD2Mimnt.Application.Services;

/// <summary>
/// 功能引导配置的业务门面：统一做规范化、校验、时间戳与导入导出，
/// 让界面、CLI 与插件拿到同一套保存规则。
/// </summary>
public sealed class TutorialDefinitionService(ITutorialDefinitionStore store)
{
    public string DirectoryPath => store.DirectoryPath;

    public Task<IReadOnlyList<TutorialSummary>> ListAsync(CancellationToken cancellationToken = default)
        => store.ListAsync(cancellationToken);

    public Task<TutorialDefinition> LoadAsync(string id, CancellationToken cancellationToken = default)
        => store.LoadAsync(id, cancellationToken);

    /// <summary>校验并保存；校验失败时不写文件，返回问题列表供界面展示。</summary>
    public async Task<TutorialValidationResult> SaveAsync(
        TutorialDefinition definition, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        definition.Normalize();
        var validation = TutorialDefinitionJson.Validate(definition);
        if (!validation.IsValid) return validation;

        definition.UpdatedUtc = DateTimeOffset.UtcNow;
        await store.SaveAsync(definition, cancellationToken).ConfigureAwait(false);
        return validation;
    }

    /// <summary>删除配置；返回是否命中文件。</summary>
    public Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
        => store.DeleteAsync(id, cancellationToken);

    /// <summary>导出为可投递的 JSON 文本。</summary>
    public string Export(TutorialDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return TutorialDefinitionJson.Serialize(definition.Normalize());
    }

    /// <summary>
    /// 导入 JSON 文本。返回的配置不落盘，由调用方决定是否保存，
    /// 便于开发者在覆盖既有配置前先确认内容。
    /// </summary>
    public TutorialDefinition Import(string json) => TutorialDefinitionJson.Deserialize(json);

    /// <summary>新建一份空白配置。</summary>
    public static TutorialDefinition CreateDraft(string title = "")
        => new TutorialDefinition
        {
            Title = title,
            CreatedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = DateTimeOffset.UtcNow
        }.Normalize();
}
